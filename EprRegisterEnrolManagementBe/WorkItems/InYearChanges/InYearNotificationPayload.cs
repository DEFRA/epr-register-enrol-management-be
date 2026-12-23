using System.Globalization;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658: a read-only view of an in-year change work item's payload, as the
/// notification hook needs it. Every member reads the stored document and
/// returns an empty string (never null, never an exception) for a value that is
/// absent or the wrong shape: Notify accepts an empty value for a placeholder
/// but rejects a missing key.
///
/// It is deliberately not <c>ReAccreditationPayload</c>. The in-year payload is
/// a different shape (a single <c>site</c>, <c>submittedBy</c> in place of
/// <c>operatorEmail</c>) and is round-tripped as a raw document elsewhere.
/// </summary>
internal sealed class InYearNotificationPayload(BsonDocument payload)
{
    private const string SubmittedByField = "submittedBy";

    public string OrganisationName => Text(payload, "organisationName");

    /// <summary>The registration number shown as ((registration_number)).</summary>
    public string RegistrationNumber => Text(payload, "registrationReference");

    /// <summary>
    /// The accreditation number shown as ((accreditation_number)). Empty for a
    /// registration-only new ORS, which has no accreditation yet.
    /// </summary>
    public string AccreditationNumber => Text(payload, "accreditationReference");

    public string Material => Text(payload, "material");

    /// <summary>The human-facing <c>IYC-ORS-…</c> reference of this work item.</summary>
    public string ApplicationReference => Text(payload, "applicationReference");

    /// <summary>The reference shared by every work item of one submission.</summary>
    public string SubmissionReference => Text(payload, "submissionReference");

    public int? AccreditationYear =>
        payload.TryGetValue("accreditationYear", out var value) && TryWholeNumber(value, out var year) ? year : null;

    public string NationText => Text(payload, "nation");

    public Nation? Nation =>
        Enum.TryParse<Nation>(NationText, ignoreCase: true, out var nation) && Enum.IsDefined(nation)
            ? nation
            : null;

    public string SubmitterName => Text(SubmittedBy, "fullName");

    public string SubmitterEmail => Text(SubmittedBy, "email");

    /// <summary>
    /// AC03/AC04: the name of whoever submitted the change, falling back to the
    /// organisation name when none is held, so a salutation is never blank.
    /// </summary>
    public string ContactName => SubmitterName.Length > 0 ? SubmitterName : OrganisationName;

    private BsonDocument? Site => SubmissionPayload.ReadSite(payload);

    public string SiteName => Text(Site, "siteName");

    public string SiteAddress => SiteAddressFormatter.Format(Site) ?? string.Empty;

    /// <summary>The overseas site's own id, ((site_id)).</summary>
    public string SiteId => Text(Site, "orsId");

    public string Country => Text(Site, "country");

    /// <summary>
    /// RA-948: the site's <c>selected</c> flag (approved ORS when true,
    /// registered when false), or null when it is absent or not a boolean.
    /// </summary>
    public bool? SiteSelected =>
        Site is { } site && site.TryGetValue(SubmissionPayload.SiteSelectedField, out var value) && value.IsBoolean
            ? value.AsBoolean
            : null;

    private BsonDocument? SubmittedBy =>
        payload.TryGetValue(SubmittedByField, out var value) && value.IsBsonDocument ? value.AsBsonDocument : null;

    private static string Text(BsonDocument? document, string field)
    {
        if (document is null || !document.TryGetValue(field, out var value))
        {
            return string.Empty;
        }

        return value switch
        {
            { IsString: true } => value.AsString.Trim(),
            { IsInt32: true } or { IsInt64: true } => Convert.ToString(value.ToInt64(), CultureInfo.InvariantCulture)
                ?? string.Empty,
            _ => string.Empty,
        };
    }

    private static bool TryWholeNumber(BsonValue value, out int number)
    {
        switch (value)
        {
            case { IsInt32: true }:
                number = value.AsInt32;
                return true;
            case { IsInt64: true } when value.AsInt64 is >= int.MinValue and <= int.MaxValue:
                number = (int)value.AsInt64;
                return true;
            case { IsString: true }:
                return int.TryParse(value.AsString, NumberStyles.None, CultureInfo.InvariantCulture, out number);
            default:
                number = 0;
                return false;
        }
    }
}
