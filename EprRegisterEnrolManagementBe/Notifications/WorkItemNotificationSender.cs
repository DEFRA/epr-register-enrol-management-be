using System.Diagnostics;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolManagementBe.Notifications;

/// <summary>
/// RA-658: who an email goes to, recorded on every <c>notification-*</c> audit
/// entry as <c>recipientRole</c>.
/// </summary>
internal static class NotificationRecipientRoles
{
    internal const string Operator = "operator";
    internal const string Regulator = "regulator";
}

/// <summary>
/// RA-658: what happened to an email, recorded on every <c>notification-*</c>
/// audit entry as <c>status</c>. <see cref="Accepted"/> is Notify's answer at
/// send time, not delivery.
/// </summary>
internal static class NotificationStatuses
{
    internal const string Accepted = "accepted";
    internal const string Failed = "failed";
    internal const string Skipped = "skipped";
}

/// <summary>
/// Thrown by a <see cref="WorkItemNotification.BuildPersonalisation"/> delegate
/// when the email must not be sent because a value it needs is missing or
/// wrong. The message becomes the <c>reason</c> of a <c>notification-failed</c>
/// entry.
/// </summary>
public sealed class NotificationNotSentException(string reason) : Exception(reason);

/// <summary>
/// One email a work item's lifecycle asks for. <see cref="BuildPersonalisation"/>
/// and <see cref="ResolveRecipient"/> are delegates so the sender only runs them
/// once it knows the trigger is on.
/// </summary>
/// <param name="LifecycleEvent">
/// The event that caused the email: an action id, or <c>submitted</c>,
/// <c>assigned</c>, <c>reassigned</c> or <c>unassigned</c>.
/// </param>
/// <param name="Reference">
/// The reference passed to Notify. May be null only if
/// <paramref name="BuildPersonalisation"/> throws for it.
/// </param>
/// <param name="MissingRecipientReason">
/// The <c>reason</c> of the <c>notification-skipped</c> entry written when
/// <see cref="ResolveRecipient"/> returns nothing.
/// </param>
/// <param name="ExtraDetails">Further details copied onto every audit entry (the nation).</param>
/// <param name="AlsoRecordOn">
/// Other work items the same audit entry is appended to. A submission email is
/// sent once for the whole submission and recorded on every work item in it.
/// </param>
internal sealed record WorkItemNotification(
    Guid WorkItemId,
    string TemplateKey,
    string Description,
    string LifecycleEvent,
    string RecipientRole,
    string? Reference,
    string? Region,
    string MissingRecipientReason,
    Func<string?> ResolveRecipient,
    Func<Dictionary<string, string>> BuildPersonalisation,
    IReadOnlyDictionary<string, string?>? ExtraDetails = null,
    IReadOnlyList<Guid>? AlsoRecordOn = null
);

/// <summary>
/// RA-658: the send-and-record half of a work item notification hook, shared by
/// <c>ReAccreditationNotificationHook</c> and <c>InYearChangeNotificationHook</c>.
/// It checks the template's trigger, builds the personalisation, resolves the
/// recipient, sends through <see cref="INotifyClient"/> and appends a
/// <c>notification-sent</c>, <c>-skipped</c> or <c>-failed</c> audit entry. It
/// never throws for a Notify or audit problem, so a Notify outage cannot unwind
/// the mutation that triggered the email.
///
/// Every audit entry carries <c>templateKey</c>, <c>templateId</c>,
/// <c>reference</c>, <c>recipientRole</c>, <c>lifecycleEvent</c> and
/// <c>status</c>. A sent entry adds <c>recipient</c>, <c>providerMessageId</c>,
/// <c>emailSubject</c> and <c>emailBody</c> (the latter two only where Notify
/// returned them); a failed one adds <c>reason</c> or <c>errorMessage</c>.
/// </summary>
internal sealed class WorkItemNotificationSender(
    INotifyClient notifyClient,
    IWorkItemAuditAppender auditAppender,
    NotifyConfig notifyConfig,
    ILogger logger
)
{
    internal const string PersonalisationFailedReason = "personalisation-failed";

    public async Task SendAsync(
        WorkItemNotification notification,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var (workItemId, templateKey, description) = (
            notification.WorkItemId,
            notification.TemplateKey,
            notification.Description
        );

        if (!notifyConfig.IsTriggerEnabled(templateKey))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Skipping {Description} notification for work item {WorkItemId} ({TemplateKey}): "
                        + "trigger disabled via Notify:TriggersEnabled configuration.",
                    description,
                    workItemId,
                    templateKey
                );
            }
            await AppendSkippedAsync(notification, "trigger-disabled", user, cancellationToken);
            return;
        }

        Dictionary<string, string> personalisation;
        try
        {
            personalisation = notification.BuildPersonalisation();
        }
        catch (NotificationNotSentException ex)
        {
            logger.LogError(
                ex,
                "{TemplateKey} notification for work item {WorkItemId} not sent: {Reason}.",
                templateKey,
                workItemId,
                ex.Message
            );
            await AppendNotSentAsync(notification, ex.Message, errorMessage: null, user, cancellationToken);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "Could not build the {TemplateKey} personalisation for work item {WorkItemId}.",
                templateKey,
                workItemId
            );
            await AppendNotSentAsync(notification, PersonalisationFailedReason, ex.Message, user, cancellationToken);
            return;
        }

        var recipient = notification.ResolveRecipient();
        if (string.IsNullOrWhiteSpace(recipient))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Skipping {Description} notification for work item {WorkItemId} ({TemplateKey}): {Reason}.",
                    description,
                    workItemId,
                    templateKey,
                    notification.MissingRecipientReason
                );
            }
            await AppendSkippedAsync(notification, notification.MissingRecipientReason, user, cancellationToken);
            return;
        }

        var reference = notification.Reference ?? string.Empty;

        // Entry log: surfaces in docker / CDP logs the moment the hook hands
        // off to the Notify client. Combined with the "Notify send starting"
        // entry log in GovukNotifyClient this makes a hanging Notify endpoint
        // diagnosable from logs alone.
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Sending {Description} notification for work item {WorkItemId} "
                    + "(template={TemplateKey}, reference={Reference})",
                description,
                workItemId,
                templateKey,
                reference
            );
        }

        var stopwatch = Stopwatch.StartNew();
        // RA-211: region drives the reply-to mailbox (NotifyConfig.GetReplyToId);
        // null or unrecognised falls back to NotifyConfig.DefaultReplyToId.
        var result = await notifyClient.SendEmailAsync(
            templateKey,
            recipient,
            personalisation,
            reference,
            notification.Region,
            cancellationToken
        );
        stopwatch.Stop();

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Notification dispatch completed for work item {WorkItemId} "
                    + "(template={TemplateKey}, success={NotifySuccess}, durationMs={NotifyDurationMs})",
                workItemId,
                templateKey,
                result.IsSuccess,
                stopwatch.ElapsedMilliseconds
            );
        }

        var details = BaseDetails(
            notification,
            result.IsSuccess ? NotificationStatuses.Accepted : NotificationStatuses.Failed
        );
        details["recipient"] = recipient;
        details["providerMessageId"] = result.ProviderMessageId;
        details["emailSubject"] = result.Subject;
        details["emailBody"] = result.Body;

        if (result.IsSuccess)
        {
            await AppendEntryAsync(
                notification,
                "notification-sent",
                $"{description} email sent",
                details,
                user,
                cancellationToken
            );
            return;
        }

        details["errorMessage"] = result.ErrorMessage;
        logger.LogError(
            "{TemplateKey} notification for work item {WorkItemId} failed: {ErrorMessage}",
            templateKey,
            workItemId,
            result.ErrorMessage
        );
        await AppendFailedAsync(notification, details, user, cancellationToken);
    }

    /// <summary>
    /// Records <c>notification-failed</c> for an email that could not be
    /// attempted at all (for example an unreadable payload), before a
    /// <see cref="WorkItemNotification"/> could be built. The caller has
    /// already logged why, so this only writes the audit entry.
    /// </summary>
    public Task RecordNotSentAsync(
        WorkItemNotification notification,
        string reason,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    ) => AppendNotSentAsync(notification, reason, errorMessage: null, user, cancellationToken);

    private async Task AppendNotSentAsync(
        WorkItemNotification notification,
        string reason,
        string? errorMessage,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var details = BaseDetails(notification, NotificationStatuses.Failed);
        details["reason"] = reason;
        if (errorMessage is not null)
        {
            details["errorMessage"] = errorMessage;
        }

        await AppendFailedAsync(notification, details, user, cancellationToken);
    }

    private async Task AppendFailedAsync(
        WorkItemNotification notification,
        Dictionary<string, string?> details,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        await AppendEntryAsync(
            notification,
            "notification-failed",
            $"{notification.Description} email failed",
            details,
            user,
            cancellationToken
        );
    }

    private async Task AppendSkippedAsync(
        WorkItemNotification notification,
        string reason,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var details = BaseDetails(notification, NotificationStatuses.Skipped);
        details["reason"] = reason;
        await AppendEntryAsync(
            notification,
            "notification-skipped",
            $"{notification.Description} email skipped",
            details,
            user,
            cancellationToken
        );
    }

    /// <summary>
    /// Appends the entry to the notification's work item and to each of
    /// <see cref="WorkItemNotification.AlsoRecordOn"/>. An entry that cannot be
    /// persisted is logged: at Error for a failure, which would otherwise be
    /// lost, and at Warning for the rest.
    /// </summary>
    private async Task AppendEntryAsync(
        WorkItemNotification notification,
        string action,
        string actionDisplayName,
        Dictionary<string, string?> details,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        foreach (var workItemId in new[] { notification.WorkItemId }.Concat(notification.AlsoRecordOn ?? []))
        {
            var appended = await auditAppender.AppendAsync(
                workItemId,
                action,
                actionDisplayName,
                new Dictionary<string, string?>(details),
                user,
                cancellationToken
            );
            var level = action == "notification-failed" ? LogLevel.Error : LogLevel.Warning;
            if (!appended && logger.IsEnabled(level))
            {
                logger.Log(
                    level,
                    "{Action} audit entry could not be persisted for work item {WorkItemId} ({TemplateKey}).",
                    action,
                    workItemId,
                    notification.TemplateKey
                );
            }
        }
    }

    private Dictionary<string, string?> BaseDetails(WorkItemNotification notification, string status)
    {
        notifyConfig.Templates.TryGetValue(notification.TemplateKey, out var templateId);
        var details = new Dictionary<string, string?>
        {
            ["templateKey"] = notification.TemplateKey,
            ["templateId"] = templateId,
            ["reference"] = notification.Reference,
            ["recipientRole"] = notification.RecipientRole,
            ["lifecycleEvent"] = notification.LifecycleEvent,
            ["status"] = status,
        };
        if (notification.ExtraDetails is not null)
        {
            foreach (var (key, value) in notification.ExtraDetails)
            {
                details[key] = value;
            }
        }

        return details;
    }
}
