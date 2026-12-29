using System.Globalization;
using System.Text.Json;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;

namespace EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;

/// <summary>
/// RA-930: shape validation of <see cref="OffServiceAccreditationImportRequest"/>, done before anything is read or
/// written so a 400 can carry an <c>errorCode</c> and <c>field</c>.
/// </summary>
internal static class OffServiceAccreditationImportValidator
{
    public const string StartDateFormat = "yyyy-MM-dd";
    public const int MaxAccreditationNumberLength = 50;

    /// <summary>The payload fields an imported work item must carry, each a non-blank string, with its error code.</summary>
    private static readonly (string Field, string ErrorCode)[] s_requiredPayloadFields =
    [
        ("operatorApplicationId", "operator-application-id-required"),
        (SubmissionPayload.OperatorOrganisationIdField, "operator-organisation-id-required"),
        ("organisationName", "organisation-name-required"),
        ("material", "material-required"),
    ];

    /// <summary>
    /// Whether <paramref name="request"/> is a complete import; when it is, <paramref name="valid"/> holds its parsed
    /// values, and otherwise null.
    /// </summary>
    public static WorkItemBatchValidation.Result Validate(
        OffServiceAccreditationImportRequest? request,
        out ValidOffServiceAccreditationImport? valid
    )
    {
        valid = null;
        var result = Check(request);
        if (result.IsValid)
        {
            var payload = request!.Payload!.Value;
            TryParseStartDate(request.AccreditationStartDate, out var startDate);
            valid = new ValidOffServiceAccreditationImport(
                request.AccreditationNumber!.Trim(),
                startDate,
                ParseNation(ReadString(payload, ReAccreditationNationRoutingHook.NationKey))!.Value,
                request.Reason!,
                request.Source!,
                payload
            );
        }
        return result;
    }

    private static WorkItemBatchValidation.Result Check(OffServiceAccreditationImportRequest? request)
    {
        if (request is null)
        {
            return WorkItemBatchValidation.Fail("body-required", null, "A request body is required.");
        }
        var reasonAndSource = WorkItemBatchValidation.ValidateReasonAndSource(request.Reason, request.Source);
        if (!reasonAndSource.IsValid)
        {
            return reasonAndSource;
        }
        if (
            string.IsNullOrWhiteSpace(request.AccreditationNumber)
            || request.AccreditationNumber.Length > MaxAccreditationNumberLength
        )
        {
            return WorkItemBatchValidation.Fail(
                "accreditation-number-required",
                "accreditationNumber",
                $"An accreditation number is required, in {MaxAccreditationNumberLength} characters or fewer."
            );
        }
        if (!TryParseStartDate(request.AccreditationStartDate, out _))
        {
            return WorkItemBatchValidation.Fail(
                "accreditation-start-date-invalid",
                "accreditationStartDate",
                $"The accreditation start date must be a real date written {StartDateFormat}."
            );
        }
        return ValidatePayload(request.Payload);
    }

    /// <summary>The start date when it is a real <see cref="StartDateFormat"/> date.</summary>
    private static bool TryParseStartDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, StartDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static WorkItemBatchValidation.Result ValidatePayload(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } body)
        {
            return WorkItemBatchValidation.Fail("payload-required", "payload", "The payload must be a JSON object.");
        }
        foreach (var (field, errorCode) in s_requiredPayloadFields)
        {
            if (string.IsNullOrWhiteSpace(ReadString(body, field)))
            {
                return WorkItemBatchValidation.Fail(errorCode, $"payload.{field}", $"The payload has no {field}.");
            }
        }
        if (ParseNation(ReadString(body, ReAccreditationNationRoutingHook.NationKey)) is null)
        {
            return WorkItemBatchValidation.Fail(
                "nation-invalid",
                "payload.nation",
                $"The payload's nation must be one of {string.Join(", ", Enum.GetNames<Nation>())}."
            );
        }
        return WorkItemBatchValidation.Result.Valid;
    }

    private static string? ReadString(JsonElement body, string field) =>
        body.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // By name only: Enum.TryParse would also take "2". The regulator's nation routes the case, so it is never
    // defaulted here (the submit path's routing hook defaults to England, and an import runs no hook).
    private static Nation? ParseNation(string? value) =>
        Enum.GetNames<Nation>().FirstOrDefault(name => name.Equals(value, StringComparison.OrdinalIgnoreCase)) is
        { } name
            ? Enum.Parse<Nation>(name)
            : null;
}
