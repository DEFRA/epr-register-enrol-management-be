using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658/RA-840: what the in-year change email hooks (the ORS changes and the
/// tonnage band upgrade) build the same way, so the two cannot drift apart.
/// </summary>
internal static class InYearWorkItemNotifications
{
    /// <summary>
    /// The email as <see cref="WorkItemNotificationSender"/> takes it. A blank
    /// <paramref name="reference"/> is a data defect: sending the internal id
    /// instead would show the reader something they cannot quote back to us,
    /// so the email is not sent.
    /// </summary>
    /// <param name="regulatorMailbox">The regulator's shared mailbox for the item's nation, or null when none is set.</param>
    internal static WorkItemNotification Build(
        WorkItem workItem,
        string templateKey,
        string description,
        string lifecycleEvent,
        string recipientRole,
        string? reference,
        IReadOnlyList<Guid>? alsoRecordOn,
        Func<Dictionary<string, string>> build,
        Func<InYearNotificationPayload, string?> regulatorMailbox
    )
    {
        var payload = new InYearNotificationPayload(workItem.Payload);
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
