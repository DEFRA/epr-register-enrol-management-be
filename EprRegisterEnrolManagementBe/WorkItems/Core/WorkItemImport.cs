namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// RA-930: how <see cref="IWorkItemService.ImportAsync"/> creates a work item for a case decided outside this service.
/// </summary>
/// <param name="StateId">The state the work item is created in. Must be one of its type's states.</param>
/// <param name="AuditAction">The action of the audit entry recording the import, written after the birth entry.</param>
/// <param name="AuditDisplayName">That entry's display name, shown in the Application history.</param>
/// <param name="AuditDetails">That entry's details.</param>
public sealed record WorkItemImport(
    string StateId,
    string AuditAction,
    string AuditDisplayName,
    IReadOnlyDictionary<string, string?> AuditDetails
);
