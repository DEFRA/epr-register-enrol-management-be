using System.Text.Json;

namespace EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;

/// <summary>
/// RA-930: the body of <c>POST /work-items/re-accreditation/off-service-imports</c>. A 2027 accreditation that was
/// reviewed and approved off service is imported into Reg-Accred by the operator backend from the data Re/Ex holds,
/// and Case Management records it as a re-accreditation that is already approved.
/// </summary>
/// <param name="AccreditationNumber">The accreditation number it was approved with, as Re/Ex holds it.</param>
/// <param name="AccreditationStartDate">The date it is valid from, <c>yyyy-MM-dd</c>. Its year is the accreditation year.</param>
/// <param name="Reason">Why it was imported, shown in the audit entry. At most 500 characters.</param>
/// <param name="Source">Where the import came from, shown in the audit entry (for example the migration's name).</param>
/// <param name="Payload">
/// The application as the operator backend submits any re-accreditation, so the work item reads like every other one.
/// It must carry <c>operatorApplicationId</c> (the replay key), <c>operatorOrganisationId</c>, <c>organisationName</c>,
/// <c>material</c> and <c>nation</c>.
/// </param>
public sealed record OffServiceAccreditationImportRequest(
    string? AccreditationNumber,
    string? AccreditationStartDate,
    string? Reason,
    string? Source,
    JsonElement? Payload
);

/// <summary>
/// A request <see cref="OffServiceAccreditationImportValidator"/> accepted, with its values parsed, so the service
/// never re-reads or re-parses the raw request.
/// </summary>
/// <param name="AccreditationNumber">The accreditation number, trimmed.</param>
/// <param name="AccreditationStartDate">The date it is valid from. Its year is the accreditation year.</param>
/// <param name="Nation">The regulator's nation from the payload.</param>
/// <param name="Reason">Why it was imported.</param>
/// <param name="Source">Where the import came from.</param>
/// <param name="Payload">The application payload, a JSON object carrying every required field.</param>
public sealed record ValidOffServiceAccreditationImport(
    string AccreditationNumber,
    DateOnly AccreditationStartDate,
    ReAccreditation.Models.Nation Nation,
    string Reason,
    string Source,
    JsonElement Payload
);

/// <param name="WorkItemId">The work item that records the accreditation.</param>
/// <param name="ApplicationReference">Its application reference.</param>
/// <param name="Outcome">One of the <see cref="OffServiceAccreditationImportOutcomes"/> values.</param>
public sealed record OffServiceAccreditationImportResponse(Guid WorkItemId, string ApplicationReference, string Outcome);

/// <summary>The values of <see cref="OffServiceAccreditationImportResponse.Outcome"/>.</summary>
public static class OffServiceAccreditationImportOutcomes
{
    /// <summary>A new approved work item was written.</summary>
    public const string Created = "created";

    /// <summary>The application had already been imported; its work item is handed back and nothing is written.</summary>
    public const string AlreadyImported = "already-imported";
}
