using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// RA-883 remediation: Exim Routes UK Ltd (organisation 500038) has changed its registered office,
/// and ReEx already holds the new one. The operator backend seeds each re-accreditation case with a
/// copy of the address taken when the application was started, so this one-off correction rewrites
/// <c>payload.companyRegisteredAddress</c> and <c>payload.companyRegisterAddressPostcode</c> on that
/// organisation's cases, in every year. Those are the only copies of the address in case
/// management: the Applications page and the read-only admin view show the payload.
///
/// <para><strong>Nothing else changes.</strong> No audit entry is written, existing audit entries
/// (which record the address as it was) are not rewritten, and state, references, task data,
/// <see cref="WorkItem.LastModifiedAt"/> and assignment stay as they are (see
/// <see cref="IWorkItemPersistence.CompareAndSetPayloadFieldAsync"/>, which does bump
/// <see cref="WorkItem.Version"/> so a concurrent load, mutate, replace cannot write the old address
/// back).</para>
///
/// <para><strong>Matching rule.</strong> A case belongs to the organisation by its
/// <c>operatorOrgNumber</c> (<see cref="OrganisationNumber"/>), never by its address text alone: a
/// different organisation could share an office, so a case carrying another organisation's number is
/// left alone, and a case holding the old address with no number at all cannot be attributed, so it
/// aborts the run for a person to look at. Every case for the organisation must hold the old
/// address, the new one, or none, and the old or new postcode, or none; anything else aborts. Every
/// case is planned before anything is written, so an abort means no writes at all. Finding no case
/// is not an error: the organisation may have no case in an environment.</para>
///
/// <para><strong>Removal.</strong> A one-off: RA-923 tracks deleting this class, its registration in
/// <c>ReAccreditationModule</c> and <see cref="NoOpHostedLifecycleService"/> (once RA-764's migration is
/// gone too), together with the operator backend's twin.</para>
///
/// <para><strong>Rollout order.</strong> Apply the operator backend's RA-883 correction first, then this
/// one. A draft that is still holding the old address in the backend and is submitted after this has run
/// would create a new case that copies the old address. If the order cannot be kept, leave this flag on
/// and restart the service after the backend's apply, until the dry run finds nothing to correct.</para>
///
/// <para><strong>Gates</strong> (keys mirroring the operator backend's RA-883 migration), all
/// required before a single write:</para>
/// <list type="number">
///   <item><see cref="EnabledConfigKey"/>: off by default. On its own it is a dry run that logs each
///   planned correction and writes nothing.</item>
///   <item><see cref="ApplyConfigKey"/>: writes the corrections.</item>
///   <item><see cref="SpotCheckConfirmedByConfigKey"/>: names whoever reviewed the dry-run output;
///   without it an Apply run logs an error and stays a dry run.</item>
/// </list>
///
/// <para><strong>Why a hosted lifecycle service, not an <see cref="IWorkItemMigration"/>.</strong>
/// The migration runner starts before the journey-test fixtures are reset on every boot, so a
/// correction made by the runner could be undone on the e2e stack. <see cref="StartedAsync"/> runs
/// after every hosted service has started. Production runs exactly the same path; only
/// configuration gates it.</para>
/// </summary>
internal sealed class ReAccreditationOrganisationAddressCorrectionMigration(
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    ILogger<ReAccreditationOrganisationAddressCorrectionMigration> logger
) : NoOpHostedLifecycleService
{
    public const string ConfigSection = "Migrations:Ra883OrganisationAddressCorrection";
    public const string EnabledConfigKey = ConfigSection + ":Enabled";
    public const string ApplyConfigKey = ConfigSection + ":Apply";
    public const string SpotCheckConfirmedByConfigKey = ConfigSection + ":SpotCheckConfirmedBy";

    public const int OrganisationNumber = 500038;
    public const string OldAddress = "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
    public const string OldPostcode = "WC2H 9JQ";
    public const string NewAddress = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
    public const string NewPostcode = "N7 0LD";

    internal const string AddressField = "companyRegisteredAddress";
    internal const string PostcodeField = "companyRegisterAddressPostcode";
    internal const string OperatorOrgNumberField = "operatorOrgNumber";

    /// <summary>What one run did. Returned for tests; the logs say the same.</summary>
    internal enum RunResult
    {
        Disabled,
        Aborted,
        NothingToDo,
        DryRun,
        Applied,
    }

    // Which value a stored string is. Other aborts the run.
    private enum Held
    {
        Nothing,
        Old,
        New,
        Other,
    }

    private bool IsEnabled => configuration.GetValue(EnabledConfigKey, false);

    public override async Task StartedAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            // Resolved inside the try: constructing the Mongo-backed persistence probes the database.
            var persistence = serviceProvider.GetRequiredService<IWorkItemPersistence>();
            await ApplyAsync(persistence, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "RA-883 organisation address correction failed; continuing startup. Some cases may be "
                    + "corrected and others not: re-run the dry run to see which. Will retry on next boot."
            );
        }
    }

    internal async Task<RunResult> ApplyAsync(
        IWorkItemPersistence persistence,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(persistence);

        if (!IsEnabled)
        {
            return RunResult.Disabled;
        }

        var confirmedBy = ResolveConfirmedBy();
        var candidates = await FindCandidatesAsync(persistence, cancellationToken);

        // Plan every candidate before writing any: an abort on the second must not leave the first
        // corrected.
        var (toCorrect, abortReason) = Plan(candidates);
        if (abortReason is not null)
        {
            logger.LogError("RA-883 ABORTED, nothing written: {Reason}", abortReason);
            return RunResult.Aborted;
        }

        if (toCorrect.Count == 0)
        {
            logger.LogInformation(
                "RA-883 complete. Nothing to correct: {Found} case(s) found for organisation {Org}.",
                candidates.Count,
                OrganisationNumber
            );
            return RunResult.NothingToDo;
        }

        if (confirmedBy is null)
        {
            LogDryRun(toCorrect);
            return RunResult.DryRun;
        }

        await CorrectAsync(persistence, toCorrect, confirmedBy, cancellationToken);
        return RunResult.Applied;
    }

    // The reviewer's name for an applied run, or null for a dry run. Apply without a spot-check name
    // falls back to a dry run, loudly.
    private string? ResolveConfirmedBy()
    {
        var apply = configuration.GetValue(ApplyConfigKey, false);
        var confirmedBy = configuration.GetValue<string?>(SpotCheckConfirmedByConfigKey);
        if (apply && string.IsNullOrWhiteSpace(confirmedBy))
        {
            logger.LogError(
                "RA-883 organisation address correction: {ApplyKey} is set but {SpotCheckKey} is not, "
                    + "so running as a DRY RUN. Set it to the name of whoever reviewed the dry-run "
                    + "output against the live records.",
                ApplyConfigKey,
                SpotCheckConfirmedByConfigKey
            );
            apply = false;
        }

        logger.LogInformation(
            apply
                ? "RA-883 organisation address correction starting. Mode=APPLY. Spot-check confirmed by {ConfirmedBy}."
                : "RA-883 organisation address correction starting. Mode=DRY RUN (nothing will be written). {ConfirmedBy}",
            apply ? confirmedBy : string.Empty
        );
        return apply ? confirmedBy : null;
    }

    // By the organisation's number, and by either address or postcode (to find a case with no number at
    // all). The postcodes catch an address that differs from the exact text only by stray spaces.
    private static async Task<IReadOnlyList<WorkItem>> FindCandidatesAsync(
        IWorkItemPersistence persistence,
        CancellationToken cancellationToken
    )
    {
        var found = new Dictionary<Guid, WorkItem>();
        foreach (
            var (field, value) in new (string, BsonValue)[]
            {
                (OperatorOrgNumberField, OrganisationNumber),
                (AddressField, OldAddress),
                (AddressField, NewAddress),
                (PostcodeField, OldPostcode),
                (PostcodeField, NewPostcode),
            }
        )
        {
            foreach (
                var item in await persistence.FindByPayloadFieldAsync(
                    ReAccreditationType.Id,
                    field,
                    value,
                    cancellationToken
                )
            )
            {
                found[item.Id] = item;
            }
        }

        return [.. found.Values];
    }

    private sealed record Correction(
        WorkItem Item,
        string StoredAddress,
        Held Address,
        string? StoredPostcode,
        Held Postcode
    );

    /// <summary>The cases to correct, or why the whole run must abort. Writes nothing.</summary>
    private (List<Correction> ToCorrect, string? AbortReason) Plan(IReadOnlyList<WorkItem> candidates)
    {
        var toCorrect = new List<Correction>();
        foreach (var item in candidates)
        {
            var (correction, abortReason) = Decide(item);
            if (abortReason is not null)
            {
                return (toCorrect, abortReason);
            }

            if (correction is not null)
            {
                toCorrect.Add(correction);
            }
        }

        return (toCorrect, null);
    }

    /// <summary>What to do with one candidate: a correction, nothing, or why the run must abort.</summary>
    private (Correction? Correction, string? AbortReason) Decide(WorkItem item)
    {
        var address = ReadString(item.Payload, AddressField);
        var postcode = ReadString(item.Payload, PostcodeField);
        var heldAddress = HeldAddress(address);
        var heldPostcode = HeldPostcode(postcode);

        // A number that is missing, null, or not a whole number cannot attribute the case to anyone.
        var number = 0;
        var hasUsableNumber =
            item.Payload.TryGetValue(OperatorOrgNumberField, out var orgNumber)
            && !orgNumber.IsBsonNull
            && BsonWholeNumber.TryGet(orgNumber, 0, 999_999, out number);
        if (!hasUsableNumber)
        {
            return heldAddress is Held.Old or Held.New
                ? (null, $"work item {item.Id} holds \"{address}\" but has no usable operatorOrgNumber, so it cannot be attributed to organisation {OrganisationNumber}.")
                : (null, null);
        }

        if (number != OrganisationNumber)
        {
            logger.LogInformation(
                "RA-883 work item {WorkItemId} carries operatorOrgNumber {OrgNumber}, not {Org}; left alone.",
                item.Id,
                orgNumber,
                OrganisationNumber
            );
            return (null, null);
        }

        if (heldAddress == Held.Other || heldPostcode == Held.Other)
        {
            return (
                null,
                $"work item {item.Id} holds address \"{address}\" and postcode \"{postcode}\"; expected "
                    + $"the old address \"{OldAddress}\" ({OldPostcode}), the new one, or neither."
            );
        }

        if (heldAddress == Held.Nothing)
        {
            return heldPostcode == Held.Nothing
                ? (null, null)
                : (null, $"work item {item.Id} holds postcode \"{postcode}\" but no address.");
        }

        var needsWrite = heldAddress == Held.Old || heldPostcode == Held.Old;
        if (!needsWrite)
        {
            logger.LogInformation(
                "RA-883 work item {WorkItemId} already holds {NewAddress}; skipping.",
                item.Id,
                NewAddress
            );
            return (null, null);
        }

        return (new Correction(item, address!, heldAddress, postcode, heldPostcode), null);
    }

    private void LogDryRun(List<Correction> toCorrect)
    {
        foreach (var correction in toCorrect)
        {
            var item = correction.Item;
            logger.LogInformation(
                "RA-883 DRY RUN would correct work item {WorkItemId} ({ApplicationReference}, "
                    + "accreditation year {Year}): {Change}",
                item.Id,
                ReadString(item.Payload, "applicationReference"),
                item.Payload.TryGetValue("accreditationYear", out var year) ? year.ToString() : "?",
                Describe(correction)
            );
        }

        logger.LogInformation("RA-883 DRY RUN complete. Would correct: {Count}.", toCorrect.Count);
    }

    // The stored values and what is written, so a reviewer can tell which field changes.
    private static string Describe(Correction correction)
    {
        var address = correction.Address == Held.Old
            ? $"address \"{correction.StoredAddress}\" -> \"{NewAddress}\""
            : "address unchanged";
        var postcode = correction.Postcode == Held.Old
            ? $"postcode \"{correction.StoredPostcode}\" -> \"{NewPostcode}\""
            : "postcode unchanged";
        return $"{address}, {postcode}";
    }

    private async Task CorrectAsync(
        IWorkItemPersistence persistence,
        List<Correction> toCorrect,
        string confirmedBy,
        CancellationToken cancellationToken
    )
    {
        var corrected = 0;
        foreach (var correction in toCorrect)
        {
            if (await CorrectOneAsync(persistence, correction, cancellationToken))
            {
                corrected++;
                logger.LogInformation(
                    "RA-883 APPLIED: work item {WorkItemId}: {Change}. Spot check confirmed by {ConfirmedBy}",
                    correction.Item.Id,
                    Describe(correction),
                    confirmedBy
                );
            }
        }

        logger.LogInformation(
            "RA-883 complete. Corrected: {Corrected} of {Planned}. Spot check confirmed by {ConfirmedBy}.",
            corrected,
            toCorrect.Count,
            confirmedBy
        );
    }

    // The address first, then the postcode; each guarded on the value planned from, so a case
    // that changed after planning is left as it is and the next run re-plans from fresh data.
    private async Task<bool> CorrectOneAsync(
        IWorkItemPersistence persistence,
        Correction correction,
        CancellationToken cancellationToken
    )
    {
        if (
            correction.Address == Held.Old
            && !await persistence.CompareAndSetPayloadFieldAsync(
                correction.Item.Id,
                AddressField,
                correction.StoredAddress,
                NewAddress,
                cancellationToken
            )
        )
        {
            logger.LogWarning(
                "RA-883 work item {WorkItemId} no longer holds the address it was planned from; nothing written.",
                correction.Item.Id
            );
            return false;
        }

        if (
            correction.Postcode == Held.Old
            && !await persistence.CompareAndSetPayloadFieldAsync(
                correction.Item.Id,
                PostcodeField,
                correction.StoredPostcode!,
                NewPostcode,
                cancellationToken
            )
        )
        {
            logger.LogError(
                "RA-883 work item {WorkItemId} no longer holds the postcode it was planned from; the address was corrected, the postcode was not.",
                correction.Item.Id
            );
            return false;
        }

        return true;
    }

    private static Held HeldAddress(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return Held.Nothing;
        }

        var collapsed = Collapse(stored);
        if (string.Equals(collapsed, OldAddress, StringComparison.Ordinal))
        {
            return Held.Old;
        }

        return string.Equals(collapsed, NewAddress, StringComparison.Ordinal) ? Held.New : Held.Other;
    }

    private static Held HeldPostcode(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return Held.Nothing;
        }

        var collapsed = Collapse(stored);
        if (string.Equals(collapsed, OldPostcode, StringComparison.OrdinalIgnoreCase))
        {
            return Held.Old;
        }

        return string.Equals(collapsed, NewPostcode, StringComparison.OrdinalIgnoreCase)
            ? Held.New
            : Held.Other;
    }

    // Trims and collapses runs of whitespace, so stray spaces in a stored value do not hide a match.
    private static string Collapse(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? ReadString(BsonDocument payload, string field) =>
        payload.TryGetValue(field, out var value) && value.IsString ? value.AsString : null;
}
