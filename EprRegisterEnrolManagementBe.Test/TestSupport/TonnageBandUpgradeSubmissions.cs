using System.Text.Json.Nodes;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-497: a <c>POST /work-items</c> body for a tonnage band upgrade, in the
/// shape the operator backend sends it: the in-year change request's own
/// fields, its charge at the top level (there are no sites) and the bands in
/// <c>tonnageBand</c>, as PlannedTonnageBand names.
/// </summary>
internal static class TonnageBandUpgradeSubmissions
{
    public const string TypeId = "upgrade-tonnage-band";

    /// <summary>The fee difference from UpTo500 (£546) to UpTo5000 (£2,184) plus the £100 admin fee.</summary>
    public const int ChargePence = 173_800;

    public const string PaymentReference = "PR/PK/REP/500500";

    public static JsonObject Body(
        string operatorRequestId,
        string fromBand = "UpTo500",
        string toBand = "UpTo5000",
        int chargePence = ChargePence,
        int accreditationYear = 2026,
        string nation = "England"
    ) =>
        new()
        {
            ["typeId"] = TypeId,
            ["source"] = "operator-fe",
            ["payload"] = new JsonObject
            {
                ["operatorRequestId"] = operatorRequestId,
                ["operatorOrganisationId"] = "org-1",
                ["accreditationApplicationId"] = "app-1",
                ["organisationName"] = "Acme Recycling Ltd",
                ["registrationId"] = "reg-1",
                ["registrationReference"] = "R26EX5005000001PL",
                ["accreditationReference"] = "A26EX5005000001PL",
                ["material"] = "Plastic",
                ["accreditationYear"] = accreditationYear,
                ["nation"] = nation,
                ["wasteProcessingType"] = "reprocessor",
                ["operatorOrgNumber"] = 500500,
                ["chargePence"] = chargePence,
                ["paymentReference"] = PaymentReference,
                ["submittedBy"] = new JsonObject
                {
                    ["fullName"] = "Hannah Lee",
                    ["jobTitle"] = "Compliance Manager",
                    ["email"] = "hannah.lee@example.com",
                },
                ["tonnageBand"] = new JsonObject { ["fromBand"] = fromBand, ["toBand"] = toBand },
            },
        };
}
