using EprRegisterEnrolManagementBe.Config;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658: the configured values an in-year change email shows: the regulator's
/// name and mailbox for a nation, the operator service link and the link to a
/// work item in Case Management. Each is empty (or null for the mailbox) when
/// unset, never an error: a configuration gap must not stop a change.
/// </summary>
internal sealed class InYearEmailSettings(
    IRegulatorMailboxResolver regulatorMailboxResolver,
    IOptions<NotifyConfig> notifyOptions,
    IOptions<CaseManagementConfig>? caseManagementOptions = null,
    IOptions<OperatorServiceConfig>? operatorServiceOptions = null
)
{
    private readonly string _caseManagementBaseUrl =
        caseManagementOptions?.Value.BaseUrl?.Trim().TrimEnd('/') ?? string.Empty;

    private readonly string _operatorServiceUrl = operatorServiceOptions?.Value.BaseUrl?.Trim() ?? string.Empty;

    /// <summary>The nation's regulator mailbox, or null when none is configured.</summary>
    public string? RegulatorMailbox(Nation? nation) => regulatorMailboxResolver.Resolve(nation);

    public string RegulatorName(string nation) => notifyOptions.Value.GetRegulatorName(nation) ?? string.Empty;

    public string PortalLink => _operatorServiceUrl;

    public string WorkItemLink(Guid workItemId) =>
        _caseManagementBaseUrl.Length == 0 ? string.Empty : $"{_caseManagementBaseUrl}/work-items/{workItemId}";
}
