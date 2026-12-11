namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// RA-863: the body of <c>GET /work-items/submission-references</c>, every
/// submission reference newest first (see <see cref="SubmissionReferenceFormat.NewestFirst"/>).
/// </summary>
public sealed record SubmissionReferencesResponse(IReadOnlyList<string> SubmissionReferences);
