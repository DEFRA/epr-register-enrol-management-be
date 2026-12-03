using System.Text.Json.Nodes;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-659: a <c>POST /work-items</c> body for a new-registered-ORS submission,
/// in the shape the operator backend sends for a registration-only operator:
/// the registration as the applicant (no accreditation reference), no charge
/// and no payment reference. Each site is a brand-new ORS with the ORS id the
/// operator backend gave it at submission, a draft-local (negative) site id,
/// <c>selected</c> false and an explicit null accreditation application id.
/// </summary>
internal static class AddNewOverseasSiteSubmissions
{
    public const string TypeId = "add-new-overseas-site";

    public static JsonObject Body(string operatorRequestId, int siteCount = 2, int accreditationYear = 2026) =>
        new()
        {
            ["typeId"] = TypeId,
            ["source"] = "operator-fe",
            ["payload"] = new JsonObject
            {
                ["operatorRequestId"] = operatorRequestId,
                ["operatorOrganisationId"] = "org-1",
                ["organisationName"] = "Acme Recycling Ltd",
                ["operatorOrgNumber"] = 500500,
                ["registrationId"] = "reg-1",
                ["registrationReference"] = "R26EX0500500001PL",
                ["material"] = "Plastic",
                ["accreditationYear"] = accreditationYear,
                ["wasteProcessingType"] = "exporter",
                ["chargePence"] = 0,
                ["sites"] = new JsonArray([.. Enumerable.Range(1, siteCount).Select(n => (JsonNode)Site(n))]),
            },
        };

    /// <summary>A new ORS as a site of a submission, naming its own type.</summary>
    public static JsonObject Site(int n) =>
        new()
        {
            ["typeId"] = TypeId,
            ["siteId"] = -n,
            ["orsId"] = $"{15 + n:D3}",
            ["selected"] = false,
            ["accreditationApplicationId"] = null,
            ["siteName"] = $"New site {n}",
            ["siteAddress"] = "1 Rua Nova, Lisbon, Portugal",
            ["addressLine1"] = "1 Rua Nova",
            ["townOrCity"] = "Lisbon",
            ["country"] = "Portugal",
            ["coordinates"] = "38.7223, -9.1393",
            ["contactName"] = "Ana Silva",
            ["contactEmail"] = "ana@example.com",
            ["operationCodes"] = new JsonArray("R3"),
            ["chargePence"] = 0,
            ["interimSites"] = new JsonArray(),
            ["besEvidence"] = new JsonObject(),
        };
}
