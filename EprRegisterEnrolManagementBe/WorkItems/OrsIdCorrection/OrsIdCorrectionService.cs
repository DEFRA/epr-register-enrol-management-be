using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

/// <summary>RA-867: corrects the ORS IDs Case Management holds. See <see cref="OrsIdCorrectionService"/>.</summary>
public interface IOrsIdCorrectionService
{
    Task<OrsIdCorrectionResult> CorrectAsync(
        OrsIdCorrectionRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    );
}

/// <param name="Applied">True when every work item ended <c>updated</c> or <c>unchanged</c>.</param>
/// <param name="WorkItems">The outcome for each work item, in request order.</param>
public sealed record OrsIdCorrectionResult(bool Applied, IReadOnlyList<OrsIdCorrectionOutcome> WorkItems);

/// <summary>
/// RA-867: the operator backend's last step in a Reg-Accred ORS ID alignment, made while its own
/// transaction is still open, so a refusal here means nothing changes in Reg-Accred either.
///
/// <list type="number">
///   <item>Every work item is read and checked before any is written. A missing work item, a site
///   not on its work item, or a site holding neither its from nor its to ID refuses the whole
///   batch, and nothing is written.</item>
///   <item>Each work item is then written in one version-guarded update: the new IDs, one
///   <c>ors-ids-corrected</c> audit entry listing every site changed on it, and a version bump. A
///   site already holding its to ID is left alone, so a resend changes nothing.</item>
///   <item>If another write lands between the read and the write, the work item is re-read and
///   re-checked, up to <see cref="MaxAttempts"/> times. Only such a race can leave the batch part
///   applied; the outcomes then say which work items were updated, so the caller can reverse them.</item>
/// </list>
///
/// The work item's state is not changed: a correction is not a workflow event.
/// </summary>
internal sealed class OrsIdCorrectionService(
    IWorkItemPersistence persistence,
    TimeProvider timeProvider,
    ILogger<OrsIdCorrectionService> logger
) : IOrsIdCorrectionService
{
    public const string AuditAction = "ors-ids-corrected";
    public const string AuditActionDisplayName = "ORS IDs corrected";
    public const int MaxAttempts = 3;

    private sealed record SiteChange(string SiteId, string Path, string From, string To, string? SiteName, string? Country);

    private sealed record Plan(IReadOnlyList<SiteChange> Changes, string? Conflict);

    public async Task<OrsIdCorrectionResult> CorrectAsync(
        OrsIdCorrectionRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);
        var requested = request.WorkItems!;

        // 1. Read and check everything before writing anything.
        var loaded = new List<(OrsIdCorrectionWorkItem Request, WorkItem? Item, Plan? Plan)>();
        foreach (var workItem in requested)
        {
            var item = await persistence.GetByIdAsync(workItem.WorkItemId, cancellationToken);
            loaded.Add((workItem, item, item is null ? null : PlanFor(item, workItem.Sites!)));
        }

        if (loaded.Any(l => l.Item is null || l.Plan!.Conflict is not null))
        {
            var refused = loaded
                .Select(l =>
                    l.Item is null
                        ? new OrsIdCorrectionOutcome(l.Request.WorkItemId, OrsIdCorrectionOutcomes.NotFound, $"No work item exists with id '{l.Request.WorkItemId}'.")
                        : l.Plan!.Conflict is { } conflict
                            ? new OrsIdCorrectionOutcome(l.Request.WorkItemId, OrsIdCorrectionOutcomes.Conflict, conflict)
                            : new OrsIdCorrectionOutcome(l.Request.WorkItemId, OrsIdCorrectionOutcomes.NotApplied)
                )
                .ToList();
            logger.LogWarning(
                "ORS ID correction refused; nothing written. {Refused} of {Total} work items could not be corrected.",
                refused.Count(o => o.Outcome is OrsIdCorrectionOutcomes.NotFound or OrsIdCorrectionOutcomes.Conflict),
                refused.Count
            );
            return new OrsIdCorrectionResult(false, refused);
        }

        // 2. Write each work item.
        var outcomes = new List<OrsIdCorrectionOutcome>();
        foreach (var (workItemRequest, item, plan) in loaded)
        {
            outcomes.Add(await ApplyAsync(workItemRequest, item!, plan!, request, user, cancellationToken));
        }

        var applied = outcomes.All(o => o.Outcome is OrsIdCorrectionOutcomes.Updated or OrsIdCorrectionOutcomes.Unchanged);
        logger.LogInformation(
            "ORS ID correction {Result}: {Updated} work items updated, {Unchanged} unchanged.",
            applied ? "applied" : "part applied after a concurrent change",
            outcomes.Count(o => o.Outcome == OrsIdCorrectionOutcomes.Updated),
            outcomes.Count(o => o.Outcome == OrsIdCorrectionOutcomes.Unchanged)
        );
        return new OrsIdCorrectionResult(applied, outcomes);
    }

    private async Task<OrsIdCorrectionOutcome> ApplyAsync(
        OrsIdCorrectionWorkItem workItemRequest,
        WorkItem item,
        Plan plan,
        OrsIdCorrectionRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var id = workItemRequest.WorkItemId;
        for (var attempt = 1; ; attempt++)
        {
            if (plan.Conflict is not null)
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Conflict, plan.Conflict);
            }
            if (plan.Changes.Count == 0)
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Unchanged);
            }

            var paths = plan.Changes.ToDictionary(c => c.Path, c => (BsonValue)new BsonString(c.To));
            if (
                await persistence.CorrectPayloadPathsAsync(
                    id,
                    item.Version,
                    paths,
                    AuditEntry(item, plan.Changes, request, user),
                    cancellationToken
                )
            )
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Updated);
            }

            if (attempt == MaxAttempts)
            {
                return new OrsIdCorrectionOutcome(
                    id,
                    OrsIdCorrectionOutcomes.Conflict,
                    $"Work item {id} kept changing while it was being corrected."
                );
            }

            var reread = await persistence.GetByIdAsync(id, cancellationToken);
            if (reread is null)
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.NotFound, $"Work item {id} no longer exists.");
            }
            item = reread;
            plan = PlanFor(item, workItemRequest.Sites!);
        }
    }

    /// <summary>
    /// Which sites change on <paramref name="item"/>, or why the request cannot be applied to it.
    /// A re-accreditation item holds its sites in <c>payload.overseasSites.sites</c>; an in-year
    /// site item holds one site in <c>payload.site</c>. A siteId is compared as a string, because
    /// the operator backend stores it as a number and fixtures as a string.
    /// </summary>
    private static Plan PlanFor(WorkItem item, IReadOnlyList<OrsIdCorrectionSite> sites)
    {
        var held = HeldSites(item.Payload);
        var changes = new List<SiteChange>();
        foreach (var site in sites)
        {
            var match = held.FirstOrDefault(h => h.SiteId == site.SiteId);
            if (match.Site is null)
            {
                return new Plan([], $"Site {site.SiteId} is not on work item {item.Id}.");
            }

            var current = match.Site.TryGetValue("orsId", out var orsId) && orsId.IsString ? orsId.AsString : null;
            if (current == site.ToOrsId)
            {
                continue;
            }
            if (current != site.FromOrsId)
            {
                return new Plan(
                    [],
                    $"Site {site.SiteId} on work item {item.Id} holds '{current}', not '{site.FromOrsId}' or '{site.ToOrsId}'."
                );
            }
            changes.Add(
                new SiteChange(
                    site.SiteId!,
                    $"{match.Path}.orsId",
                    site.FromOrsId!,
                    site.ToOrsId!,
                    StringOrNull(match.Site, "siteName"),
                    StringOrNull(match.Site, "country")
                )
            );
        }
        return new Plan(changes, null);
    }

    private static List<(string SiteId, string Path, BsonDocument? Site)> HeldSites(BsonDocument payload)
    {
        var held = new List<(string, string, BsonDocument?)>();
        if (payload.TryGetValue("site", out var single) && single is BsonDocument singleSite)
        {
            held.Add((SiteIdOf(singleSite), "payload.site", singleSite));
        }
        if (
            payload.TryGetValue("overseasSites", out var overseasSites)
            && overseasSites is BsonDocument overseasSitesDocument
            && overseasSitesDocument.TryGetValue("sites", out var sitesValue)
            && sitesValue is BsonArray sitesArray
        )
        {
            for (var i = 0; i < sitesArray.Count; i++)
            {
                if (sitesArray[i] is BsonDocument site)
                {
                    held.Add((SiteIdOf(site), $"payload.overseasSites.sites.{i.ToString(CultureInfo.InvariantCulture)}", site));
                }
            }
        }
        return held;
    }

    private static string SiteIdOf(BsonDocument site) =>
        site.TryGetValue("siteId", out var siteId) && !siteId.IsBsonNull ? siteId.ToString()! : string.Empty;

    private static string? StringOrNull(BsonDocument document, string name) =>
        document.TryGetValue(name, out var value) && value.IsString ? value.AsString : null;

    private WorkItemAuditEntry AuditEntry(
        WorkItem item,
        IReadOnlyList<SiteChange> changes,
        OrsIdCorrectionRequest request,
        ClaimsPrincipal user
    )
    {
        var details = new Dictionary<string, string?>
        {
            ["reason"] = request.Reason,
            ["source"] = request.Source,
            ["siteCount"] = changes.Count.ToString(CultureInfo.InvariantCulture),
        };
        for (var i = 0; i < changes.Count; i++)
        {
            var prefix = $"sites.{i.ToString(CultureInfo.InvariantCulture)}.";
            details[prefix + "siteId"] = changes[i].SiteId;
            details[prefix + "siteName"] = changes[i].SiteName;
            details[prefix + "country"] = changes[i].Country;
            details[prefix + "from"] = changes[i].From;
            details[prefix + "to"] = changes[i].To;
        }

        return new WorkItemAuditEntry
        {
            Action = AuditAction,
            ActionDisplayName = AuditActionDisplayName,
            Details = details,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            CreatedBy = user.FindFirstValue("user:id"),
            CreatedByName = user.FindFirstValue("user:name"),
            StateId = item.StateId,
        };
    }
}
