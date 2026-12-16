using System.Security.Claims;
using EprRegisterEnrolManagementBe.Config;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658: the Notify template keys of the in-year change emails. Each is the
/// key of a template in <c>Notify:Templates</c> (and of its switch in
/// <c>Notify:TriggersEnabled</c>). They share names with some re-accreditation
/// templates in the Notify portal but are different templates with different
/// ids, so a re-accreditation key must never be used for an in-year email.
/// </summary>
internal static class InYearNotificationTemplates
{
    // To the operator.
    internal const string Submitted = "InYearSubmitted";
    internal const string Queried = "InYearQueried";
    internal const string DulyMade = "InYearDulyMade";
    internal const string SlaExtended = "InYearSlaExtended";
    internal const string Approved = "InYearApproved";
    internal const string Refused = "InYearRefused";
    internal const string Withdrawn = "InYearWithdrawn";

    // To the regulator's regional shared mailbox.
    internal const string RegulatorSubmission = "InYearRegulatorSubmission";
    internal const string QueryResponse = "InYearQueryResponse";
    internal const string OfficerAssignment = "InYearOfficerAssignment";

    internal static readonly IReadOnlyList<string> All =
    [
        Submitted,
        Queried,
        DulyMade,
        SlaExtended,
        Approved,
        Refused,
        Withdrawn,
        RegulatorSubmission,
        QueryResponse,
        OfficerAssignment,
    ];
}

/// <summary>
/// RA-658: sends the GOV.UK Notify emails of an in-year ORS change's lifecycle
/// (add, new, update and withdraw ORS) and records each as a
/// <c>notification-sent</c>, <c>-skipped</c> or <c>-failed</c> audit entry,
/// through the <see cref="WorkItemNotificationSender"/> the re-accreditation
/// hook also uses. It never throws, so a Notify outage cannot unwind the
/// change that triggered the email.
///
/// To the operator (the person who submitted the change): submitted, queried,
/// duly made, SLA extended, and the decision. The decision is
/// <c>InYearApproved</c>, or <c>InYearWithdrawn</c> when the approved change
/// withdraws an ORS, or <c>InYearRefused</c> for a refusal of any type. The
/// decision email goes with the "Contact applicant" step
/// (<c>confirm-contact-*</c>), never the determination before it. To the
/// regulator's shared mailbox: submitted, the operator's response to a query,
/// and an officer being assigned or unassigned.
///
/// A submission with several sites creates one work item per site. Its two
/// submission emails are sent once, for the first item by application
/// reference, list every site, and are recorded on every item in it. Every
/// other event is per work item.
///
/// It acts only on the four ORS change types. The tonnage band upgrade is also
/// an in-year change but has no site and no emails yet.
/// </summary>
// The strategies are looked up when a decision email is built, not injected: the
// strategies take services that take every post-action hook, this one included,
// so injecting them would make a cycle.
internal sealed class InYearChangeNotificationHook(
    INotifyClient notifyClient,
    IWorkItemAuditAppender auditAppender,
    IRegulatorMailboxResolver regulatorMailboxResolver,
    IWorkItemPersistence persistence,
    IWorkItemRegistry registry,
    IServiceProvider services,
    ILogger<InYearChangeNotificationHook> logger,
    IOptions<NotifyConfig> notifyOptions,
    IOptions<CaseManagementConfig>? caseManagementOptions = null,
    IOptions<OperatorServiceConfig>? operatorServiceOptions = null,
    TimeProvider? timeProvider = null
) : IWorkItemPostActionHook
{
    private static readonly HashSet<string> s_orsChangeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        AddOverseasSiteType.Id,
        AddNewOverseasSiteType.Id,
        UpdateOverseasSiteType.Id,
        WithdrawOverseasSiteType.Id,
    };

    private const string QueryActionPrefix = "query-during-";
    private const string ResumeActionPrefix = "resume-during-";
    private const string SubmittedEvent = "submitted";

    private readonly NotifyConfig _notifyConfig = notifyOptions.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly WorkItemNotificationSender _sender = new(
        notifyClient,
        auditAppender,
        notifyOptions.Value,
        logger
    );

    private readonly string _caseManagementBaseUrl =
        caseManagementOptions?.Value.BaseUrl?.Trim().TrimEnd('/') ?? string.Empty;

    public async Task OnSubmittedAsync(WorkItem workItem, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!IsOrsChange(workItem))
        {
            return;
        }

        var items = await ReadSubmissionAsync(workItem, cancellationToken);
        // The submission's emails are sent once, for its first item. The
        // transaction that created the items committed before any hook ran, so
        // the others already exist to be recorded on.
        if (items[0].Id != workItem.Id)
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);
        var alsoRecordOn = items.Where(item => item.Id != workItem.Id).Select(item => item.Id).ToList();
        var reference = payload.SubmissionReference.Length > 0 ? payload.SubmissionReference : payload.ApplicationReference;

        await _sender.SendAsync(
            Notification(
                workItem,
                payload,
                InYearNotificationTemplates.Submitted,
                "Operator submission confirmation",
                SubmittedEvent,
                NotificationRecipientRoles.Operator,
                reference,
                alsoRecordOn,
                () => OperatorSubmission(payload, reference, items)
            ),
            user,
            cancellationToken
        );
        await _sender.SendAsync(
            Notification(
                workItem,
                payload,
                InYearNotificationTemplates.RegulatorSubmission,
                "Regulator submission",
                SubmittedEvent,
                NotificationRecipientRoles.Regulator,
                reference,
                alsoRecordOn,
                () => RegulatorSubmission(workItem, payload, reference, items)
            ),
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
        if (!IsOrsChange(workItem))
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);

        if (actionId.StartsWith(ResumeActionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // The operator's response to a query: regulator only, there is no
            // operator email for it.
            await SendPerItemAsync(
                workItem,
                payload,
                InYearNotificationTemplates.QueryResponse,
                "Query response",
                actionId,
                NotificationRecipientRoles.Regulator,
                reference => RegulatorBase(workItem, payload, reference),
                user,
                cancellationToken
            );
            return;
        }

        if (actionId.StartsWith(QueryActionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await SendPerItemAsync(
                workItem,
                payload,
                InYearNotificationTemplates.Queried,
                "Application queried",
                actionId,
                NotificationRecipientRoles.Operator,
                reference => Queried(workItem, payload, reference, actionId, fromStateId),
                user,
                cancellationToken
            );
            return;
        }

        switch (actionId)
        {
            case "duly-make":
                await SendPerItemAsync(
                    workItem,
                    payload,
                    InYearNotificationTemplates.DulyMade,
                    "Application marked duly made",
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => DulyMade(workItem, payload, reference),
                    user,
                    cancellationToken
                );
                break;
            case "sla-extend":
                await SendPerItemAsync(
                    workItem,
                    payload,
                    InYearNotificationTemplates.SlaExtended,
                    "Assessment period extended",
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => SlaExtended(workItem, payload, reference),
                    user,
                    cancellationToken
                );
                break;
            case StandardWorkflow.ConfirmContactApprovedActionId:
                var withdraws = string.Equals(
                    workItem.TypeId,
                    WithdrawOverseasSiteType.Id,
                    StringComparison.OrdinalIgnoreCase
                );
                await SendPerItemAsync(
                    workItem,
                    payload,
                    withdraws ? InYearNotificationTemplates.Withdrawn : InYearNotificationTemplates.Approved,
                    withdraws ? "Application withdrawn" : "Application approved",
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => Decision(workItem, payload, reference, withdraws),
                    user,
                    cancellationToken
                );
                break;
            case StandardWorkflow.ConfirmContactRejectedActionId:
                await SendPerItemAsync(
                    workItem,
                    payload,
                    InYearNotificationTemplates.Refused,
                    "Application refused",
                    actionId,
                    NotificationRecipientRoles.Operator,
                    reference => Refused(workItem, payload, reference),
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
        if (!IsOrsChange(workItem))
        {
            return;
        }

        var payload = new InYearNotificationPayload(workItem.Payload);
        // officer_name is the post-change assignee, blank on unassign. changed_by
        // is who made the change, from the acting principal: AssignedBy holds a
        // raw user id and is already cleared on an unassign.
        var assigned = workItem.AssignedToName ?? string.Empty;
        var assignmentEvent = change switch
        {
            WorkItemAssignmentChange.Assigned => $"has been assigned to {assigned}",
            WorkItemAssignmentChange.Reassigned => $"has been reassigned to {assigned}",
            WorkItemAssignmentChange.Unassigned => "has been unassigned",
            _ => string.Empty,
        };
        var changedBy = user.FindFirstValue("user:name") ?? user.FindFirstValue("user:id") ?? string.Empty;

        await SendPerItemAsync(
            workItem,
            payload,
            InYearNotificationTemplates.OfficerAssignment,
            $"Officer assignment ({change.ToString().ToLowerInvariant()})",
            change.ToString().ToLowerInvariant(),
            NotificationRecipientRoles.Regulator,
            reference =>
            {
                var personalisation = RegulatorBase(workItem, payload, reference);
                personalisation["application_type"] = TypeName(workItem);
                personalisation["year"] = Year(payload);
                personalisation["assignment_event"] = assignmentEvent;
                personalisation["changed_by"] = changedBy;
                return personalisation;
            },
            user,
            cancellationToken
        );
    }

    private bool IsOrsChange(WorkItem workItem) => s_orsChangeTypes.Contains(workItem.TypeId);

    private string TypeName(WorkItem workItem) => registry.Find(workItem.TypeId)?.DisplayName ?? workItem.TypeId;

    private Task SendPerItemAsync(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string templateKey,
        string description,
        string lifecycleEvent,
        string recipientRole,
        Func<string, Dictionary<string, string>> personalise,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var reference = payload.ApplicationReference.Length > 0 ? payload.ApplicationReference : null;
        return _sender.SendAsync(
            Notification(
                workItem,
                payload,
                templateKey,
                description,
                lifecycleEvent,
                recipientRole,
                reference,
                alsoRecordOn: null,
                () => personalise(reference!)
            ),
            user,
            cancellationToken
        );
    }

    /// <summary>
    /// The email as the sender takes it. A blank <paramref name="reference"/>
    /// is a data defect: sending the internal id instead would show the reader
    /// something they cannot quote back to us, so the email is not sent.
    /// </summary>
    private WorkItemNotification Notification(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string templateKey,
        string description,
        string lifecycleEvent,
        string recipientRole,
        string? reference,
        IReadOnlyList<Guid>? alsoRecordOn,
        Func<Dictionary<string, string>> build
    )
    {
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
            ResolveRecipient: toOperator ? () => payload.SubmitterEmail : () => RegulatorMailbox(payload),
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

    private string? RegulatorMailbox(InYearNotificationPayload payload) =>
        regulatorMailboxResolver.Resolve(payload.Nation);

    /// <summary>
    /// Every work item of the submission, ordered by application reference, or
    /// just <paramref name="workItem"/> when it has no submission reference or
    /// the lookup does not find it.
    /// </summary>
    private async Task<IReadOnlyList<WorkItem>> ReadSubmissionAsync(
        WorkItem workItem,
        CancellationToken cancellationToken
    )
    {
        var reference = new InYearNotificationPayload(workItem.Payload).SubmissionReference;
        if (reference.Length == 0)
        {
            return [workItem];
        }

        try
        {
            var items = await persistence.FindBySubmissionReferenceAsync(reference, cancellationToken);
            return items.Any(item => item.Id == workItem.Id) ? items : [workItem];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Better each item sends its own submission email than none.
            logger.LogError(
                ex,
                "Could not read submission {SubmissionReference} to send its notifications once.",
                reference
            );
            return [workItem];
        }
    }

    // ---- Personalisation. One method per template, because Notify rejects a
    // ---- missing placeholder and a surplus one alike: each returns exactly
    // ---- the placeholders of its template (NotifyTemplateContract).

    private Dictionary<string, string> OperatorBase(InYearNotificationPayload payload, string reference) =>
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
            ["material"] = payload.Material,
            ["work_item_link"] = WorkItemLink(workItem.Id),
        };

    private static string Year(InYearNotificationPayload payload) =>
        payload.AccreditationYear?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private string Today() => InYearValidity.Format(UkCalendar.DateOf(_timeProvider.GetUtcNow().UtcDateTime));

    private string RegulatorName(InYearNotificationPayload payload) =>
        _notifyConfig.GetRegulatorName(payload.NationText) ?? string.Empty;

    private string RegulatorEmail(InYearNotificationPayload payload) => RegulatorMailbox(payload) ?? string.Empty;

    private string PortalLink() => operatorServiceOptions?.Value.BaseUrl?.Trim() ?? string.Empty;

    private string WorkItemLink(Guid workItemId) =>
        _caseManagementBaseUrl.Length == 0 ? string.Empty : $"{_caseManagementBaseUrl}/work-items/{workItemId}";

    private Dictionary<string, string> OperatorSubmission(
        InYearNotificationPayload payload,
        string reference,
        IReadOnlyList<WorkItem> items
    )
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation["application_type"] = ApplicationTypes(items);
        personalisation["year"] = Year(payload);
        personalisation["date"] = Today();
        personalisation["material"] = payload.Material;
        personalisation["regulator_name"] = RegulatorName(payload);
        personalisation["regulator_email"] = RegulatorEmail(payload);
        personalisation["site_details"] = SiteDetails(items);
        return personalisation;
    }

    private Dictionary<string, string> RegulatorSubmission(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference,
        IReadOnlyList<WorkItem> items
    )
    {
        var personalisation = RegulatorBase(workItem, payload, reference);
        personalisation["application_type"] = ApplicationTypes(items);
        personalisation["year"] = Year(payload);
        personalisation["date"] = Today();
        personalisation["site_details"] = SiteDetails(items);
        return personalisation;
    }

    private Dictionary<string, string> Queried(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference,
        string actionId,
        string fromStateId
    )
    {
        // The Queried email carries the date of THIS query. The same check the
        // push hook makes: without a currentQuery stamped inside this
        // transition's window the date would be blank or the previous query's,
        // so the email is not sent.
        if (!AddOverseasSiteQueryPushHook.TryVerify(workItem, actionId, fromStateId, out _, out var raisedAt, out var reason))
        {
            throw new NotificationNotSentException(reason);
        }

        var personalisation = OperatorBase(payload, reference);
        personalisation["application_type"] = TypeName(workItem);
        personalisation["year"] = Year(payload);
        personalisation["queried_date"] = InYearValidity.Format(UkCalendar.DateOf(raisedAt));
        personalisation["regulator_name"] = RegulatorName(payload);
        personalisation["portal_link"] = PortalLink();
        personalisation["regulator_email"] = RegulatorEmail(payload);
        return personalisation;
    }

    private Dictionary<string, string> DulyMade(WorkItem workItem, InYearNotificationPayload payload, string reference)
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation["application_type"] = TypeName(workItem);
        personalisation["year"] = Year(payload);
        personalisation["submission_date"] = InYearValidity.Format(UkCalendar.DateOf(workItem.SubmittedAt));
        personalisation["site_name"] = payload.SiteName;
        personalisation["site_address"] = payload.SiteAddress;
        personalisation["material"] = payload.Material;
        personalisation["regulator_name"] = RegulatorName(payload);
        personalisation["regulator_email"] = RegulatorEmail(payload);
        return personalisation;
    }

    private Dictionary<string, string> SlaExtended(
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

    private Dictionary<string, string> Decision(
        WorkItem workItem,
        InYearNotificationPayload payload,
        string reference,
        bool withdraws
    )
    {
        var now = _timeProvider.GetUtcNow();
        var (validFrom, validTo) = InYearValidity.Of(workItem, payload, services.GetRequiredService<StandardLifecycleStrategies>().Find(workItem.TypeId), now);
        var personalisation = OperatorBase(payload, reference);
        personalisation["application_type"] = TypeName(workItem);
        personalisation["year"] = Year(payload);
        personalisation["site_name"] = payload.SiteName;
        personalisation["site_address"] = payload.SiteAddress;
        personalisation["material"] = payload.Material;
        personalisation["valid_to"] = validTo;
        if (withdraws)
        {
            return personalisation;
        }

        personalisation["decision_date"] = InYearValidity.Format(UkCalendar.DateOf(now.UtcDateTime));
        personalisation["portal_link"] = PortalLink();
        personalisation["site_id"] = payload.SiteId;
        personalisation["country"] = payload.Country;
        personalisation["valid_from"] = validFrom;
        personalisation["regulator_email"] = RegulatorEmail(payload);
        return personalisation;
    }

    private Dictionary<string, string> Refused(WorkItem workItem, InYearNotificationPayload payload, string reference)
    {
        var personalisation = OperatorBase(payload, reference);
        personalisation["application_type"] = TypeName(workItem);
        personalisation["year"] = Year(payload);
        personalisation["site_name"] = payload.SiteName;
        personalisation["site_address"] = payload.SiteAddress;
        personalisation["material"] = payload.Material;
        personalisation["portal_link"] = PortalLink();
        personalisation["regulator_name"] = RegulatorName(payload);
        personalisation["regulator_email"] = RegulatorEmail(payload);
        return personalisation;
    }

    /// <summary>The distinct change types of the submission, in order, joined with ", ".</summary>
    private string ApplicationTypes(IReadOnlyList<WorkItem> items) =>
        string.Join(", ", items.Select(TypeName).Distinct(StringComparer.Ordinal));

    /// <summary>
    /// One Notify bullet per site: its own application reference and change
    /// type, then whatever of its ORS id, name, address and country is held.
    /// Gov.uk Notify has no table, so a bullet list is how several sites are shown.
    /// </summary>
    private string SiteDetails(IReadOnlyList<WorkItem> items) =>
        string.Join("\n", items.Select(SiteLine));

    private string SiteLine(WorkItem item)
    {
        var payload = new InYearNotificationPayload(item.Payload);
        var site = new[]
        {
            payload.SiteId.Length > 0 ? $"ORS {payload.SiteId}" : string.Empty,
            payload.SiteName,
            payload.SiteAddress,
            payload.Country,
        }.Where(part => part.Length > 0);
        var heading = $"* {payload.ApplicationReference} ({TypeName(item)})".Replace("*  (", "* (", StringComparison.Ordinal);
        var details = string.Join(", ", site);
        return details.Length == 0 ? heading : $"{heading}: {details}";
    }
}
