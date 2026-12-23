using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

/// <summary>
/// RA-698: <c>POST /work-items/add-overseas-site/{id}/resume-from-query</c>
/// body, as the operator backend's <c>ResumeChangeRequestItemFromQueryAsync</c>
/// sends it (camelCase). <see cref="Site"/> holds the changed ORS values and
/// each <see cref="AddOverseasSiteInterimSiteChange"/> the changed values of
/// one interim site, by <see cref="AddOverseasSiteResumeRules.SiteFields"/> /
/// <see cref="AddOverseasSiteResumeRules.InterimSiteFields"/> only. Every
/// member is nullable so a structurally broken body reaches
/// <see cref="AddOverseasSiteResumeValidator"/> and is a ProblemDetails 400.
/// <see cref="RemovedBesFileIds"/> is optional (absent or empty: nothing removed): the
/// <c>fileId</c>s of BES files the operator backend sent in an earlier response of this query
/// round and has since had deleted, which a replay removes (see
/// <see cref="AddOverseasSiteResumeService"/>).
/// </summary>
internal sealed record AddOverseasSiteResumeRequest(
    AddOverseasSiteResponder? ResponderContactDetails,
    DateTime? SubmittedAt,
    Dictionary<string, string?>? Site,
    IReadOnlyList<AddOverseasSiteInterimSiteChange>? InterimSites,
    IReadOnlyList<AddOverseasSiteBesFile>? BesEvidenceFiles,
    IReadOnlyList<string>? RemovedBesFileIds = null,
    IReadOnlyList<AddOverseasSiteAddedInterimSite>? AddedInterimSites = null,
    IReadOnlyList<AddOverseasSiteRemovedInterimSite>? RemovedInterimSites = null
);

/// <summary>
/// RA-856 AC02B: an interim site the operator added in the response, by the id of the <c>add</c> entry it becomes (it
/// has no id or number until it is granted), with its full details.
/// </summary>
internal sealed record AddOverseasSiteAddedInterimSite(Guid? ChangeId, AddOverseasSiteInterimDetails? Details);

/// <summary>
/// RA-856 AC02B: an interim site the operator removed in the response: an existing one (<c>siteId</c> or
/// <c>siteNumber</c>), or one the request was submitted with (the <c>changeId</c> of its <c>add</c> entry).
/// </summary>
internal sealed record AddOverseasSiteRemovedInterimSite(int? SiteId, string? SiteNumber, Guid? ChangeId);

internal sealed record AddOverseasSiteInterimDetails(
    string? Country,
    string? SiteName,
    string? AddressLine1,
    string? AddressLine2,
    string? TownOrCity,
    string? StateOrRegion,
    string? Postcode,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone,
    List<string>? OperationCodes
);

internal sealed record AddOverseasSiteResponder(string? FullName, string? Email, string? Role);

/// <summary>
/// One interim site's changed values, matched on <c>siteId</c> when both sides have one, otherwise on
/// <c>siteNumber</c> (RA-872; see <see cref="AddOverseasSiteResumeService"/>). RA-667: an
/// interim site the request adds has neither until it is granted, so it is matched on <c>changeId</c>, the id of its
/// <c>add</c> entry in <c>site.interimSiteChanges</c>, and its changes go onto that entry's <c>proposed</c> details.
/// An existing interim site the request changes is answered as the request leaves it, so its changes go onto the
/// <c>proposed</c> details of the request's <c>change</c> entry for it; one the request removes is unmatched.
/// </summary>
internal sealed record AddOverseasSiteInterimSiteChange(
    int? SiteId,
    string? SiteNumber,
    Dictionary<string, string?>? Changes,
    Guid? ChangeId = null
);

internal sealed record AddOverseasSiteBesFile(
    string? FileId,
    string? Filename,
    string? ContentType,
    string? S3Key,
    string? S3Bucket,
    string? BesEvidenceValidFromDate,
    string? BesEvidenceExpiryDate
);

/// <summary>The fields a query response may change: everything else on the ORS stays as submitted.</summary>
internal static class AddOverseasSiteResumeRules
{
    private static readonly string[] s_interimSiteFields =
    [
        "siteName",
        "addressLine1",
        "addressLine2",
        "townOrCity",
        "stateOrRegion",
        "postcode",
        "contactName",
        "contactEmail",
        "contactPhone",
    ];

    /// <summary>
    /// The ORS fields (country, coordinates, operations and the rest are locked; RA-935: an ORS update's route also
    /// accepts <see cref="AddedOrsAnswerFields"/>).
    /// </summary>
    public static readonly IReadOnlySet<string> SiteFields = new HashSet<string>(
        [.. s_interimSiteFields, "rejectedLoadsArrangements"],
        StringComparer.Ordinal
    );

    /// <summary>
    /// The interim site fields: name, address and contact details, no arrangements. RA-856 AC02B: and its country and
    /// recycling operations (the codes comma-joined, sorted).
    /// </summary>
    public static readonly IReadOnlySet<string> InterimSiteFields = new HashSet<string>(
        [.. s_interimSiteFields, "country", "operationCodes"],
        StringComparer.Ordinal
    );

    /// <summary>
    /// RA-935: the ORS's Basel/OECD codes (comma-joined, in order, at most <see cref="MaxBaselCodes"/>), recycling
    /// operations (comma-joined, sorted) and conditions of export (<c>true</c> or <c>false</c>), which an approved
    /// ORS's update may add while the ORS holds none (the operator backend decides which). Accepted only on a route
    /// that opts in (<see cref="AddOverseasSiteEndpoints.MapOverseasSiteResumeFromQuery"/>); locked on any other.
    /// </summary>
    public static readonly IReadOnlySet<string> AddedOrsAnswerFields = new HashSet<string>(
        [BaselCodes, OperationCodes, ConditionsOfExport],
        StringComparer.Ordinal
    );

    public const string BaselCodes = "baselCodes";

    public const string OperationCodes = "operationCodes";

    public const string ConditionsOfExport = "conditionsOfExport";

    /// <summary>
    /// RA-935: the slots an ORS holds its Basel/OECD codes in, in order (management-fe reads them there).
    /// <see cref="AddOverseasSiteResumeValidator.AddedOrsAnswerInvalidMessage"/> spells their count out ("one to
    /// three"); a validator test pins the two together.
    /// </summary>
    public static readonly IReadOnlyList<string> BaselCodeSlots = ["code1", "code2", "code3"];

    /// <summary>The most Basel/OECD codes an ORS can hold: one per <see cref="BaselCodeSlots"/> slot.</summary>
    public static int MaxBaselCodes => BaselCodeSlots.Count;

    /// <summary>The codes in a comma-joined value, in order; an empty entry (a stray comma) is dropped.</summary>
    public static string[] SplitCodes(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The longest value accepted for any field.</summary>
    public const int MaxValueLength = 4000;
}

/// <summary>
/// RA-698: request validation for add-ORS resume-from-query. Returns the
/// human-readable failure detail, or <c>null</c> when valid. Unknown or locked
/// field keys are refused rather than ignored, so a hand-crafted call cannot
/// overwrite the ORS's country, coordinates or recycling operations; values are
/// length-capped. The response must change something: a changed ORS or interim
/// site value, a new BES file, or a removed one.
/// </summary>
internal static class AddOverseasSiteResumeValidator
{
    public const string MissingResponderMessage =
        "responderContactDetails.fullName, .email and .role are all required";
    public const string NothingChangedMessage =
        "the response must change a site or interim site field, or add or remove a BES evidence file";
    public const string UnknownSiteFieldMessage = "site contains a field that cannot be changed in a query response";
    public const string UnknownInterimSiteFieldMessage =
        "interimSites[].changes contains a field that cannot be changed in a query response";
    public const string InterimSiteNotIdentifiedMessage = "each interim site change needs a siteNumber, siteId or changeId";
    public const string AddedInterimSiteInvalidMessage =
        "each addedInterimSites entry needs a changeId and its country, siteName, addressLine1, townOrCity, contactName, contactEmail, contactPhone and at least one operationCode";
    public const string RemovedInterimSiteNotIdentifiedMessage = "each removedInterimSites entry needs a siteNumber, siteId or changeId";
    public const string FieldTooLongMessage = "a changed value is too long";
    public const string BesFileIncompleteMessage = "each besEvidenceFiles entry needs a fileId, filename and s3Key";
    public const string RemovedBesFileIdInvalidMessage = "each removedBesFileIds entry must be a non-blank fileId";
    public const string AddedOrsAnswerInvalidMessage =
        "site.baselCodes must be one to three codes, site.operationCodes at least one code (each comma-joined) and site.conditionsOfExport true or false";

    /// <param name="request">The body.</param>
    /// <param name="acceptsAddedOrsAnswers">
    /// RA-935: whether the route accepts <see cref="AddOverseasSiteResumeRules.AddedOrsAnswerFields"/> (an ORS
    /// update's); otherwise they are locked like any other field outside <see cref="AddOverseasSiteResumeRules.SiteFields"/>.
    /// </param>
    public static string? Validate(AddOverseasSiteResumeRequest? request, bool acceptsAddedOrsAnswers = false)
    {
        if (request?.ResponderContactDetails is not { } responder
            || string.IsNullOrWhiteSpace(responder.FullName)
            || string.IsNullOrWhiteSpace(responder.Email)
            || string.IsNullOrWhiteSpace(responder.Role)
        )
        {
            return MissingResponderMessage;
        }

        var site = request.Site ?? [];
        if (
            site.Keys.Any(k =>
                !AddOverseasSiteResumeRules.SiteFields.Contains(k)
                && !(acceptsAddedOrsAnswers && AddOverseasSiteResumeRules.AddedOrsAnswerFields.Contains(k))
            )
        )
        {
            // Deliberately does not echo the offending key: unvalidated client input.
            return UnknownSiteFieldMessage;
        }

        if (site.Any(kv => !IsValidAddedOrsAnswer(kv.Key, kv.Value)))
        {
            return AddedOrsAnswerInvalidMessage;
        }

        var interimSites = request.InterimSites ?? [];
        var interimError = ValidateInterimSites(interimSites);
        if (interimError is not null)
        {
            return interimError;
        }

        var values = site.Values.Concat(interimSites.SelectMany(i => (i.Changes ?? []).Values));
        if (values.Any(v => v is { Length: > AddOverseasSiteResumeRules.MaxValueLength }))
        {
            return FieldTooLongMessage;
        }

        var besFiles = request.BesEvidenceFiles ?? [];
        var removed = request.RemovedBesFileIds ?? [];
        var besError = ValidateBesFiles(besFiles, removed);
        if (besError is not null)
        {
            return besError;
        }

        var addedInterimSites = request.AddedInterimSites ?? [];
        var removedInterimSites = request.RemovedInterimSites ?? [];
        if (addedInterimSites.Any(a => !IsCompleteAddition(a)))
        {
            return AddedInterimSiteInvalidMessage;
        }

        if (
            removedInterimSites.Any(r =>
                r is null || (r.SiteId is null && string.IsNullOrWhiteSpace(r.SiteNumber) && r.ChangeId is null)
            )
        )
        {
            return RemovedInterimSiteNotIdentifiedMessage;
        }

        var changesAnything =
            site.Count > 0
            || interimSites.Any(i => (i.Changes ?? []).Count > 0)
            || besFiles.Count > 0
            || removed.Count > 0
            || addedInterimSites.Count > 0
            || removedInterimSites.Count > 0;
        return changesAnything ? null : NothingChangedMessage;
    }

    // RA-856 AC02B: an added interim site is sent whole; the same required details the operator's own add-interim journey
    // asks for, length-capped like any other value.
    private static bool IsCompleteAddition(AddOverseasSiteAddedInterimSite? added) =>
        added is { ChangeId: not null, Details: { } d }
        && new[] { d.Country, d.SiteName, d.AddressLine1, d.TownOrCity, d.ContactName, d.ContactEmail, d.ContactPhone }.All(v =>
            !string.IsNullOrWhiteSpace(v) && v.Length <= AddOverseasSiteResumeRules.MaxValueLength
        )
        && new[] { d.AddressLine2, d.StateOrRegion, d.Postcode }.All(v =>
            v is null || v.Length <= AddOverseasSiteResumeRules.MaxValueLength
        )
        && d.OperationCodes is { Count: > 0 } codes
        && codes.All(c => !string.IsNullOrWhiteSpace(c) && c.Length <= AddOverseasSiteResumeRules.MaxValueLength);

    // RA-935: an added answer is a value the ORS can hold (none can be cleared: each is required); any other field is
    // checked elsewhere. Codes are comma-joined, none blank.
    private static bool IsValidAddedOrsAnswer(string field, string? value) =>
        field switch
        {
            AddOverseasSiteResumeRules.BaselCodes => WellFormedCodes(value) is { Length: > 0 } codes
                && codes.Length <= AddOverseasSiteResumeRules.MaxBaselCodes,
            AddOverseasSiteResumeRules.OperationCodes => WellFormedCodes(value) is { Length: > 0 },
            AddOverseasSiteResumeRules.ConditionsOfExport => value is "true" or "false",
            _ => true,
        };

    // The codes, or null when one is blank or a stray comma was dropped (the codes no longer join back to the value).
    private static string[]? WellFormedCodes(string? value)
    {
        var codes = AddOverseasSiteResumeRules.SplitCodes(value);
        return codes.Any(string.IsNullOrWhiteSpace) || string.Join(',', codes) != value ? null : codes;
    }

    private static string? ValidateInterimSites(IReadOnlyList<AddOverseasSiteInterimSiteChange> interimSites)
    {
        foreach (var interim in interimSites)
        {
            if (
                interim is null
                || (interim.SiteId is null && string.IsNullOrWhiteSpace(interim.SiteNumber) && interim.ChangeId is null)
            )
            {
                return InterimSiteNotIdentifiedMessage;
            }

            if ((interim.Changes ?? []).Keys.Any(k => !AddOverseasSiteResumeRules.InterimSiteFields.Contains(k)))
            {
                return UnknownInterimSiteFieldMessage;
            }
        }

        return null;
    }

    private static string? ValidateBesFiles(IReadOnlyList<AddOverseasSiteBesFile> besFiles, IReadOnlyList<string> removed)
    {
        if (
            besFiles.Any(f =>
                f is null
                || string.IsNullOrWhiteSpace(f.FileId)
                || string.IsNullOrWhiteSpace(f.Filename)
                || string.IsNullOrWhiteSpace(f.S3Key)
            )
        )
        {
            return BesFileIncompleteMessage;
        }

        return removed.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > AddOverseasSiteResumeRules.MaxValueLength)
            ? RemovedBesFileIdInvalidMessage
            : null;
    }
}

/// <summary>
/// RA-698: records the operator's answer to an add-ORS query.
/// </summary>
internal interface IAddOverseasSiteResumeService
{
    /// <summary>
    /// Validate the item is <c>queried</c>, apply the changed values to
    /// <c>payload.site</c> and its interim sites, stamp the response on the
    /// payload, move the item to <c>updated</c> (or, for an item queried after
    /// it was duly made, straight to assessment, as for any Standard-workflow
    /// resume) and record who responded, what changed (old and new) and the new
    /// BES files on the audit log. The <c>resume-during-*</c> transition is
    /// resolved from the item's own query audit entry. An item that has already
    /// left <c>queried</c> for a resume target succeeds: an identical response is
    /// an idempotent no-op, a differing one (a changed value or new BES file, as
    /// the operator backend resubmits after its own concurrent-edit 409) is
    /// applied to the site and audited without a transition; any other state is an
    /// <see cref="WorkItemActionFailureCode.InvalidTransition"/>. RA-667: <paramref name="expectedTypeId"/>, when
    /// given, is the type the route names; an item of another queryable type is refused.
    /// </summary>
    Task<WorkItemActionResult> ResumeFromQueryAsync(
        Guid workItemId,
        AddOverseasSiteResumeRequest request,
        ClaimsPrincipal user,
        string? expectedTypeId = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// RA-698 default <see cref="IAddOverseasSiteResumeService"/>, following
/// <c>ReAccreditationResumeService</c>: the response is written to the payload
/// before the transition (so a failed transition is retried with the values
/// already saved, never lost to an idempotent replay), then the transition,
/// then the audit entry. The status push for the move onto Updated is
/// suppressed for this type
/// (<see cref="IStandardLifecycleStrategy.PushesQueryResponseStatus"/>):
/// the operator journey sent this response and already holds that status.
/// </summary>
internal sealed class AddOverseasSiteResumeService(
    IWorkItemPersistence persistence,
    IWorkItemService engine,
    IWorkItemAuditAppender auditAppender,
    OverseasSiteQueryTypes queryTypes,
    ILogger<AddOverseasSiteResumeService> logger,
    TimeProvider? timeProvider = null
) : IAddOverseasSiteResumeService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>The same audit action id as re-accreditation's, so the application history renders it alike.</summary>
    public const string AuditAction = "query-responded";

    public const string AuditActionDisplayName = "Query responded";

    /// <summary>The display name of the entry for a differing replay applied after the item had already moved on.</summary>
    public const string ReplayAuditActionDisplayName = "Query response updated";

    /// <summary>The payload field the latest response is stamped under.</summary>
    public const string LatestResponsePayloadField = "latestQueryResponse";

    private const string InterimSitesField = "interimSites";

    private const string FileIdField = "fileId";

    private const string SiteIdField = "siteId";

    private const string InterimSiteChangesField = "interimSiteChanges";

    private const string ProposedField = "proposed";

    private const string RejectedLoadsWireField = "rejectedLoadsArrangements";

    private const string RepatriatedLoadsPayloadField = "repatriatedLoads";

    private const string BesEvidenceField = "besEvidence";

    // RA-856 AC02B: what the operator's response did to the item's interim sites, on payload.site.interimSiteChanges. An
    // entry it adds or a removal it makes carries the query round it was made in (the query's raised-at), so a later send
    // of the same round replaces it and a later round leaves it as the regulator's. A removal keeps the change it replaced.
    private const string ResponseRoundField = "inQueryResponse";

    private const string RemovedInResponseField = "removedInQueryResponse";

    private const string ReplacedChangeField = "replaced";

    private const string AddedInterimSitesField = "addedInterimSites";

    private const string RemovedInterimSitesField = "removedInterimSites";

    private const int MaxAssignAttempts = 4;

    private static readonly TimeSpan s_assignRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    public async Task<WorkItemActionResult> ResumeFromQueryAsync(
        Guid workItemId,
        AddOverseasSiteResumeRequest request,
        ClaimsPrincipal user,
        string? expectedTypeId = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);

        var workItem = await persistence.GetByIdAsync(workItemId, cancellationToken);
        if (workItem is null)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.WorkItemNotFound,
                $"No work item exists with id '{workItemId}'."
            );
        }

        // RA-667: a new ORS (approved or registered) is answered as an add-ORS is, through its own type's route.
        if (!queryTypes.IsQueryable(workItem.TypeId))
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.UnknownAction,
                queryTypes.NotQueryableMessage(workItemId, workItem.TypeId)
            );
        }

        if (expectedTypeId is not null && !string.Equals(workItem.TypeId, expectedTypeId, StringComparison.OrdinalIgnoreCase))
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.UnknownAction,
                $"Work item {workItemId} is of type '{workItem.TypeId}', not '{expectedTypeId}'."
            );
        }

        if (!string.Equals(workItem.StateId, StandardQueryActions.QueriedStateId, StringComparison.OrdinalIgnoreCase))
        {
            // A duplicate resubmit (a double-click) must not fail the retry; any
            // other state means this item was never waiting on this call.
            if (StandardQueryActions.ResumeTargetStates.Contains(workItem.StateId))
            {
                return await ReplayAsync(workItem, request, user, cancellationToken);
            }

            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Work item {workItemId} is in state '{workItem.StateId}' and cannot be resumed from a query."
            );
        }

        // The whole query audit entry, not just its action id: its CreatedBy
        // identifies the caseworker who queried, whom the item is re-assigned
        // to once the resume has landed.
        var queryEntry = FindQueryEntry(workItem);

        // RA-884: read as the query now stands (duly made whilst queried: resume-during-duly-made).
        var resumeActionId = StandardQueryActions.ResolveResumeActionId(
            StandardQueriedOrigin.EffectiveQueryActionId(workItem, queryEntry)
        );
        if (queryEntry is null || resumeActionId is null)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Work item {workItemId} is 'queried' but its query action could not be resolved "
                    + "from its audit history, so the matching resume action cannot be determined."
            );
        }

        var site = SubmissionPayload.ReadSite(workItem.Payload)?.DeepClone().AsBsonDocument;
        if (site is null)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Work item {workItemId} has no payload.site to apply the response to."
            );
        }

        // RA-856: an ORS update keeps the submitted values; the response's changes are worked out against a copy and
        // recorded on latestQueryResponse only.
        var separate = queryTypes.StoresResponseSeparately(workItem.TypeId);
        var (siteChanges, interimChanges, unmatchedInterimSites) = ApplyResponse(site, request, separate, queryEntry);
        // A retry after a failed transition finds the payload already updated, so
        // the diff above is empty: carry the original "from" values over from the
        // response stamped earlier in this same query round. (Not for a separately stored
        // response: the submitted values never change, so the diff is always complete.)
        var priorResponse = PriorResponseThisRound(workItem, queryEntry);
        if (priorResponse is not null && !separate)
        {
            siteChanges = MergeChanges(priorResponse.GetValue("siteChanges", null) as BsonDocument, siteChanges);
            interimChanges = MergeInterimChanges(priorResponse.GetValue(InterimSiteChangesField, null) as BsonArray, interimChanges);
        }

        AppendBesFiles(site, request.BesEvidenceFiles);
        LogUnmatchedInterimSites(workItemId, unmatchedInterimSites);

        var stampFailure = await StampAsync(workItemId, site, request, user, siteChanges, interimChanges, cancellationToken);
        if (stampFailure is not null)
        {
            return stampFailure;
        }

        var result = await engine.ApplyActionAsync(workItemId, resumeActionId, user, cancellationToken);
        if (!result.IsSuccess)
        {
            return result;
        }

        var besFiles = request.BesEvidenceFiles ?? [];
        await AppendAuditAsync(
            workItemId,
            AuditActionDisplayName,
            BuildAuditDetails(resumeActionId, request, siteChanges, interimChanges, unmatchedInterimSites),
            resumeActionId,
            user
        );

        logger.LogInformation(
            "Add-ORS work item {WorkItemId} resumed from query by {UserId} via {ActionId}: {SiteFieldCount} site field(s), {InterimCount} interim site(s), {BesCount} BES file(s)",
            workItemId,
            user.FindFirstValue("user:id"),
            resumeActionId,
            siteChanges.Count,
            interimChanges.Count,
            besFiles.Count
        );

        await RestoreQuerierAssignmentAsync(workItemId, result.WorkItem, queryEntry, user, cancellationToken);

        // Re-read so the response carries the audit entry the out-of-band
        // appender wrote and any re-established assignment.
        var refreshed = await persistence.GetByIdAsync(workItemId, cancellationToken);
        return refreshed is null ? result : WorkItemActionResult.Success(refreshed);
    }

    /// <summary>
    /// Applies the response's site values, interim structure and interim changes: to the payload, or (for a type that
    /// stores its response separately) to a copy of the submitted values, returning what changed.
    /// </summary>
    private static (Dictionary<string, FieldChange> SiteChanges, List<InterimSiteChange> InterimChanges, List<string> Unmatched) ApplyResponse(
        BsonDocument site,
        AddOverseasSiteResumeRequest request,
        bool separate,
        WorkItemAuditEntry? queryEntry
    )
    {
        var working = separate ? EffectiveSite(site) : site;
        var siteChanges = ApplyChanges(working, request.Site);
        if (!separate)
        {
            ApplyInterimStructure(site, request, RoundOf(queryEntry));
        }

        var interimChanges = ApplyInterimSiteChanges(working, request.InterimSites, out var unmatched);
        return (siteChanges, interimChanges, unmatched);
    }

    /// <summary>
    /// RA-856: a separately stored response never changes the submitted values, so a replay adds nothing when it records
    /// the same changes as the response already stamped; otherwise it adds nothing when it changes no value or structure.
    /// </summary>
    private static bool AddsNothing(
        bool separate,
        BsonDocument? priorResponse,
        Dictionary<string, FieldChange> siteChanges,
        List<InterimSiteChange> interimChanges,
        AddOverseasSiteResumeRequest request
    )
    {
        if (separate)
        {
            return SameAsPrior(priorResponse, siteChanges, interimChanges, request);
        }

        return siteChanges.Count == 0 && interimChanges.All(c => c.Changes.Count == 0) && SameInterimStructure(priorResponse, request);
    }

    /// <summary>The newest query audit entry that names its action (its CreatedBy is the caseworker who queried).</summary>
    private static WorkItemAuditEntry? FindQueryEntry(WorkItem workItem) =>
        workItem
            .AuditLog.Where(e => string.Equals(e.Action, AddOverseasSiteQueryService.AuditAction, StringComparison.Ordinal))
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefault(e => e.Details.GetValueOrDefault("actionId") is not null);

    private void LogUnmatchedInterimSites(Guid workItemId, List<string> unmatched)
    {
        if (unmatched.Count > 0)
        {
            logger.LogWarning(
                "Resume-from-query for work item {WorkItemId}: {Count} interim site change(s) matched no interim site on the payload and were recorded on the audit log only.",
                workItemId,
                unmatched.Count
            );
        }
    }

    /// <summary>
    /// A resume for an item that already left <c>queried</c>. The operator
    /// backend retries a resume it did not see succeed, and a second tab can
    /// add an answer or BES file after the first resume (the backend then
    /// refuses to mark the item Updated and the operator resubmits the fuller
    /// response). A response that adds nothing to what the payload already
    /// holds stays an idempotent no-op; one that differs (a changed value or a
    /// new BES file) is applied to the site, re-stamped as the latest response
    /// and audited, with no transition (the item has already moved).
    /// <c>submittedAt</c> and the responder are not compared: a retry sends a
    /// fresh timestamp.
    /// </summary>
    private async Task<WorkItemActionResult> ReplayAsync(
        WorkItem workItem,
        AddOverseasSiteResumeRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var workItemId = workItem.Id;
        var site = SubmissionPayload.ReadSite(workItem.Payload)?.DeepClone().AsBsonDocument;
        if (site is null)
        {
            return NoOpReplay(workItem);
        }

        var separate = queryTypes.StoresResponseSeparately(workItem.TypeId);
        var queryEntry = FindQueryEntry(workItem);
        var (siteChanges, interimChanges, unmatchedInterimSites) = ApplyResponse(site, request, separate, queryEntry);
        var newFileCount = AppendBesFiles(site, request.BesEvidenceFiles);
        var priorResponse = queryEntry is null ? null : PriorResponseThisRound(workItem, queryEntry);
        var removedFileIds = RemoveBesFiles(site, request.RemovedBesFileIds, StampedBesFileIds(priorResponse));
        // RA-856: a separately stored response never changes the submitted values, so a replay adds nothing when it
        // records the same changes as the response already stamped.
        var addsNothing = AddsNothing(separate, priorResponse, siteChanges, interimChanges, request);
        if (addsNothing && newFileCount == 0 && removedFileIds.Count == 0)
        {
            return NoOpReplay(workItem);
        }

        // Keep the original "from" values of this query round (the earlier response already applied some).
        if (priorResponse is not null && !separate)
        {
            siteChanges = MergeChanges(priorResponse.GetValue("siteChanges", null) as BsonDocument, siteChanges);
            interimChanges = MergeInterimChanges(priorResponse.GetValue(InterimSiteChangesField, null) as BsonArray, interimChanges);
        }

        LogUnmatchedInterimSites(workItemId, unmatchedInterimSites);
        var stampFailure = await StampAsync(workItemId, site, request, user, siteChanges, interimChanges, cancellationToken);
        if (stampFailure is not null)
        {
            return stampFailure;
        }

        await AppendAuditAsync(
            workItemId,
            ReplayAuditActionDisplayName,
            BuildAuditDetails(null, request, siteChanges, interimChanges, unmatchedInterimSites, removedFileIds),
            workItem.StateId,
            user
        );
        logger.LogInformation(
            "Add-ORS work item {WorkItemId} in state '{StateId}': a differing resume replay was applied ({SiteFieldCount} site field(s), {InterimCount} interim site(s), {BesCount} new and {RemovedCount} removed BES file(s)).",
            workItemId,
            workItem.StateId,
            siteChanges.Count,
            interimChanges.Count,
            newFileCount,
            removedFileIds.Count
        );

        var refreshed = await persistence.GetByIdAsync(workItemId, cancellationToken);
        return WorkItemActionResult.Success(refreshed ?? workItem);
    }

    private WorkItemActionResult NoOpReplay(WorkItem workItem)
    {
        logger.LogInformation(
            "Resume-from-query for work item {WorkItemId} is a no-op: already in state '{StateId}'.",
            workItem.Id,
            workItem.StateId
        );
        return WorkItemActionResult.IdempotentReplay(workItem);
    }

    private Dictionary<string, string?> BuildAuditDetails(
        string? resumeActionId,
        AddOverseasSiteResumeRequest request,
        Dictionary<string, FieldChange> siteChanges,
        List<InterimSiteChange> interimChanges,
        List<string> unmatchedInterimSites,
        List<string>? removedFileIds = null
    ) =>
        new()
        {
            ["actionId"] = resumeActionId,
            ["responderFullName"] = request.ResponderContactDetails?.FullName,
            ["responderEmail"] = request.ResponderContactDetails?.Email,
            ["responderRole"] = request.ResponderContactDetails?.Role,
            ["submittedAt"] = (request.SubmittedAt ?? _timeProvider.GetUtcNow().UtcDateTime).ToString("O", CultureInfo.InvariantCulture),
            ["siteChanges"] = JsonSerializer.Serialize(ToWire(siteChanges), s_json),
            [InterimSiteChangesField] = JsonSerializer.Serialize(
                interimChanges.Select(c => new { c.SiteId, c.SiteNumber, c.ChangeId, changes = ToWire(c.Changes) }),
                s_json
            ),
            [AddedInterimSitesField] = JsonSerializer.Serialize(request.AddedInterimSites ?? [], s_json),
            [RemovedInterimSitesField] = JsonSerializer.Serialize(request.RemovedInterimSites ?? [], s_json),
            ["unmatchedInterimSites"] = string.Join(",", unmatchedInterimSites),
            ["fileReferences"] = string.Join(
                ";",
                (request.BesEvidenceFiles ?? []).Select(f => $"bes-evidence:{f.FileId}:{f.Filename}")
            ),
            ["removedFileReferences"] = string.Join(";", (removedFileIds ?? []).Select(id => $"bes-evidence:{id}")),
        };

    private async Task AppendAuditAsync(
        Guid workItemId,
        string displayName,
        Dictionary<string, string?> details,
        string contextId,
        ClaimsPrincipal user
    )
    {
        var appended = await auditAppender.AppendAsync(
            workItemId,
            action: AuditAction,
            actionDisplayName: displayName,
            details: details,
            user,
            // The write is committed: the audit record of what changed must be written regardless.
            CancellationToken.None
        );
        if (!appended)
        {
            logger.LogError(
                "Query-responded audit entry could not be appended to work item {WorkItemId} ({Context}).",
                workItemId,
                contextId
            );
        }
    }

    /// <summary>A changed field's value before and after the response.</summary>
    private sealed record FieldChange(string? From, string? To);

    private sealed record InterimSiteChange(
        int? SiteId,
        string? SiteNumber,
        Dictionary<string, FieldChange> Changes,
        Guid? ChangeId = null
    );

    private static Dictionary<string, object?> ToWire(Dictionary<string, FieldChange> changes) =>
        changes.ToDictionary(kv => kv.Key, kv => (object?)new { from = kv.Value.From, to = kv.Value.To });

    /// <summary>Sets each changed value on <paramref name="target"/>, returning only the ones that differ.</summary>
    private static Dictionary<string, FieldChange> ApplyChanges(BsonDocument target, Dictionary<string, string?>? changes)
    {
        var applied = new Dictionary<string, FieldChange>(StringComparer.Ordinal);
        foreach (var (field, value) in changes ?? [])
        {
            var previous = ReadPrevious(target, field);
            if (string.Equals(previous, value, StringComparison.Ordinal))
            {
                continue;
            }

            Write(target, field, value);
            applied[field] = new FieldChange(previous, value);
        }

        return applied;
    }

    /// <summary>
    /// A field's value as a response carries it. The wire key (and the audit/latest-response key) stays as the
    /// operator backend sends it; the payload holds some fields under another key or shape (see <see cref="Write"/>).
    /// </summary>
    private static string? ReadPrevious(BsonDocument target, string field)
    {
        switch (field)
        {
            case AddOverseasSiteResumeRules.OperationCodes:
                return ReadCodes(target);
            case AddOverseasSiteResumeRules.BaselCodes:
                return ReadBaselCodes(target);
            case AddOverseasSiteResumeRules.ConditionsOfExport:
                return ReadFlag(target, field);
            default:
                var payloadKey = PayloadKey(field);
                return ReadString(target, payloadKey) ?? (payloadKey == field ? null : ReadString(target, field));
        }
    }

    /// <summary>Sets a field's value as the payload holds it.</summary>
    private static void Write(BsonDocument target, string field, string? value)
    {
        switch (field)
        {
            // RA-856 AC02B: an interim site's recycling operations are sent as one comma-joined value but held as a
            // list; RA-935: an ORS's too.
            case AddOverseasSiteResumeRules.OperationCodes:
                target[field] = new BsonArray(AddOverseasSiteResumeRules.SplitCodes(value).Select(c => (BsonValue)c));
                return;
            // RA-935: the codes fill the slots in order; a slot left over is cleared, so none of the old codes remain.
            case AddOverseasSiteResumeRules.BaselCodes:
                var codes = AddOverseasSiteResumeRules.SplitCodes(value);
                for (var i = 0; i < AddOverseasSiteResumeRules.BaselCodeSlots.Count; i++)
                {
                    if (i < codes.Length)
                    {
                        target[AddOverseasSiteResumeRules.BaselCodeSlots[i]] = codes[i];
                    }
                    else
                    {
                        target.Remove(AddOverseasSiteResumeRules.BaselCodeSlots[i]);
                    }
                }

                return;
            // RA-935: held as a flag (the validator lets only "true" or "false" through).
            case AddOverseasSiteResumeRules.ConditionsOfExport:
                target[field] = value is null ? BsonNull.Value : new BsonBoolean(value == "true");
                return;
            default:
                var payloadKey = PayloadKey(field);
                target[payloadKey] = value is null ? BsonNull.Value : new BsonString(value);
                if (payloadKey != field)
                {
                    target.Remove(field);
                }

                return;
        }
    }

    // RA-935: the ORS's Basel/OECD codes comma-joined in slot order (null when it holds none).
    private static string? ReadBaselCodes(BsonDocument document)
    {
        var codes = AddOverseasSiteResumeRules
            .BaselCodeSlots.Select(slot => ReadString(document, slot))
            .Where(c => !string.IsNullOrWhiteSpace(c));
        var joined = string.Join(',', codes);
        return joined.Length > 0 ? joined : null;
    }

    // A site's operation codes as the comma-joined, sorted value a response carries (null when it holds none: RA-935,
    // an empty list too, as an ORS imported without them holds).
    private static string? ReadCodes(BsonDocument document) =>
        document.TryGetValue(AddOverseasSiteResumeRules.OperationCodes, out var codes) && codes is BsonArray { Count: > 0 } list
            ? string.Join(',', list.Where(c => c.IsString).Select(c => c.AsString).Order(StringComparer.Ordinal))
            : null;

    private static string? ReadString(BsonDocument document, string key) =>
        document.TryGetValue(key, out var existing) && existing.IsString ? existing.AsString : null;

    // RA-935: a flag as the "true" or "false" a response carries (null when it holds none).
    private static string? ReadFlag(BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var flag) || !flag.IsBoolean)
        {
            return null;
        }

        return flag.AsBoolean ? "true" : "false";
    }

    /// <summary>
    /// The operator backend submits the site's rejected-loads text as
    /// <c>repatriatedLoads</c> but answers a query with
    /// <c>rejectedLoadsArrangements</c>; management-fe reads the former.
    /// </summary>
    private static string PayloadKey(string wireField) =>
        string.Equals(wireField, RejectedLoadsWireField, StringComparison.Ordinal) ? RepatriatedLoadsPayloadField : wireField;

    /// <summary>The response stamped since the item was last queried, if any (the item is still queried, so only a failed earlier attempt can have left one).</summary>
    private static BsonDocument? PriorResponseThisRound(WorkItem workItem, WorkItemAuditEntry queryEntry)
    {
        if (
            !workItem.Payload.TryGetValue(LatestResponsePayloadField, out var latest)
            || latest is not BsonDocument document
            || !document.TryGetValue("respondedAt", out var respondedAt)
            || !respondedAt.IsBsonDateTime
        )
        {
            return null;
        }

        return respondedAt.ToUniversalTime() >= queryEntry.CreatedAt.ToUniversalTime() ? document : null;
    }

    private static Dictionary<string, FieldChange> MergeChanges(BsonDocument? prior, Dictionary<string, FieldChange> fresh)
    {
        var merged = new Dictionary<string, FieldChange>(fresh, StringComparer.Ordinal);
        foreach (var element in prior ?? new BsonDocument())
        {
            if (element.Value is not BsonDocument change)
            {
                continue;
            }

            var from = change.GetValue("from", BsonNull.Value);
            var original = from.IsString ? from.AsString : null;
            string? to;
            if (merged.TryGetValue(element.Name, out var latest))
            {
                to = latest.To;
            }
            else
            {
                to = change.GetValue("to", BsonNull.Value) is { IsString: true } t ? t.AsString : null;
            }

            merged[element.Name] = new FieldChange(original, to);
        }

        return merged.Where(kv => !string.Equals(kv.Value.From, kv.Value.To, StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    private static List<InterimSiteChange> MergeInterimChanges(BsonArray? prior, List<InterimSiteChange> fresh)
    {
        var merged = fresh.ToList();
        foreach (var entry in (prior ?? new BsonArray()).OfType<BsonDocument>())
        {
            var earlier = new InterimSiteChange(SiteIdOf(entry), SiteNumberOf(entry), [], ReadGuid(entry, "changeId"));
            var existing = merged.FindIndex(c => SameAnswer(c, earlier));
            var priorChanges = entry.GetValue("changes", null) as BsonDocument;
            // A later answer to the same site keeps its own identity and each field's original "from".
            if (existing >= 0)
            {
                merged[existing] = merged[existing] with { Changes = MergeChanges(priorChanges, merged[existing].Changes) };
            }
            else
            {
                merged.Add(earlier with { Changes = MergeChanges(priorChanges, []) });
            }
        }

        return merged;
    }

    private static bool SameAnswer(InterimSiteChange a, InterimSiteChange b) =>
        a.ChangeId == b.ChangeId
        && (a.ChangeId is not null || SameInterimSite(a.SiteId, a.SiteNumber, b.SiteId, b.SiteNumber));

    /// <summary>The <c>fileId</c>s on the response stamped earlier this query round: the only files a replay may remove.</summary>
    private static HashSet<string> StampedBesFileIds(BsonDocument? stampedResponse)
    {
        var files = stampedResponse?.GetValue("besEvidenceFiles", null) as BsonArray;
        return (files ?? [])
            .OfType<BsonDocument>()
            .Select(f => f.GetValue(FileIdField, BsonNull.Value))
            .Where(v => v.IsString)
            .Select(v => v.AsString)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Removes from <c>site.besEvidence.files</c> the requested <c>fileId</c>s that a response of this query round
    /// stamped (<paramref name="removable"/>) and that the site still holds; returns the ids removed. A file that
    /// predates the query, or an id not held, is ignored, so a replay of the same removal is a no-op.
    /// </summary>
    private static List<string> RemoveBesFiles(BsonDocument site, IReadOnlyList<string>? requested, HashSet<string> removable)
    {
        var ids = (requested ?? []).Where(removable.Contains).ToHashSet(StringComparer.Ordinal);
        if (
            ids.Count == 0
            || !site.TryGetValue(BesEvidenceField, out var evidence)
            || evidence is not BsonDocument evidenceDocument
            || !evidenceDocument.TryGetValue("files", out var list)
            || list is not BsonArray files
        )
        {
            return [];
        }

        var removed = new List<string>();
        for (var i = files.Count - 1; i >= 0; i--)
        {
            if (files[i] is BsonDocument file && file.GetValue(FileIdField, BsonNull.Value) is { IsString: true } id && ids.Contains(id.AsString))
            {
                removed.Add(id.AsString);
                files.RemoveAt(i);
            }
        }

        removed.Reverse();
        return removed;
    }

    /// <summary>Appends the response's new BES files to <c>site.besEvidence.files</c>, skipping any <c>fileId</c> already there; returns how many were added.</summary>
    private static int AppendBesFiles(BsonDocument site, IReadOnlyList<AddOverseasSiteBesFile>? files)
    {
        if (files is null || files.Count == 0)
        {
            return 0;
        }

        if (!site.TryGetValue(BesEvidenceField, out var evidence) || evidence is not BsonDocument evidenceDocument)
        {
            evidenceDocument = [];
            site[BesEvidenceField] = evidenceDocument;
        }

        if (!evidenceDocument.TryGetValue("files", out var list) || list is not BsonArray existing)
        {
            existing = [];
            evidenceDocument["files"] = existing;
        }

        var known = existing
            .OfType<BsonDocument>()
            .Select(f => f.GetValue(FileIdField, BsonNull.Value))
            .Where(v => v.IsString)
            .Select(v => v.AsString)
            .ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var file in files.Where(f => known.Add(f.FileId!)))
        {
            added++;
            existing.Add(
                new BsonDocument
                {
                    [FileIdField] = file.FileId,
                    ["filename"] = file.Filename,
                    ["contentType"] = Text(file.ContentType),
                    ["s3Key"] = file.S3Key,
                    ["s3Bucket"] = Text(file.S3Bucket),
                    ["besEvidenceValidFromDate"] = Text(file.BesEvidenceValidFromDate),
                    ["besEvidenceExpiryDate"] = Text(file.BesEvidenceExpiryDate),
                    // The operator backend only forwards files that passed its scan, so the site copy is Clean;
                    // management-fe findFile reads this record first and serves only Clean files.
                    ["scanStatus"] = "Clean",
                }
            );
        }

        return added;
    }

    private static List<InterimSiteChange> ApplyInterimSiteChanges(
        BsonDocument site,
        IReadOnlyList<AddOverseasSiteInterimSiteChange>? requested,
        out List<string> unmatched
    )
    {
        unmatched = [];
        var applied = new List<InterimSiteChange>();
        var interimSites = site.TryGetValue(InterimSitesField, out var list) && list.IsBsonArray ? list.AsBsonArray : null;

        foreach (var change in requested ?? [])
        {
            var interim = change.ChangeId is null ? FindInterimSite(interimSites, change) : null;
            var target = change.ChangeId is { } changeId ? AddedInterimSite(site, changeId) : RequestedInterimSite(site, interim);
            if (target is null)
            {
                unmatched.Add(
                    change.SiteNumber
                        ?? change.SiteId?.ToString(CultureInfo.InvariantCulture)
                        ?? change.ChangeId?.ToString()
                        ?? string.Empty
                );
                continue;
            }

            // RA-872: recorded under this item's own id and number, which a response can name differently.
            applied.Add(
                new InterimSiteChange(
                    SiteIdOf(interim) ?? change.SiteId,
                    SiteNumberOf(interim) ?? change.SiteNumber,
                    ApplyChanges(target, change.Changes),
                    change.ChangeId
                )
            );
        }

        return applied;
    }

    // RA-667: the proposed details of the interim site the request adds with this change.
    private static BsonDocument? AddedInterimSite(BsonDocument site, Guid changeId) =>
        site.TryGetValue(InterimSiteChangesField, out var list) && list.IsBsonArray
            ? list
                .AsBsonArray.OfType<BsonDocument>()
                .Where(c => ReadGuid(c, "changeId") == changeId && ReadString(c, "action") == "add")
                .Select(c => c.GetValue("proposed", BsonNull.Value) as BsonDocument)
                .FirstOrDefault(p => p is not null)
            : null;

    // RA-667: an existing interim site as the request leaves it, which is what a query response answers: the proposed
    // details of the request's change to it, if any; none if the request removes it; otherwise its own record.
    private static BsonDocument? RequestedInterimSite(BsonDocument site, BsonDocument? interim)
    {
        if (interim is null
            || !interim.TryGetValue(SiteIdField, out var siteId)
            || !siteId.IsNumeric
            || !site.TryGetValue(InterimSiteChangesField, out var list)
            || !list.IsBsonArray)
            return interim;
        var change = list
            .AsBsonArray.OfType<BsonDocument>()
            .FirstOrDefault(c =>
                c.TryGetValue("interimSiteId", out var id) && id.IsNumeric && id.ToInt64() == siteId.ToInt64()
                && ReadString(c, "action") is "change" or "remove"
            );
        if (change is null)
            return interim;
        return ReadString(change, "action") == "remove"
            ? null
            : change.GetValue("proposed", BsonNull.Value) as BsonDocument;
    }

    // A changeId as the operator backend's JSON leaves it (a string), or as a BSON UUID.
    private static Guid? ReadGuid(BsonDocument document, string key) =>
        document.GetValue(key, BsonNull.Value) switch
        {
            { IsString: true } s when Guid.TryParse(s.AsString, out var id) => id,
            { IsGuid: true } g => g.AsGuid,
            _ => null,
        };

    // The whole list is searched by id before any number is tried, so a legacy site with no id and the same number,
    // listed first, cannot take a change meant for the site that holds the id.
    private static BsonDocument? FindInterimSite(BsonArray? interimSites, AddOverseasSiteInterimSiteChange change)
    {
        var sites = interimSites?.OfType<BsonDocument>().ToList() ?? [];
        return (change.SiteId is { } id ? sites.Find(i => SiteIdOf(i) == id) : null) ?? sites.Find(i => Matches(i, change));
    }

    private static bool Matches(BsonDocument interim, AddOverseasSiteInterimSiteChange change) =>
        SameInterimSite(change.SiteId, change.SiteNumber, SiteIdOf(interim), SiteNumberOf(interim));

    // One interim site: the same id when both have one, otherwise the same number (in any case). RA-872: the id never
    // changes, but the domain model migration can renumber a site (SN-0101 becomes 001), so a response can name it by
    // a number this item has never held.
    private static bool SameInterimSite(int? siteId, string? siteNumber, int? otherSiteId, string? otherSiteNumber) =>
        siteId is { } id && otherSiteId is { } otherId
            ? id == otherId
            : !string.IsNullOrWhiteSpace(siteNumber)
                && string.Equals(siteNumber, otherSiteNumber, StringComparison.OrdinalIgnoreCase);

    private static int? SiteIdOf(BsonDocument? interim) =>
        interim?.GetValue(SiteIdField, BsonNull.Value) is { IsNumeric: true } id ? id.ToInt32() : null;

    private static string? SiteNumberOf(BsonDocument? interim) =>
        interim?.GetValue("siteNumber", BsonNull.Value) is { IsString: true } number ? number.AsString : null;

    private async Task<WorkItemActionResult?> StampAsync(
        Guid workItemId,
        BsonDocument updatedSite,
        AddOverseasSiteResumeRequest request,
        ClaimsPrincipal user,
        Dictionary<string, FieldChange> siteChanges,
        List<InterimSiteChange> interimChanges,
        CancellationToken cancellationToken
    )
    {
        // Single-field writes, never a whole-payload replace (which would
        // round-trip the document and could add explicit nulls to indexed fields).
        var siteMatched = await persistence.SetPayloadFieldAsync(
            workItemId,
            SubmissionPayload.SiteField,
            updatedSite,
            cancellationToken
        );

        var latest = new BsonDocument
        {
            ["respondedAt"] = _timeProvider.GetUtcNow().UtcDateTime,
            ["respondedBy"] = Text(user.FindFirstValue("user:id")),
            ["submittedAt"] = (request.SubmittedAt ?? _timeProvider.GetUtcNow().UtcDateTime),
            ["responderContactDetails"] = new BsonDocument
            {
                ["fullName"] = request.ResponderContactDetails?.FullName,
                ["email"] = request.ResponderContactDetails?.Email,
                ["role"] = request.ResponderContactDetails?.Role,
            },
            ["siteChanges"] = ChangesToBson(siteChanges),
            [InterimSiteChangesField] = InterimChangesToBson(interimChanges),
            [AddedInterimSitesField] = AddedToBson(request.AddedInterimSites),
            [RemovedInterimSitesField] = RemovedToBson(request.RemovedInterimSites),
            ["besEvidenceFiles"] = new BsonArray(
                (request.BesEvidenceFiles ?? [])
                .Where(f => request.RemovedBesFileIds?.Contains(f.FileId) != true)
                .Select(f => new BsonDocument
                {
                    [FileIdField] = f.FileId,
                    ["filename"] = f.Filename,
                    ["contentType"] = Text(f.ContentType),
                    ["s3Key"] = f.S3Key,
                    ["s3Bucket"] = Text(f.S3Bucket),
                    ["besEvidenceValidFromDate"] = Text(f.BesEvidenceValidFromDate),
                    ["besEvidenceExpiryDate"] = Text(f.BesEvidenceExpiryDate),
                })
            ),
        };

        var latestMatched =
            siteMatched
            && await persistence.SetPayloadFieldAsync(workItemId, LatestResponsePayloadField, latest, cancellationToken);

        return latestMatched
            ? null
            : WorkItemActionResult.Failure(
                WorkItemActionFailureCode.WorkItemNotFound,
                $"No work item exists with id '{workItemId}'."
            );
    }

    private static BsonValue Text(string? value) => value is null ? BsonNull.Value : new BsonString(value);

    private static BsonArray InterimChangesToBson(List<InterimSiteChange> interimChanges) =>
        new(
            interimChanges.Select(c =>
                new BsonDocument
                {
                    [SiteIdField] = c.SiteId is { } siteId ? new BsonInt32(siteId) : BsonNull.Value,
                    ["siteNumber"] = Text(c.SiteNumber),
                    ["changes"] = ChangesToBson(c.Changes),
                }
                // RA-667: only on an interim site the request adds.
                .Add("changeId", c.ChangeId?.ToString(), c.ChangeId is not null)
            )
        );

    /// <summary>
    /// RA-856: the site as the request leaves it: the proposed values (an ORS update's) laid over the ORS's own, on a
    /// copy. Changes are worked out against it and never written back, so the submitted values stay as sent.
    /// </summary>
    private static BsonDocument EffectiveSite(BsonDocument site)
    {
        var effective = site.DeepClone().AsBsonDocument;
        if (effective.TryGetValue(ProposedField, out var proposed) && proposed is BsonDocument proposedValues)
        {
            foreach (var element in proposedValues)
            {
                effective[element.Name] = element.Value;
            }
        }

        return effective;
    }

    /// <summary>RA-856: whether the changes are exactly those of the response stamped earlier this query round.</summary>
    private static bool SameAsPrior(
        BsonDocument? prior,
        Dictionary<string, FieldChange> siteChanges,
        List<InterimSiteChange> interimChanges,
        AddOverseasSiteResumeRequest request
    ) =>
        prior is not null
        && ChangesToBson(siteChanges).Equals(prior.GetValue("siteChanges", null))
        && InterimChangesToBson(interimChanges).Equals(prior.GetValue(InterimSiteChangesField, null))
        && SameInterimStructure(prior, request);

    /// <summary>RA-856 AC02B: whether the response's added and removed interim sites are those of the response stamped earlier.</summary>
    private static bool SameInterimStructure(BsonDocument? prior, AddOverseasSiteResumeRequest request) =>
        AddedToBson(request.AddedInterimSites).Equals(
            prior?.GetValue(AddedInterimSitesField, null) as BsonArray ?? new BsonArray()
        )
        && RemovedToBson(request.RemovedInterimSites).Equals(
            prior?.GetValue(RemovedInterimSitesField, null) as BsonArray ?? new BsonArray()
        );

    private static BsonArray AddedToBson(IReadOnlyList<AddOverseasSiteAddedInterimSite>? added) =>
        new(
            (added ?? []).Select(a => new BsonDocument
            {
                ["changeId"] = a.ChangeId?.ToString(),
                ["details"] = DetailsToBson(a.Details),
            })
        );

    private static BsonArray RemovedToBson(IReadOnlyList<AddOverseasSiteRemovedInterimSite>? removed) =>
        new(
            (removed ?? []).Select(r => new BsonDocument
            {
                [SiteIdField] = r.SiteId is { } siteId ? new BsonInt32(siteId) : BsonNull.Value,
                ["siteNumber"] = Text(r.SiteNumber),
                ["changeId"] = Text(r.ChangeId?.ToString()),
            })
        );

    private static BsonDocument DetailsToBson(AddOverseasSiteInterimDetails? d) =>
        new()
        {
            ["country"] = Text(d?.Country),
            ["siteName"] = Text(d?.SiteName),
            ["addressLine1"] = Text(d?.AddressLine1),
            ["addressLine2"] = Text(d?.AddressLine2),
            ["townOrCity"] = Text(d?.TownOrCity),
            ["stateOrRegion"] = Text(d?.StateOrRegion),
            ["postcode"] = Text(d?.Postcode),
            ["contactName"] = Text(d?.ContactName),
            ["contactEmail"] = Text(d?.ContactEmail),
            ["contactPhone"] = Text(d?.ContactPhone),
            ["operationCodes"] = new BsonArray((d?.OperationCodes ?? []).Select(c => (BsonValue)c)),
        };

    private static string RoundOf(WorkItemAuditEntry? queryEntry) =>
        queryEntry?.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// RA-856 AC02B: puts the interim sites the operator added and removed in this response on the item's
    /// <c>interimSiteChanges</c>, as it leaves the request. The response is cumulative, so what an earlier send of this
    /// round put there is replaced (a change a removal replaced comes back first). An addition becomes an <c>add</c>
    /// entry; the removal of an existing interim site replaces the request's <c>change</c> to it with a <c>remove</c>; the
    /// removal of an interim site the request adds flags its <c>add</c>. Entries and flags carry the round, so a later
    /// round leaves them as the regulator's.
    /// </summary>
    private static void ApplyInterimStructure(BsonDocument site, AddOverseasSiteResumeRequest request, string round)
    {
        var added = request.AddedInterimSites ?? [];
        var removed = request.RemovedInterimSites ?? [];
        var held = site.TryGetValue(InterimSiteChangesField, out var existing) && existing.IsBsonArray
            ? existing.AsBsonArray.OfType<BsonDocument>().ToList()
            : [];
        if (held.Count == 0 && added.Count == 0 && removed.Count == 0)
        {
            return;
        }

        var kept = DropThisRound(held, round);
        var interimSites = site.TryGetValue(InterimSitesField, out var list) && list.IsBsonArray ? list.AsBsonArray : null;
        ApplyRemovals(kept, removed, interimSites, round);
        AppendAdditions(kept, added, round);

        site[InterimSiteChangesField] = new BsonArray(kept);
    }

    // What an earlier send of this round put on the item is dropped (a change a removal replaced comes back first).
    private static List<BsonDocument> DropThisRound(List<BsonDocument> held, string round)
    {
        var kept = new List<BsonDocument>();
        foreach (var entry in held)
        {
            if (ReadString(entry, ResponseRoundField) == round)
            {
                if (entry.GetValue(ReplacedChangeField, BsonNull.Value) is BsonDocument replaced)
                {
                    kept.Add(replaced);
                }

                continue;
            }

            if (ReadString(entry, RemovedInResponseField) == round)
            {
                entry.Remove(RemovedInResponseField);
            }

            kept.Add(entry);
        }

        return kept;
    }

    private static void ApplyRemovals(List<BsonDocument> kept, IReadOnlyList<AddOverseasSiteRemovedInterimSite> removed, BsonArray? interimSites, string round)
    {
        foreach (var removal in removed)
        {
            if (removal.ChangeId is { } submittedAdd)
            {
                var add = kept.Find(e => ReadGuid(e, "changeId") == submittedAdd && ReadString(e, "action") == "add");
                if (add is not null)
                {
                    add[RemovedInResponseField] = round;
                }

                continue;
            }

            var interim = FindInterimSite(interimSites, new AddOverseasSiteInterimSiteChange(removal.SiteId, removal.SiteNumber, null));
            if (SiteIdOf(interim) is not { } siteId)
            {
                continue;
            }

            var replacedChange = kept.Find(e => ReadString(e, "action") == "change" && InterimSiteIdOf(e) == siteId);
            kept.RemoveAll(e => ReferenceEquals(e, replacedChange));
            var entry = new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "remove",
                ["interimSiteId"] = siteId,
                [ResponseRoundField] = round,
            };
            if (replacedChange is not null)
            {
                entry[ReplacedChangeField] = replacedChange;
            }

            kept.Add(entry);
        }
    }

    private static void AppendAdditions(List<BsonDocument> kept, IReadOnlyList<AddOverseasSiteAddedInterimSite> added, string round)
    {
        foreach (var addition in added)
        {
            kept.Add(
                new BsonDocument
                {
                    ["changeId"] = addition.ChangeId?.ToString(),
                    ["action"] = "add",
                    [ProposedField] = DetailsToBson(addition.Details),
                    [ResponseRoundField] = round,
                }
            );
        }
    }

    private static int? InterimSiteIdOf(BsonDocument change) =>
        change.GetValue("interimSiteId", BsonNull.Value) is { IsNumeric: true } id ? id.ToInt32() : null;

    private static BsonDocument ChangesToBson(Dictionary<string, FieldChange> changes)
    {
        var document = new BsonDocument();
        foreach (var (field, change) in changes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            document[field] = new BsonDocument
            {
                ["from"] = Text(change.From),
                ["to"] = Text(change.To),
            };
        }

        return document;
    }

    private async Task RestoreQuerierAssignmentAsync(
        Guid workItemId,
        WorkItem? current,
        WorkItemAuditEntry queryEntry,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (current is null || !string.IsNullOrWhiteSpace(current.AssignedToId))
            {
                return;
            }

            var querierId = queryEntry.CreatedBy;
            if (string.IsNullOrWhiteSpace(querierId))
            {
                logger.LogWarning(
                    "Work item {WorkItemId} resumed from query while unassigned, but the query audit entry records no raising user.",
                    workItemId
                );
                return;
            }

            // The resume's post-action hooks write to the same document, some
            // on the background queue, so the assignment can lose the
            // optimistic-concurrency race: retry, re-reading each time.
            for (var attempt = 1; attempt <= MaxAssignAttempts; attempt++)
            {
                var assignResult = await engine.AssignAsync(
                    workItemId,
                    querierId,
                    queryEntry.CreatedByName,
                    user,
                    cancellationToken
                );
                if (assignResult.IsSuccess || assignResult.IsIdempotentReplay)
                {
                    return;
                }

                if (assignResult.FailureCode != WorkItemActionFailureCode.ConcurrencyConflict || attempt == MaxAssignAttempts)
                {
                    logger.LogError(
                        "Work item {WorkItemId} resumed from query but could not be re-assigned to {UserId} ({FailureCode}); it remains unassigned.",
                        workItemId,
                        querierId,
                        assignResult.FailureCode
                    );
                    return;
                }

                await Task.Delay(s_assignRetryDelay * attempt, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Work item {WorkItemId} resumed from query but its assignment could not be restored.", workItemId);
        }
    }
}
