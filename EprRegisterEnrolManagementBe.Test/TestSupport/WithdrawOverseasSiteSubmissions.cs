using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-813: a <c>POST /work-items</c> body for an ORS withdrawal submission, in the
/// shape the operator backend sends (<c>HttpCaseWorkingApiAdapter</c>): each site
/// is the ORS as it stands, with its interim sites and <c>selected: true</c>, and
/// nothing else: no <c>previous</c>, <c>proposed</c> or interim site changes.
/// There is no charge, so no <c>paymentReference</c> unless one is given.
/// </summary>
internal static class WithdrawOverseasSiteSubmissions
{
    public static JsonObject Body(
        string operatorRequestId,
        int siteCount = 2,
        int accreditationYear = 2026,
        string? paymentReference = null
    )
    {
        var payload = new JsonObject
        {
            ["operatorRequestId"] = operatorRequestId,
            ["changeType"] = WithdrawOverseasSiteType.Id,
            ["operatorOrganisationId"] = "org-1",
            ["organisationName"] = "Acme Recycling Ltd",
            ["operatorOrgNumber"] = 500500,
            ["material"] = "Plastic",
            ["accreditationYear"] = accreditationYear,
            ["chargePence"] = 0,
            ["sites"] = new JsonArray(
                Enumerable
                    .Range(1, siteCount)
                    .Select(n =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["siteId"] = 902500 + n,
                                ["orsId"] = $"ORS-{n:D3}",
                                ["siteName"] = $"Overseas site {n}",
                                ["country"] = "France",
                                ["chargePence"] = 0,
                                ["typeId"] = WithdrawOverseasSiteType.Id,
                                ["selected"] = true,
                                ["interimSites"] = new JsonArray(
                                    new JsonObject
                                    {
                                        ["siteId"] = 902510 + n,
                                        ["siteName"] = $"Interim site {n}",
                                    }
                                ),
                            }
                    )
                    .ToArray()
            ),
        };
        if (paymentReference is not null)
        {
            payload["paymentReference"] = paymentReference;
        }

        return new JsonObject
        {
            ["typeId"] = WithdrawOverseasSiteType.Id,
            ["source"] = "operator-fe",
            ["payload"] = payload,
        };
    }
}
