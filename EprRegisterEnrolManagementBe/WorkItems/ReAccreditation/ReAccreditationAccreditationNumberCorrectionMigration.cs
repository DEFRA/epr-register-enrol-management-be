using System.Text.RegularExpressions;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// RA-785: corrects one wrongly issued accreditation number on a
/// re-accreditation work item, driven entirely by configuration, so a new
/// correction is a config change and a redeploy rather than a code release.
/// The operator backend has the same settings and applies first: it checks
/// things this side can't (numbers its applications replaced, its domain
/// model), so set Apply here only once the backend has logged its APPLIED
/// line. Otherwise case management could show the new number while the
/// operator service keeps the old one.
///
/// <para><strong>Settings</strong>, under <see cref="SectionName"/>:</para>
/// <list type="bullet">
///   <item><c>Mode</c>: <c>Off</c> (the default), <c>DryRun</c> or
///   <c>Apply</c>. Any other value logs an error and does nothing.</item>
///   <item><c>Ticket</c>: the ticket that asked for the correction, a Jira key
///   such as <c>RA-785</c> or an incident such as <c>INC1234567</c>. It is the
///   audit entry's reason and, once the config is valid, starts every log
///   line.</item>
///   <item><c>OldNumber</c> and <c>NewNumber</c>: the number the work item
///   holds now and the number it should hold. Both must be real-format
///   accreditation numbers with the same year, agency, process and material;
///   the organisation digits and sequence may differ, as a renewal's can.</item>
///   <item><c>SpotCheckConfirmedBy</c>: whoever reviewed the dry run against
///   the live records. Apply without it logs an error and runs as a dry
///   run. Not logged: it is a person's name, and cdp-app-config's history
///   records it.</item>
/// </list>
///
/// <para><strong>How it decides.</strong> The work item is found by the number
/// it holds in <c>payload.accreditationId</c>. Exactly one item holds the old
/// number and none holds the new one: correct it. None holds the old number and
/// exactly one holds the new one, with an <c>accreditation-number-corrected</c>
/// audit entry from the old number to the new one: already done, so nothing is
/// written. A restart with the settings left in place finds it done, until the
/// data moves on, when it aborts at Error: set Mode to Off once confirmed.
/// Anything else aborts and writes nothing: a human decides. That includes the
/// new number held without that audit entry, so a mistyped old number can't
/// read as "already done".</para>
///
/// <para>The write is one atomic update filtered on the item still holding the
/// old number (<see cref="IWorkItemPersistence.CorrectPayloadFieldAsync"/>):
/// it sets the number and appends the <c>accreditation-number-corrected</c>
/// audit entry together, so the entry never describes a change that didn't
/// happen. No state change. Earlier audit entries that quote the old number are
/// history and stay as they are. Every instance runs this at startup, so two
/// can race: the loser's write misses, it reads the item again, and reports the
/// correction as already done. A failure anywhere in the run is logged here,
/// with the ticket and the exception type only, rather than left to the
/// migration runner.</para>
/// </summary>
internal sealed class ReAccreditationAccreditationNumberCorrectionMigration(
    IConfiguration configuration,
    ILogger<ReAccreditationAccreditationNumberCorrectionMigration> logger,
    TimeProvider? timeProvider = null
) : IWorkItemMigration
{
    public const string SectionName = "Migrations:AccreditationNumberCorrection";

    // Contract with management-fe (renders the details rows) and mgmt-tests
    // (asserts them on the Application history tab). Do not change one side.
    public const string AuditAction = "accreditation-number-corrected";
    public const string AuditActionDisplayName = "Accreditation number corrected";
    public const string AuditCreatedBy = "migration";

    /// <summary>
    /// The audit entry's "by" name, with the ticket in it, so entries match the
    /// RA-691 ones already in prod ("Migration: RA-691 accreditation number
    /// correction").
    /// </summary>
    internal static string AuditCreatedByName(string ticket) =>
        $"Migration: {ticket} accreditation number correction";

    private const string OperatorOrgNumberField = "operatorOrgNumber";
    private const string ApplicationReferenceField = "applicationReference";

    // A Jira key (RA-785) or a ServiceNow incident (INC1234567).
    private static readonly Regex s_ticket = new(
        @"^([A-Z][A-Z0-9]+-[0-9]+|INC[0-9]+)$",
        RegexOptions.None,
        TimeSpan.FromMilliseconds(250)
    );

    // A{yy}{agency and process:2}{org:6}{sequence:4}{material:2}. The year,
    // agency, process and material are the application's own, so they must not
    // change; the organisation digits and sequence may.
    private const int YearAgencyAndProcessLength = 5;
    private const int MaterialLength = 2;

    internal enum RunMode
    {
        Off,
        DryRun,
        Apply,
    }

    // The same names as the operator backend's migration's outcomes, so the
    // two services' tests read the same.
    internal enum Outcome
    {
        Off,
        Invalid,
        DryRun,
        Applied,
        AlreadyDone,
        Aborted,
        NotWritten,
    }

    private sealed record Correction(string Ticket, string OldNumber, string NewNumber);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Name => "ReAccreditation: config-driven accreditation number correction";

    /// <summary>
    /// The audit entry a correction appends. Shared with the mgmt-tests
    /// fixture (<see cref="ReAccreditationTestOrganisationFixtures"/>) so the
    /// two cannot drift.
    /// </summary>
    internal static WorkItemAuditEntry BuildAuditEntry(
        string from,
        string to,
        string reason,
        DateTime createdAt
    ) =>
        new()
        {
            Action = AuditAction,
            ActionDisplayName = AuditActionDisplayName,
            CreatedAt = createdAt,
            CreatedBy = AuditCreatedBy,
            CreatedByName = AuditCreatedByName(reason),
            Details = new Dictionary<string, string?>
            {
                ["from"] = from,
                ["to"] = to,
                ["reason"] = reason,
            },
        };

    public async Task ApplyAsync(IWorkItemPersistence persistence, CancellationToken cancellationToken) =>
        await RunAsync(persistence, cancellationToken);

    internal async Task<Outcome> RunAsync(
        IWorkItemPersistence persistence,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(persistence);

        var section = configuration.GetSection(SectionName);
        var mode = ParseMode(section["Mode"]);
        if (mode == RunMode.Off)
        {
            return Outcome.Off;
        }

        var correction = TryReadCorrection(section, mode);
        if (correction is null)
        {
            return Outcome.Invalid;
        }

        var apply = mode == RunMode.Apply && HasSpotCheck(section, correction);
        try
        {
            return await CorrectAsync(persistence, correction, apply, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Planning writes nothing and the write is one atomic update, so
            // nothing more was written. (A write-concern or network error can
            // arrive after the update was applied; the next start then finds it
            // already done.) The type only: a driver message can quote a document.
            logger.LogError(
                "{Ticket} Accreditation number correction failed with {ExceptionType}; nothing more was written.",
                correction.Ticket,
                ex.GetType().Name
            );
            return Outcome.NotWritten;
        }
    }

    private async Task<Outcome> CorrectAsync(
        IWorkItemPersistence persistence,
        Correction correction,
        bool apply,
        CancellationToken cancellationToken
    )
    {
        logger.LogInformation(
            "{Ticket} Accreditation number correction starting. Mode={Mode}. {OldNumber} -> {NewNumber}",
            correction.Ticket,
            apply ? "APPLY" : "DRY RUN",
            correction.OldNumber,
            correction.NewNumber
        );

        var holdingOld = await FindHoldingAsync(persistence, correction.OldNumber, cancellationToken);
        var holdingNew = await FindHoldingAsync(persistence, correction.NewNumber, cancellationToken);

        if (holdingOld.Count == 0 && holdingNew.Count == 1 && WasCorrected(holdingNew[0], correction))
        {
            LogItem("already done", correction, holdingNew[0]);
            return Outcome.AlreadyDone;
        }

        if (holdingOld.Count != 1 || holdingNew.Count != 0)
        {
            logger.LogError(
                "{Ticket} Accreditation number correction ABORTED, nothing written: expected one work item holding {OldNumber} "
                    + "and none holding {NewNumber}, or, once done, one holding the new number with its "
                    + "correction in the audit log; found {OldCount} ({OldItems}) and {NewCount} ({NewItems}).",
                correction.Ticket,
                correction.OldNumber,
                correction.NewNumber,
                holdingOld.Count,
                Ids(holdingOld),
                holdingNew.Count,
                Ids(holdingNew)
            );
            return Outcome.Aborted;
        }

        var item = holdingOld[0];
        if (!apply)
        {
            LogItem("DRY RUN would correct", correction, item);
            return Outcome.DryRun;
        }

        var written = await persistence.CorrectPayloadFieldAsync(
            item.Id,
            ReAccreditationAccreditationNumber.PayloadKey,
            correction.OldNumber,
            correction.NewNumber,
            BuildAuditEntry(
                correction.OldNumber,
                correction.NewNumber,
                correction.Ticket,
                _timeProvider.GetUtcNow().UtcDateTime
            ),
            cancellationToken
        );
        if (!written)
        {
            return await ReportLostRaceAsync(persistence, correction, item, cancellationToken);
        }

        LogItem("APPLIED, spot check confirmed", correction, item);
        return Outcome.Applied;
    }

    // The write is filtered on the old number, so it only misses if something
    // changed the number between planning and now: usually another instance
    // starting at the same time and applying it first, which is not an error.
    private async Task<Outcome> ReportLostRaceAsync(
        IWorkItemPersistence persistence,
        Correction correction,
        WorkItem item,
        CancellationToken cancellationToken
    )
    {
        var now = (await FindHoldingAsync(persistence, correction.NewNumber, cancellationToken))
            .FirstOrDefault(w => w.Id == item.Id);
        if (now is not null && WasCorrected(now, correction))
        {
            LogItem("already done by another instance", correction, now);
            return Outcome.AlreadyDone;
        }

        logger.LogError(
            "{Ticket} Accreditation number correction: work item {WorkItemId} no longer holds {OldNumber}; it "
                + "changed after planning, so the number was not corrected. Re-run the dry run to see its current "
                + "state.",
            correction.Ticket,
            item.Id,
            correction.OldNumber
        );
        return Outcome.NotWritten;
    }

    private static Task<IReadOnlyList<WorkItem>> FindHoldingAsync(
        IWorkItemPersistence persistence,
        string number,
        CancellationToken cancellationToken
    ) =>
        persistence.FindByPayloadFieldAsync(
            ReAccreditationType.Id,
            ReAccreditationAccreditationNumber.PayloadKey,
            number,
            cancellationToken
        );

    // Unset or blank is Off. Only the three names are accepted, so a number
    // such as 2 is not taken as Apply.
    private static RunMode? ParseMode(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            null or "" or "OFF" => RunMode.Off,
            "DRYRUN" => RunMode.DryRun,
            "APPLY" => RunMode.Apply,
            _ => null,
        };

    private Correction? TryReadCorrection(IConfigurationSection section, RunMode? mode)
    {
        var ticket = section["Ticket"]?.Trim();
        var oldNumber = section["OldNumber"]?.Trim();
        var newNumber = section["NewNumber"]?.Trim();
        var problem = mode is null
            ? $"Mode '{section["Mode"]}' is not Off, DryRun or Apply"
            : DescribeProblem(ticket, oldNumber, newNumber);
        if (problem is null)
        {
            return new Correction(ticket!, oldNumber!, newNumber!);
        }

        logger.LogError("{Ticket} Accreditation number correction: {Problem}; nothing done.", ticket, problem);
        return null;
    }

    private bool HasSpotCheck(IConfigurationSection section, Correction correction)
    {
        if (!string.IsNullOrWhiteSpace(section["SpotCheckConfirmedBy"]))
        {
            return true;
        }

        logger.LogError(
            "{Ticket} Accreditation number correction: Mode is Apply but SpotCheckConfirmedBy is not set, so "
                + "running as a DRY RUN. Set it to whoever reviewed the dry-run output against the live records.",
            correction.Ticket
        );
        return false;
    }

    /// <summary>Why the settings can't be used, or null when they can.</summary>
    internal static string? DescribeProblem(string? ticket, string? oldNumber, string? newNumber)
    {
        if (string.IsNullOrEmpty(ticket) || !s_ticket.IsMatch(ticket))
        {
            return $"Ticket '{ticket}' is not a Jira key such as RA-785 or an incident such as INC1234567";
        }

        if (!ReAccreditationAccreditationNumber.IsRealFormat(oldNumber))
        {
            return $"OldNumber '{oldNumber}' is not an accreditation number";
        }

        if (!ReAccreditationAccreditationNumber.IsRealFormat(newNumber))
        {
            return $"NewNumber '{newNumber}' is not an accreditation number";
        }

        if (oldNumber == newNumber)
        {
            return $"OldNumber and NewNumber are both {oldNumber}";
        }

        if (oldNumber[..YearAgencyAndProcessLength] != newNumber[..YearAgencyAndProcessLength])
        {
            return $"OldNumber {oldNumber} and NewNumber {newNumber} differ in their year, agency or process";
        }

        if (oldNumber[^MaterialLength..] != newNumber[^MaterialLength..])
        {
            return $"OldNumber {oldNumber} and NewNumber {newNumber} are for different materials";
        }

        return null;
    }

    // The item holds the new number because this correction put it there: its
    // audit log has the entry from the old number to the new one.
    private static bool WasCorrected(WorkItem item, Correction correction) =>
        item.AuditLog.Exists(e =>
            e.Action == AuditAction
            && e.Details is { } details
            && details.GetValueOrDefault("from") == correction.OldNumber
            && details.GetValueOrDefault("to") == correction.NewNumber
        );

    private static string Ids(IReadOnlyList<WorkItem> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.Select(i => i.Id));

    // One line per work item, with its identifiers as separate fields so they
    // can be searched. The organisation's name is left out: its number is
    // enough, and a sole trader's name is a person's.
    private void LogItem(string outcome, Correction correction, WorkItem item) =>
        logger.LogInformation(
            "{Ticket} Accreditation number correction {Outcome}: work item {WorkItemId} (org {OrgNumber}, application "
                + "{ApplicationReference}, state {StateId}): {OldNumber} -> {NewNumber}",
            correction.Ticket,
            outcome,
            item.Id,
            ReadPayloadField(item.Payload, OperatorOrgNumberField),
            ReadPayloadField(item.Payload, ApplicationReferenceField),
            item.StateId,
            correction.OldNumber,
            correction.NewNumber
        );

    private static string? ReadPayloadField(BsonDocument? payload, string field) =>
        payload is not null
        && payload.TryGetValue(field, out var value)
        && !value.IsBsonNull
            ? value.ToString()
            : null;
}
