using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658/RA-840: what the in-year change email hooks (the ORS changes and the
/// tonnage band upgrade) build the same way, so the two cannot drift apart.
/// </summary>
internal static class InYearWorkItemNotifications
{
    /// <summary>Which email goes to whom: its template key, audit description and recipient role.</summary>
    internal readonly record struct InYearEmail(string TemplateKey, string Description, string RecipientRole);

    internal static Dictionary<string, string> OperatorBase(InYearNotificationPayload payload, string reference) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["organisation_name"] = payload.OrganisationName,
            ["contactName"] = payload.ContactName,
            ["reference"] = reference,
            ["registration_number"] = payload.RegistrationNumber,
            ["accreditation_number"] = payload.AccreditationNumber,
        };

    internal static Dictionary<string, string> RegulatorBase(
        InYearNotificationPayload payload,
        string reference,
        string workItemLink
    ) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["organisation_name"] = payload.OrganisationName,
            ["reference"] = reference,
            ["registration_number"] = payload.RegistrationNumber,
            ["accreditation_number"] = payload.AccreditationNumber,
            ["material"] = payload.Material,
            ["work_item_link"] = workItemLink,
        };

    internal static Dictionary<string, string> SlaExtended(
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

    /// <summary>
    /// The email as <see cref="WorkItemNotificationSender"/> takes it. A blank
    /// <paramref name="reference"/> is a data defect: sending the internal id
    /// instead would show the reader something they cannot quote back to us,
    /// so the email is not sent.
    /// </summary>
    /// <param name="regulatorMailbox">The regulator's shared mailbox for the item's nation, or null when none is set.</param>
    internal static WorkItemNotification Build(
        WorkItem workItem,
        InYearEmail email,
        string lifecycleEvent,
        string? reference,
        IReadOnlyList<Guid>? alsoRecordOn,
        Func<Dictionary<string, string>> build,
        Func<InYearNotificationPayload, string?> regulatorMailbox
    )
    {
        var payload = new InYearNotificationPayload(workItem.Payload);
        var (templateKey, description, recipientRole) = email;
        var toOperator = recipientRole == NotificationRecipientRoles.Operator;
        var nation = payload.NationText.Length > 0 ? payload.NationText : null;
        return new WorkItemNotification(
            workItem.Id,
            templateKey,
            description,
            lifecycleEvent,
            recipientRole,
            string.IsNullOrWhiteSpace(reference) ? null : reference,
            Region: nation,
            MissingRecipientReason: toOperator ? "missing-operator-email" : "missing-regulator-mailbox",
            ResolveRecipient: toOperator ? () => payload.SubmitterEmail : () => regulatorMailbox(payload),
            BuildPersonalisation: () =>
            {
                if (string.IsNullOrWhiteSpace(reference))
                {
                    throw new NotificationNotSentException("payload has no applicationReference");
                }

                return build();
            },
            ExtraDetails: new Dictionary<string, string?> { ["nation"] = nation },
            AlsoRecordOn: alsoRecordOn
        );
    }
}
