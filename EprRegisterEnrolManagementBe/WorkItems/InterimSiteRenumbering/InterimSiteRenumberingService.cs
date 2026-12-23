using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

/// <summary>RA-872: renumbers the interim sites Case Management holds. See <see cref="InterimSiteRenumberingService"/>.</summary>
public interface IInterimSiteRenumberingService
{
    Task<IReadOnlyList<InterimSiteRenumberingOutcome>> RenumberAsync(
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// RA-872: the operator backend's renumbering of interim sites, sent after the domain model migration renumbered them
/// in Reg-Accred, outside the migration's transaction, and retried until every work item settles.
///
/// <list type="number">
///   <item>Each work item stands alone: one that is missing or in conflict is reported and the rest are still
///   written, so a single bad work item never holds back the others.</item>
///   <item>On a work item, an interim site is found by its id alone: interim site ids are only unique within one
///   application, but the request names the work item, and the same old number can sit on two ORSs. It is renumbered
///   wherever the item holds it: the <c>interimSites</c> list and the <c>interimSite</c> mirror, under
///   <c>payload.site</c> (an in-year item) or <c>payload.overseasSites.sites[]</c> (a re-accreditation item).</item>
///   <item>A site already holding its new number is left alone, so a resend changes nothing. A requested site not on
///   the work item at all is <c>site-not-held</c>, and a site holding some other number is a conflict: either way
///   nothing on that work item is written, and the backend hands it to a person rather than counting it as done.</item>
///   <item>Each work item is written in one guarded update: the new numbers, one
///   <c>interim-site-numbers-renumbered</c> audit entry and a version bump, only while every position still holds the
///   id and number that were read. If another write lands first, the work item is read and planned again, up to
///   <see cref="MaxAttempts"/> times.</item>
///   <item>A closed work item (one in a terminal state) is renumbered too unless
///   <see cref="InterimSiteRenumberingOptions.IncludeClosed"/> is off, which leaves it with the number it was decided
///   under.</item>
/// </list>
///
/// The work item's state is not changed: a renumbering is not a workflow event.
/// </summary>
internal sealed class InterimSiteRenumberingService(
    IWorkItemPersistence persistence,
    IWorkItemRegistry registry,
    IOptions<InterimSiteRenumberingOptions> options,
    TimeProvider timeProvider,
    ILogger<InterimSiteRenumberingService> logger
) : IInterimSiteRenumberingService
{
    public const string AuditAction = "interim-site-numbers-renumbered";
    public const string AuditActionDisplayName = "Interim site numbers renumbered";
    public const int MaxAttempts = 3;

    private const string SingleSitePath = "payload.site";
    private const string SiteIdField = "siteId";

    /// <summary>One position on the work item that holds a requested interim site, and what it changes to.</summary>
    private sealed record PositionChange(
        string SiteId,
        string Path,
        string From,
        string To,
        string? SiteName,
        BsonValue StoredSiteId,
        string StoredNumber
    );

    /// <param name="NotHeld">Set when a requested interim site is not on the work item at all; nothing is then written.</param>
    private sealed record Plan(IReadOnlyList<PositionChange> Changes, string? Conflict, string? NotHeld = null);

    public async Task<IReadOnlyList<InterimSiteRenumberingOutcome>> RenumberAsync(
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);

        var outcomes = new List<InterimSiteRenumberingOutcome>();
        foreach (var workItem in request.WorkItems!)
        {
            outcomes.Add(await RenumberOneAsync(workItem, request, user, cancellationToken));
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Interim site renumbering {RequestId}: {Updated} work items updated, {Unchanged} unchanged, {Skipped} closed and skipped, {NotSettled} not settled.",
                request.RequestId,
                outcomes.Count(o => o.Outcome == InterimSiteRenumberingOutcomes.Updated),
                outcomes.Count(o => o.Outcome == InterimSiteRenumberingOutcomes.Unchanged),
                outcomes.Count(o => o.Outcome == InterimSiteRenumberingOutcomes.SkippedClosed),
                outcomes.Count(o => !InterimSiteRenumberingOutcomes.IsSettled(o.Outcome))
            );
        }
        return outcomes;
    }

    // Read, decide and write, again on a fresh read if another write landed first.
    private async Task<InterimSiteRenumberingOutcome> RenumberOneAsync(
        InterimSiteRenumberingWorkItem workItemRequest,
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var id = workItemRequest.WorkItemId;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var item = await persistence.GetByIdAsync(id, cancellationToken);
            if (item is null)
            {
                return new InterimSiteRenumberingOutcome(
                    id,
                    InterimSiteRenumberingOutcomes.NotFound,
                    $"No work item exists with id '{id}'."
                );
            }
            var outcome =
                ClosedOutcome(item) ?? await TryRenumberAsync(item, workItemRequest, request, user, cancellationToken);
            if (outcome is not null)
            {
                return outcome;
            }
        }

        return new InterimSiteRenumberingOutcome(
            id,
            InterimSiteRenumberingOutcomes.Conflict,
            $"Work item {id} kept changing while it was being renumbered."
        );
    }

    // With closed work items excluded: skipped when closed, a conflict when that cannot be told; otherwise null.
    private InterimSiteRenumberingOutcome? ClosedOutcome(WorkItem item)
    {
        if (options.Value.IncludeClosed)
        {
            return null;
        }
        return IsClosed(item) switch
        {
            null => new InterimSiteRenumberingOutcome(
                item.Id,
                InterimSiteRenumberingOutcomes.Conflict,
                $"Work item {item.Id} has no known template, so whether it is closed cannot be told."
            ),
            true => new InterimSiteRenumberingOutcome(item.Id, InterimSiteRenumberingOutcomes.SkippedClosed),
            false => null,
        };
    }

    // The outcome for the work item as read, or null when another write landed before this one, to read it again.
    private async Task<InterimSiteRenumberingOutcome?> TryRenumberAsync(
        WorkItem item,
        InterimSiteRenumberingWorkItem workItemRequest,
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var plan = PlanFor(item, workItemRequest.Sites!);
        if (plan.NotHeld is not null)
        {
            return new InterimSiteRenumberingOutcome(item.Id, InterimSiteRenumberingOutcomes.SiteNotHeld, plan.NotHeld);
        }
        if (plan.Conflict is not null)
        {
            return new InterimSiteRenumberingOutcome(item.Id, InterimSiteRenumberingOutcomes.Conflict, plan.Conflict);
        }
        if (plan.Changes.Count == 0)
        {
            return new InterimSiteRenumberingOutcome(item.Id, InterimSiteRenumberingOutcomes.Unchanged);
        }
        return await WriteAsync(item, plan, request, user, cancellationToken)
            ? new InterimSiteRenumberingOutcome(item.Id, InterimSiteRenumberingOutcomes.Updated)
            : null;
    }

    // Null when the item's template is unknown: terminality is then unknown, which is not the same as open.
    private bool? IsClosed(WorkItem item) =>
        WorkItemEngineRules.ResolveTemplate(item, registry) is { } template
            ? TerminalStates.Find(template, item.StateId) is not null
            : null;

    private Task<bool> WriteAsync(
        WorkItem item,
        Plan plan,
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var paths = plan.Changes.ToDictionary(c => $"{c.Path}.siteNumber", c => (BsonValue)new BsonString(c.To));
        var expected = new Dictionary<string, BsonValue>();
        foreach (var change in plan.Changes)
        {
            expected[$"{change.Path}.siteNumber"] = change.StoredNumber;
            expected[$"{change.Path}.siteId"] = change.StoredSiteId;
        }
        return persistence.CorrectPayloadPathsAsync(
            item.Id,
            item.Version,
            expected,
            paths,
            AuditEntry(item, plan.Changes, request, user),
            cancellationToken
        );
    }

    /// <summary>
    /// Which positions on <paramref name="item"/> change, or why the request cannot be applied to it. A site id is
    /// compared as a string, because the operator backend stores it as a number and fixtures as a string.
    /// </summary>
    private static Plan PlanFor(WorkItem item, IReadOnlyList<InterimSiteRenumberingSite> sites)
    {
        var held = HeldInterimSites(item.Payload);
        var notHeld = sites.Where(s => !held.Exists(h => SiteIdOf(h.Interim) == s.SiteId)).Select(s => s.SiteId).ToList();
        if (notHeld.Count > 0)
        {
            return new Plan([], null, $"Interim site(s) {string.Join(", ", notHeld)} are not on work item {item.Id}.");
        }

        var changes = new List<PositionChange>();
        foreach (var site in sites)
        {
            foreach (var (path, interim) in held.Where(h => SiteIdOf(h.Interim) == site.SiteId))
            {
                var current = interim.TryGetValue("siteNumber", out var number) && number.IsString ? number.AsString : null;
                if (SameNumber(current, site.ToSiteNumber))
                {
                    continue;
                }
                if (!SameNumber(current, site.FromSiteNumber))
                {
                    return new Plan(
                        [],
                        $"Interim site {site.SiteId} on work item {item.Id} holds '{current}', not '{site.FromSiteNumber}' or '{site.ToSiteNumber}'."
                    );
                }
                changes.Add(
                    new PositionChange(
                        site.SiteId!,
                        path,
                        current!,
                        site.ToSiteNumber!,
                        interim.TryGetValue("siteName", out var name) && name.IsString ? name.AsString : null,
                        interim[SiteIdField],
                        current!
                    )
                );
            }
        }
        return new Plan(changes, null);
    }

    private static bool SameNumber(string? a, string? b) =>
        a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Every interim site the payload holds, with its dotted path: the interimSites list and the interimSite mirror of
    // the in-year item's one site, and of each re-accreditation site.
    private static List<(string Path, BsonDocument Interim)> HeldInterimSites(BsonDocument payload)
    {
        var held = new List<(string, BsonDocument)>();
        if (payload.TryGetValue("site", out var single) && single is BsonDocument singleSite)
        {
            AddInterims(held, SingleSitePath, singleSite);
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
                    AddInterims(held, $"payload.overseasSites.sites.{Index(i)}", site);
                }
            }
        }
        return held;
    }

    private static void AddInterims(List<(string, BsonDocument)> held, string sitePath, BsonDocument site)
    {
        if (site.TryGetValue("interimSite", out var mirror) && mirror is BsonDocument mirrorDocument && HasSiteId(mirrorDocument))
        {
            held.Add(($"{sitePath}.interimSite", mirrorDocument));
        }
        if (site.TryGetValue("interimSites", out var list) && list is BsonArray interims)
        {
            for (var j = 0; j < interims.Count; j++)
            {
                if (interims[j] is BsonDocument interim && HasSiteId(interim))
                {
                    held.Add(($"{sitePath}.interimSites.{Index(j)}", interim));
                }
            }
        }
    }

    private static bool HasSiteId(BsonDocument interim) =>
        interim.TryGetValue(SiteIdField, out var siteId) && !siteId.IsBsonNull;

    private static string SiteIdOf(BsonDocument interim) => interim[SiteIdField].ToString()!;

    private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);

    private WorkItemAuditEntry AuditEntry(
        WorkItem item,
        IReadOnlyList<PositionChange> changes,
        InterimSiteRenumberingRequest request,
        ClaimsPrincipal user
    )
    {
        // One line per interim site, however many positions (list and mirror) hold it.
        var sites = changes.DistinctBy(c => c.SiteId).ToList();
        var details = new Dictionary<string, string?>
        {
            ["reason"] = request.Reason,
            ["source"] = request.Source,
            ["siteCount"] = sites.Count.ToString(CultureInfo.InvariantCulture),
        };
        if (request.RequestId is not null)
        {
            details["requestId"] = request.RequestId;
        }
        for (var i = 0; i < sites.Count; i++)
        {
            var prefix = $"sites.{Index(i)}.";
            details[prefix + SiteIdField] = sites[i].SiteId;
            details[prefix + "siteName"] = sites[i].SiteName;
            details[prefix + "from"] = sites[i].From;
            details[prefix + "to"] = sites[i].To;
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
