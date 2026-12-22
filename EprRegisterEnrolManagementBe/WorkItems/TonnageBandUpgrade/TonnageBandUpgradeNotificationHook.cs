using System.Security.Claims;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-840: the Notify template keys of the tonnage band upgrade emails. Each is
/// the key of a template in <c>Notify:Templates</c> (and of its switch in
/// <c>Notify:TriggersEnabled</c>). They are templates of their own, not the
/// <c>InYear*</c> ones: their wording and placeholders differ (no site).
/// </summary>
internal static class TonnageNotificationTemplates
{
    // To the operator.
    internal const string Submitted = "TonnageSubmitted";
    internal const string DulyMade = "TonnageDulyMade";
    internal const string SlaExtended = "TonnageSlaExtended";
    internal const string Approved = "TonnageApproved";
    internal const string Refused = "TonnageRefused";

    // To the regulator's regional shared mailbox.
    internal const string RegulatorSubmission = "TonnageRegulatorSubmission";
    internal const string OfficerAssignment = "TonnageOfficerAssignment";

    internal static readonly IReadOnlyList<string> All =
    [
        Submitted,
        DulyMade,
        SlaExtended,
        Approved,
        Refused,
        RegulatorSubmission,
        OfficerAssignment,
    ];
}

/// <summary>
/// RA-840: sends the GOV.UK Notify emails of a tonnage band upgrade's
/// lifecycle and records each as a <c>notification-sent</c>, <c>-skipped</c> or
/// <c>-failed</c> audit entry, through the <see cref="WorkItemNotificationSender"/>
/// the other notification hooks use. It never throws, so a Notify outage cannot
/// unwind the change that triggered the email.
///
/// To the operator (the person who submitted the request): submitted, duly
/// made, SLA extended, and the decision (approved or refused) with the "Contact
/// applicant" step (<c>confirm-contact-*</c>), never the determination before
/// it. To the regulator's shared mailbox: submitted, and an officer being
/// assigned, reassigned or unassigned. A tonnage upgrade cannot be queried, so
/// it has no query emails.
///
/// A request is one work item, so every event is per work item.
/// </summary>
internal sealed class TonnageBandUpgradeNotificationHook(
    WorkItemNotificationSender sender,
    InYearEmailSettings settings,
    TimeProvider? timeProvider = null
) : IWorkItemPostActionHook
{
    private const string SubmittedEvent = "submitted";

    // Placeholder names several templates share (NotifyTemplateContract).
    private const string ApplicationTypeKey = "application_type";
    private const string MaterialKey = "material";
    private const string RegulatorNameKey = "regulator_name";
    private const string RegulatorEmailKey = "regulator_email";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private static readonly Dictionary<string, string> s_descriptions = new()
    {
        [TonnageNotificationTemplates.Submitted] = "Operator submission confirmation",
        [TonnageNotificationTemplates.RegulatorSubmission] = "Regulator submission",
        [TonnageNotificationTemplates.DulyMade] = "Application marked duly made",
        [TonnageNotificationTemplates.SlaExtended] = "Assessment period extended",
        [TonnageNotificationTemplates.Approved] = "Application approved",
        [TonnageNotificationTemplates.Refused] = "Application refused",
        [TonnageNotificationTemplates.OfficerAssignment] = "Officer assignment",
    };

    public async Task OnSubmittedAsync(WorkItem workItem, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!IsTonnageUpgrade(workItem))
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);
        await SendAsync(
            workItem,
            TonnageNotificationTemplates.Submitted,
            SubmittedEvent,
            NotificationRecipientRoles.Operator,
            reference => OperatorSubmission(payload, reference),
            user,
            cancellationToken
        );
        await SendAsync(
            workItem,
            TonnageNotificationTemplates.RegulatorSubmission,
            SubmittedEvent,
            NotificationRecipientRoles.Regulator,
            reference => RegulatorSubmission(workItem, payload, reference),
            user,
            cancellationToken
        );
    }

    public async Task OnActionAppliedAsync(
        WorkItem workItem,
        string actionId,
        string fromStateId,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        if (!IsTonnageUpgrade(workItem))
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);
        switch (actionId)
        {
            case "duly-make":
            // RA-884: duly made whilst a query is open sends the same email.
            case StandardWorkflow.DulyMakeWhilstQueriedActionId:
                await SendAsync(
                    workItem,
                    TonnageNotificationTemplates.DulyMade,
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => DulyMade(workItem, payload, reference),
                    user,
                    cancellationToken
                );
                break;
            case "sla-extend":
                await SendAsync(
                    workItem,
                    TonnageNotificationTemplates.SlaExtended,
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => SlaExtended(workItem, payload, reference),
                    user,
                    cancellationToken
                );
                break;
            case StandardWorkflow.ConfirmContactApprovedActionId:
                await SendAsync(
                    workItem,
                    TonnageNotificationTemplates.Approved,
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => Decision(payload, reference),
                    user,
                    cancellationToken
                );
                break;
            case StandardWorkflow.ConfirmContactRejectedActionId:
                await SendAsync(
                    workItem,
                    TonnageNotificationTemplates.Refused,
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => Decision(payload, reference),
                    user,
                    cancellationToken
                );
                break;
        }
    }

    public async Task OnAssignmentChangedAsync(
        WorkItem workItem,
        WorkItemAssignmentChange change,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        if (!IsTonnageUpgrade(workItem))
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);
        // The template reads "has been ((assignment_event)) by ((changed_by))".
        // changed_by is who made the change, from the acting principal:
        // AssignedBy holds a raw user id and is already cleared on an unassign.
        var assigned = workItem.AssignedToName ?? string.Empty;
        var assignmentEvent = change switch
        {
            WorkItemAssignmentChange.Assigned => $"assigned to {assigned}",
            WorkItemAssignmentChange.Reassigned => $"reassigned to {assigned}",
            WorkItemAssignmentChange.Unassigned => "unassigned",
            _ => string.Empty,
        };
        var changedBy = user.FindFirstValue("user:name") ?? user.FindFirstValue("user:id") ?? string.Empty;

        await SendAsync(
            workItem,
            TonnageNotificationTemplates.OfficerAssignment,
            change.ToString().ToLowerInvariant(),
            NotificationRecipientRoles.Regulator,
            reference =>
            {
                var personalisation = RegulatorBase(workItem, payload, reference);
                personalisation[ApplicationTypeKey] = TypeName;
                personalisation["year"] = Year(payload);
                personalisation["assignment_event"] = assignmentEvent;
                personalisation["changed_by"] = changedBy;
                return personalisation;
            },
            user,
            cancellationToken
        );
    }

    private static bool IsTonnageUpgrade(WorkItem workItem) =>
        string.Equals(workItem.TypeId, TonnageBandUpgradeType.Id, StringComparison.OrdinalIgnoreCase);

    private static readonly string TypeName = new TonnageBandUpgradeType().DisplayName;

    private Task SendAsync(
        WorkItem workItem,
        string templateKey,
        string lifecycleEvent,
        string recipientRole,
        Func<string, Dictionary<string, string>> personalise,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var applicationReference = new InYearNotificationPayload(workItem.Payload).ApplicationReference;
        var reference = applicationReference.Length > 0 ? applicationReference : null;
        return sender.SendAsync(
            InYearWorkItemNotifications.Build(
                workItem,
                templateKey,
                s_descriptions[templateKey],
                lifecycleEvent,
                recipientRole,
                reference,
                alsoRecordOn: null,
                () => personalise(reference!),
                RegulatorMailbox
            ),
            user,
            cancellationToken
        );
    }

    private string? RegulatorMailbox(InYearNotificationPayload payload) =>
        settings.RegulatorMailbox(payload.Nation);

    // ---- Personalisation. One method per template, because Notify rejects a
    // ---- missing placeholder and a surplus one alike: each returns exactly
    // ---- the placeholders of its template (NotifyTemplateContract).

    private static Dictionary<string, string> OperatorBase(InYearNotificationPayload payload, string reference) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["organisation_name"] = payload.OrganisationName,
            ["contactName"] = payload.ContactName,
            ["reference"] = reference,
            ["registration_number"] = payload.RegistrationNumber,
            ["accreditation_number"] = payload.AccreditationNumber,
        };

    private Dictionary<string, string> RegulatorBase(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference
    ) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["organisation_name"] = payload.OrganisationName,
            ["reference"] = reference,
            ["registration_number"] = payload.RegistrationNumber,
            ["accreditation_number"] = payload.AccreditationNumber,
            [MaterialKey] = payload.Material,
            ["work_item_link"] = settings.WorkItemLink(workItem.Id),
        };

    private static string Year(InYearNotificationPayload payload) =>
        payload.AccreditationYear?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private string Today() => InYearValidity.Format(UkCalendar.DateOf(_timeProvider.GetUtcNow().UtcDateTime));

    private string RegulatorName(InYearNotificationPayload payload) => settings.RegulatorName(payload.NationText);

    private string RegulatorEmail(InYearNotificationPayload payload) => RegulatorMailbox(payload) ?? string.Empty;

    private Dictionary<string, string> OperatorSubmission(InYearNotificationPayload payload, string reference)
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation[ApplicationTypeKey] = TypeName;
        personalisation["year"] = Year(payload);
        personalisation["date"] = Today();
        personalisation[MaterialKey] = payload.Material;
        // The template names the regulator twice, in two spellings; both carry
        // the same value until regulatorName is renamed in Notify.
        personalisation["regulatorName"] = RegulatorName(payload);
        personalisation[RegulatorNameKey] = RegulatorName(payload);
        personalisation[RegulatorEmailKey] = RegulatorEmail(payload);
        return personalisation;
    }

    private Dictionary<string, string> RegulatorSubmission(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference
    )
    {
        var personalisation = RegulatorBase(workItem, payload, reference);
        personalisation[ApplicationTypeKey] = TypeName;
        personalisation["year"] = Year(payload);
        personalisation["date"] = Today();
        return personalisation;
    }

    private Dictionary<string, string> DulyMade(WorkItem workItem, InYearNotificationPayload payload, string reference)
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation[ApplicationTypeKey] = TypeName;
        personalisation["year"] = Year(payload);
        personalisation["submission_date"] = InYearValidity.Format(UkCalendar.DateOf(workItem.SubmittedAt));
        personalisation[MaterialKey] = payload.Material;
        personalisation[RegulatorNameKey] = RegulatorName(payload);
        personalisation[RegulatorEmailKey] = RegulatorEmail(payload);
        return personalisation;
    }

    private static Dictionary<string, string> SlaExtended(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference
    )
    {
        // The new deadline is the point of the email: without one there is
        // nothing to tell the operator.
        if (WorkItemEndpoints.ComputeSlaDueDate(workItem.SlaClock) is not { } dueAt)
        {
            throw new NotificationNotSentException("the work item has no SLA deadline");
        }

        var personalisation = OperatorBase(payload, reference);
        personalisation["sla_deadline"] = InYearValidity.Format(UkCalendar.DateOf(dueAt));
        return personalisation;
    }

    /// <summary>The approval and the refusal email carry the same placeholders.</summary>
    private Dictionary<string, string> Decision(InYearNotificationPayload payload, string reference)
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation[ApplicationTypeKey] = TypeName;
        personalisation["year"] = Year(payload);
        personalisation[MaterialKey] = payload.Material;
        personalisation["portal_link"] = settings.PortalLink;
        personalisation[RegulatorNameKey] = RegulatorName(payload);
        personalisation[RegulatorEmailKey] = RegulatorEmail(payload);
        return personalisation;
    }
}
