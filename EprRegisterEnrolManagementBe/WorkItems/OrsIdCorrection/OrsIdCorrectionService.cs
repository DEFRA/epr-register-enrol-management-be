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
///   holding neither its from nor its to ID, or an in-year item the request names twice refuses
///   the whole batch, and nothing is written. A site that is not on its work item is left alone.</item>
///   <item>Each work item is then written in one version-guarded update: the new IDs, one
///   <c>ors-ids-corrected</c> audit entry listing every site changed on it, and a version bump. A
///   site already holding its to ID is left alone, so a resend changes nothing.</item>
///   <item>If another write lands between the read and the write, the work item is re-read and
///   re-checked, up to <see cref="MaxAttempts"/> times. Only such a race can leave the batch part
///   applied; the outcomes then say which work items were updated, so the caller can reverse them.</item>
///   <item>A reversal (<see cref="OrsIdCorrectionRequest.ReversalOf"/>) also records the request it puts
///   back on every work item it finds already correct, in a version-guarded write. A slow original that
///   reads such a work item before that write then fails its own guarded write, re-reads it, finds its
///   request id and applies nothing, so it cannot land after its own reversal.</item>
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
    public const string ReversalDisplayName = "ORS ID correction put back";
    public const int MaxAttempts = 3;

    private sealed record SiteChange(
        string SiteId,
        string Path,
        string From,
        string To,
        string? SiteName,
        string? Country,
        IReadOnlyDictionary<string, BsonValue> Expected
    );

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
            loaded.Add((workItem, item, item is null ? null : PlanFor(item, workItem.Sites!, request.RequestId)));
        }

        if (loaded.Any(l => l.Item is null || l.Plan!.Conflict is not null))
        {
            var refused = loaded.Select(l => RefusedOutcome(l.Request.WorkItemId, l.Item, l.Plan)).ToList();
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
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (plan.Conflict is not null)
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Conflict, plan.Conflict);
            }
            if (plan.Changes.Count == 0)
            {
                // A reversal marks what it finds already correct, so a slow original cannot change it afterwards.
                if (
                    request.ReversalOf is null
                    || await persistence.MarkOrsIdRequestReversedAsync(id, item.Version, request.ReversalOf, cancellationToken)
                )
                {
                    return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Unchanged);
                }
            }
            else if (await WriteAsync(item, plan, request, user, cancellationToken))
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.Updated);
            }

            if (attempt == MaxAttempts)
            {
                break;
            }

            var reread = await persistence.GetByIdAsync(id, cancellationToken);
            if (reread is null)
            {
                return new OrsIdCorrectionOutcome(id, OrsIdCorrectionOutcomes.NotFound, $"Work item {id} no longer exists.");
            }
            item = reread;
            plan = PlanFor(item, workItemRequest.Sites!, request.RequestId);
        }
        return new OrsIdCorrectionOutcome(
            id,
            OrsIdCorrectionOutcomes.Conflict,
            $"Work item {id} kept changing while it was being corrected."
        );
    }

    private Task<bool> WriteAsync(
        WorkItem item,
        Plan plan,
        OrsIdCorrectionRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var paths = plan.Changes.ToDictionary(c => c.Path, c => (BsonValue)new BsonString(c.To));
        var expected = plan.Changes.SelectMany(c => c.Expected).ToDictionary(kv => kv.Key, kv => kv.Value);
        return persistence.CorrectPayloadPathsAsync(
            item.Id,
            item.Version,
            expected,
            paths,
            AuditEntry(item, plan.Changes, request, user),
            cancellationToken
        );
    }

    // Why the batch was refused, for one work item: missing, in conflict, or fine but not applied.
    private static OrsIdCorrectionOutcome RefusedOutcome(Guid workItemId, WorkItem? item, Plan? plan)
    {
        if (item is null)
        {
            return new OrsIdCorrectionOutcome(workItemId, OrsIdCorrectionOutcomes.NotFound, $"No work item exists with id '{workItemId}'.");
        }
        return plan!.Conflict is { } conflict
            ? new OrsIdCorrectionOutcome(workItemId, OrsIdCorrectionOutcomes.Conflict, conflict)
            : new OrsIdCorrectionOutcome(workItemId, OrsIdCorrectionOutcomes.NotApplied);
    }

    /// <summary>
    /// Which sites change on <paramref name="item"/>, or why the request cannot be applied to it.
    /// A re-accreditation item holds its sites in <c>payload.overseasSites.sites</c>; an in-year
    /// site item holds one site in <c>payload.site</c>. A siteId is compared as a string, because
    /// the operator backend stores it as a number and fixtures as a string.
    /// </summary>
    private static Plan PlanFor(WorkItem item, IReadOnlyList<OrsIdCorrectionSite> sites, string? requestId)
    {
        // A correction that was put back on this work item before it arrived is not applied.
        if (requestId is not null && item.ReversedOrsIdRequests?.Contains(requestId) == true)
        {
            return new Plan([], null);
        }

        var held = HeldSites(item.Payload);
        // An in-year item holds one site in payload.site. The operator backend may since have changed the id it holds
        // for it (a registration-only item's id follows its ORS ID), so that one site is matched by its ORS ID alone.
        var singleSite = held.Count == 1 && held[0].Path == SingleSitePath;
        if (singleSite)
        {
            var (named, conflict) = SitesForOneSiteItem(item, held[0].Site!, sites);
            if (conflict is not null)
            {
                return new Plan([], conflict);
            }
            sites = named;
        }
        var changes = new List<SiteChange>();
        foreach (var site in sites)
        {
            var match = singleSite ? held[0] : held.FirstOrDefault(h => h.SiteId == site.SiteId);
            if (match.Site is null)
            {
                // Not on this work item: the operator backend sends every year's record of an ORS, and a
                // re-accreditation item holds only the sites selected when it was submitted. Nothing to change.
                continue;
            }

            var current = StringOrNull(match.Site, "orsId");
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
            changes.Add(ChangeFor(match.Path, match.Site, site, singleSite));
        }
        return new Plan(changes, null);
    }

    // The requested sites that apply to a one-site item, or why the request cannot be applied to it: the item's ID is
    // named by more than one site, or (as for a lone site holding neither ID) by none.
    private static (IReadOnlyList<OrsIdCorrectionSite> Sites, string? Conflict) SitesForOneSiteItem(
        WorkItem item,
        BsonDocument held,
        IReadOnlyList<OrsIdCorrectionSite> sites
    )
    {
        var named = SitesNamingOrsId(held, sites);
        return named.Count switch
        {
            0 => ([], $"Work item {item.Id} holds '{StringOrNull(held, "orsId")}', which none of the {sites.Count} requested sites names."),
            1 => (named, null),
            _ => ([], $"Work item {item.Id} holds one site, but the request names its ORS ID {named.Count} times."),
        };
    }

    // Of the sites requested for a one-site item, those naming the ORS ID it holds. A lone requested site is kept
    // whatever it names, so that an item holding some other ID is still refused as a conflict; several sites none of
    // which names it are refused the same way, by the caller.
    private static IReadOnlyList<OrsIdCorrectionSite> SitesNamingOrsId(BsonDocument held, IReadOnlyList<OrsIdCorrectionSite> sites)
    {
        if (sites.Count == 1)
        {
            return sites;
        }
        var current = StringOrNull(held, "orsId");
        return sites.Where(s => s.FromOrsId == current || s.ToOrsId == current).ToList();
    }

    // The change to one held site, written only while that position still holds what was read there (its ORS ID,
    // and for an array position its site id), whether or not the work item's version moved.
    private static SiteChange ChangeFor(string path, BsonDocument held, OrsIdCorrectionSite site, bool singleSite)
    {
        var expected = new Dictionary<string, BsonValue> { [$"{path}.orsId"] = site.FromOrsId! };
        if (!singleSite && held.TryGetValue("siteId", out var storedSiteId))
        {
            expected[$"{path}.siteId"] = storedSiteId;
        }
        return new SiteChange(
            SiteIdOf(held),
            $"{path}.orsId",
            site.FromOrsId!,
            site.ToOrsId!,
            StringOrNull(held, "siteName"),
            StringOrNull(held, "country"),
            expected
        );
    }

    private const string SingleSitePath = "payload.site";

    private static List<(string SiteId, string Path, BsonDocument? Site)> HeldSites(BsonDocument payload)
    {
        var held = new List<(string, string, BsonDocument?)>();
        if (payload.TryGetValue("site", out var single) && single is BsonDocument singleSite)
        {
            held.Add((SiteIdOf(singleSite), SingleSitePath, singleSite));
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
        if (request.RequestId is not null)
        {
            details["requestId"] = request.RequestId;
        }
        if (request.ReversalOf is not null)
        {
            details["reversalOf"] = request.ReversalOf;
        }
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
            ActionDisplayName = request.ReversalOf is null ? AuditActionDisplayName : ReversalDisplayName,
            Details = details,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            CreatedBy = user.FindFirstValue("user:id"),
            CreatedByName = user.FindFirstValue("user:name"),
            StateId = item.StateId,
        };
    }
}
