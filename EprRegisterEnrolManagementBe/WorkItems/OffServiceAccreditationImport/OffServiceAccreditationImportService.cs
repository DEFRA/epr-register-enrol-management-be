using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;

/// <summary>The import's work item, or why it could not be written.</summary>
public sealed record OffServiceAccreditationImportResult(
    OffServiceAccreditationImportResponse? Response,
    string? FailureDetail = null
);

public interface IOffServiceAccreditationImportService
{
    /// <summary>
    /// Records a validated request (<see cref="OffServiceAccreditationImportValidator"/>) as an approved
    /// re-accreditation work item, or hands back the one already recorded for its <c>operatorApplicationId</c>.
    /// </summary>
    Task<OffServiceAccreditationImportResult> ImportAsync(
        OffServiceAccreditationImportRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// RA-930: records a 2027 accreditation approved off service as a re-accreditation work item already in
/// <see cref="ReAccreditationType.ApprovedStateId"/>, through <see cref="IWorkItemService.ImportAsync"/>, so no email,
/// status push or number minting happens. The payload is the operator backend's, stamped with the accreditation number,
/// start date and year it was approved with, the payment marker, and the nation by its canonical name. It is keyed on
/// <c>operatorApplicationId</c>, so a resend (the backend migration re-running) hands back the first work item.
/// </summary>
internal sealed class OffServiceAccreditationImportService(
    IWorkItemRegistry registry,
    IWorkItemService engine,
    ILogger<OffServiceAccreditationImportService> logger
) : IOffServiceAccreditationImportService
{
    public const string AuditAction = "imported-off-service";
    public const string AuditDisplayName = "Imported: approved off service";

    /// <summary>The <c>source</c> recorded on the birth audit entry and mirrored into the payload.</summary>
    public const string SubmissionSource = "off-service-import";

    /// <summary>No fee was taken through the service, so the payment reference says so rather than inventing one.</summary>
    public const string PaymentReferenceMarker = "OFF-SERVICE-IMPORT";

    private const string AccreditationStartDateField = "accreditationStartDate";
    private const string NationField = "nation";

    public async Task<OffServiceAccreditationImportResult> ImportAsync(
        OffServiceAccreditationImportRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        var type =
            registry.Find(ReAccreditationType.Id)
            ?? throw new InvalidOperationException($"Work item type '{ReAccreditationType.Id}' is not registered.");
        OffServiceAccreditationImportValidator.TryParseStartDate(request.AccreditationStartDate, out var startDate);
        var accreditationNumber = request.AccreditationNumber!.Trim();

        var payload = WorkItemPayloadConverter.ToBson(request.Payload);
        payload[ReAccreditationAccreditationNumber.PayloadKey] = accreditationNumber;
        payload[AccreditationStartDateField] = request.AccreditationStartDate;
        payload[AccreditationYear.Field] = startDate.Year;
        payload[SubmissionPayload.PaymentReferenceField] = PaymentReferenceMarker;
        payload[NationField] = Enum.Parse<Nation>(payload[NationField].AsString, ignoreCase: true).ToString();

        var submission = new WorkItemSubmissionRequest(
            type,
            payload,
            user.FindFirstValue("client_id") ?? user.FindFirstValue(ClaimTypes.NameIdentifier),
            user,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["source"] = SubmissionSource }
        );
        var import = new WorkItemImport(
            ReAccreditationType.ApprovedStateId,
            AuditAction,
            AuditDisplayName,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["reason"] = request.Reason,
                ["source"] = request.Source,
                [ReAccreditationAccreditationNumber.PayloadKey] = accreditationNumber,
                [AccreditationStartDateField] = request.AccreditationStartDate,
                [AccreditationYear.Field] = startDate.Year.ToString(CultureInfo.InvariantCulture),
            }
        );

        var result = await engine.ImportAsync(submission, import, cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogError(
                "RA-930: accreditation {AccreditationNumber} could not be imported ({FailureCode}): {Message}",
                accreditationNumber,
                result.FailureCode,
                result.Message
            );
            return new OffServiceAccreditationImportResult(null, result.Message);
        }

        var workItem = result.WorkItem!;
        var outcome = result.IsIdempotentReplay
            ? OffServiceAccreditationImportOutcomes.AlreadyImported
            : OffServiceAccreditationImportOutcomes.Created;
        logger.LogInformation(
            "RA-930: accreditation {AccreditationNumber} is work item {WorkItemId} ({Outcome}).",
            accreditationNumber,
            workItem.Id,
            outcome
        );
        return new OffServiceAccreditationImportResult(
            new OffServiceAccreditationImportResponse(
                workItem.Id,
                workItem.Payload.TryGetValue("applicationReference", out var reference) && reference.IsString
                    ? reference.AsString
                    : string.Empty,
                outcome
            )
        );
    }
}
