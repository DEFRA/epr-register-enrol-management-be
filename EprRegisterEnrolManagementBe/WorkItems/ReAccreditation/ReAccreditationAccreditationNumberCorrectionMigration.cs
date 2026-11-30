using System.Text.RegularExpressions;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// RA-785: corrects one wrongly issued accreditation number on a
/// re-accreditation work item, driven entirely by configuration, so a new
/// correction is a config change and a redeploy rather than a code release.
/// The operator backend has the same settings and is switched on with it.
///
/// <para><strong>Settings</strong>, under <see cref="SectionName"/>:</para>
/// <list type="bullet">
///   <item><c>Mode</c>: <c>Off</c> (the default), <c>DryRun</c> or
///   <c>Apply</c>. Any other value logs an error and does nothing.</item>
///   <item><c>Ticket</c>: the Jira ticket that asked for the correction, such
///   as <c>RA-785</c>. It is the audit entry's reason.</item>
///   <item><c>OldNumber</c> and <c>NewNumber</c>: the number the work item
///   holds now and the number it should hold. Both must be real-format
///   accreditation numbers for the same year and material.</item>
///   <item><c>SpotCheckConfirmedBy</c>: whoever reviewed the dry run against
///   the live records. Apply without it logs an error and runs as a dry
///   run.</item>
/// </list>
///
/// <para><strong>How it decides.</strong> The work item is found by the number
/// it holds in <c>payload.accreditationId</c>. Exactly one item holds the old
/// number and none holds the new one: correct it. None holds the old number and
/// exactly one holds the new one: already done, so nothing is written, and a
/// restart with the settings left in place changes nothing. Anything else
/// aborts and writes nothing: a human decides.</para>
///
/// <para>The write is one atomic update filtered on the item still holding the
/// old number (<see cref="IWorkItemPersistence.CorrectPayloadFieldAsync"/>):
/// it sets the number and appends the <c>accreditation-number-corrected</c>
/// audit entry together, so the entry never describes a change that didn't
/// happen. No state change. Earlier audit entries that quote the old number are
/// history and stay as they are.</para>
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
    public const string AuditCreatedByName = "Migration: accreditation number correction";

    private const string LogPrefix = "Accreditation number correction";

    private static readonly Regex s_ticket = new(
        @"^RA-\d+$",
        RegexOptions.None,
        TimeSpan.FromMilliseconds(250)
    );

    // A{yy}{agency:2}{org:6}{sequence:4}{material:2}
    private const int YearLength = 3;
    private const int MaterialLength = 2;

    internal enum RunMode
    {
        Off,
        DryRun,
        Apply,
    }

    internal enum Outcome
    {
        Disabled,
        Invalid,
        Aborted,
        AlreadyDone,
        DryRun,
        Corrected,
        LostTheRace,
    }

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Name => "ReAccreditation: config-driven accreditation number correction";

    /// <summary>The audit entry a correction appends.</summary>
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
            CreatedByName = AuditCreatedByName,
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
        var modeValue = section["Mode"];
        if (string.IsNullOrWhiteSpace(modeValue))
        {
            return Outcome.Disabled;
        }

        if (!Enum.TryParse<RunMode>(modeValue.Trim(), ignoreCase: true, out var mode)
            || !Enum.IsDefined(mode))
        {
            logger.LogError(
                "{LogPrefix}: Mode {Mode} is not Off, DryRun or Apply; nothing done.",
                LogPrefix,
                modeValue
            );
            return Outcome.Invalid;
        }

        if (mode == RunMode.Off)
        {
            return Outcome.Disabled;
        }

        var ticket = section["Ticket"]?.Trim();
        var oldNumber = section["OldNumber"]?.Trim();
        var newNumber = section["NewNumber"]?.Trim();
        var problem = Validate(ticket, oldNumber, newNumber);
        if (problem is not null)
        {
            logger.LogError("{LogPrefix}: {Problem}; nothing done.", LogPrefix, problem);
            return Outcome.Invalid;
        }

        var confirmedBy = section["SpotCheckConfirmedBy"]?.Trim();
        if (mode == RunMode.Apply && string.IsNullOrWhiteSpace(confirmedBy))
        {
            logger.LogError(
                "{LogPrefix} {Ticket}: Mode is Apply but SpotCheckConfirmedBy is not set, so running "
                    + "as a DRY RUN. Set it to whoever reviewed the dry-run output against the live records.",
                LogPrefix,
                ticket
            );
            mode = RunMode.DryRun;
        }

        var modeLabel = mode == RunMode.Apply ? "APPLY" : "DRY RUN";
        logger.LogInformation(
            "{LogPrefix} {Ticket} starting. Mode={Mode}. {OldNumber} -> {NewNumber}",
            LogPrefix,
            ticket,
            modeLabel,
            oldNumber,
            newNumber
        );

        var holdingOld = await persistence.FindByPayloadFieldAsync(
            ReAccreditationType.Id,
            ReAccreditationAccreditationNumber.PayloadKey,
            oldNumber!,
            cancellationToken
        );
        var holdingNew = await persistence.FindByPayloadFieldAsync(
            ReAccreditationType.Id,
            ReAccreditationAccreditationNumber.PayloadKey,
            newNumber!,
            cancellationToken
        );

        if (holdingOld.Count == 0 && holdingNew.Count == 1)
        {
            logger.LogInformation(
                "{LogPrefix} {Ticket} {Mode}: work item {WorkItemId} ({Organisation}) already holds "
                    + "{NewNumber}; nothing to do.",
                LogPrefix,
                ticket,
                modeLabel,
                holdingNew[0].Id,
                Describe(holdingNew[0]),
                newNumber
            );
            return Outcome.AlreadyDone;
        }

        if (holdingOld.Count != 1 || holdingNew.Count != 0)
        {
            logger.LogError(
                "{LogPrefix} {Ticket} ABORTED, nothing written: expected exactly one work item holding "
                    + "{OldNumber} and none holding {NewNumber}; found {OldCount} ({OldItems}) and "
                    + "{NewCount} ({NewItems}).",
                LogPrefix,
                ticket,
                oldNumber,
                newNumber,
                holdingOld.Count,
                Ids(holdingOld),
                holdingNew.Count,
                Ids(holdingNew)
            );
            return Outcome.Aborted;
        }

        var item = holdingOld[0];
        if (mode == RunMode.DryRun)
        {
            logger.LogInformation(
                "{LogPrefix} {Ticket} DRY RUN would correct work item {WorkItemId} ({Organisation}): "
                    + "{OldNumber} -> {NewNumber}",
                LogPrefix,
                ticket,
                item.Id,
                Describe(item),
                oldNumber,
                newNumber
            );
            return Outcome.DryRun;
        }

        var written = await persistence.CorrectPayloadFieldAsync(
            item.Id,
            ReAccreditationAccreditationNumber.PayloadKey,
            oldNumber!,
            newNumber!,
            BuildAuditEntry(oldNumber!, newNumber!, ticket!, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken
        );
        if (!written)
        {
            // Filtered on the old number, so this only happens if something
            // changed the number between planning and now. Nothing was written;
            // the next run plans from fresh data.
            logger.LogWarning(
                "{LogPrefix} {Ticket}: work item {WorkItemId} no longer holds {OldNumber}; nothing "
                    + "written. Re-run the dry run to see its current state.",
                LogPrefix,
                ticket,
                item.Id,
                oldNumber
            );
            return Outcome.LostTheRace;
        }

        logger.LogInformation(
            "{LogPrefix} {Ticket} APPLIED: work item {WorkItemId} ({Organisation}): {OldNumber} -> "
                + "{NewNumber}. Spot check confirmed by {ConfirmedBy}",
            LogPrefix,
            ticket,
            item.Id,
            Describe(item),
            oldNumber,
            newNumber,
            confirmedBy
        );
        return Outcome.Corrected;
    }

    /// <summary>Why the settings can't be used, or null when they can.</summary>
    internal static string? Validate(string? ticket, string? oldNumber, string? newNumber)
    {
        if (string.IsNullOrEmpty(ticket) || !s_ticket.IsMatch(ticket))
        {
            return $"Ticket '{ticket}' is not a Jira key such as RA-785";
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

        if (oldNumber![..YearLength] != newNumber![..YearLength])
        {
            return $"OldNumber {oldNumber} and NewNumber {newNumber} are for different years";
        }

        if (oldNumber[^MaterialLength..] != newNumber[^MaterialLength..])
        {
            return $"OldNumber {oldNumber} and NewNumber {newNumber} are for different materials";
        }

        return null;
    }

    private static string Ids(IReadOnlyList<WorkItem> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.Select(i => i.Id));

    // The organisation number and name, so the reviewer can check the dry run
    // against the ticket. Neither is personal data.
    private static string Describe(WorkItem item) =>
        $"org {Read(item.Payload, ReAccreditationOrganisationNameCorrectionMigration.OperatorOrgNumberField) ?? "unknown"} "
        + $"{Read(item.Payload, ReAccreditationOrganisationNameCorrectionMigration.OrganisationNameField) ?? "unknown"}, "
        + $"application {Read(item.Payload, "applicationReference") ?? "unknown"}";

    private static string? Read(BsonDocument? payload, string field) =>
        payload is not null
        && payload.TryGetValue(field, out var value)
        && !value.IsBsonNull
            ? value.ToString()
            : null;
}
