using System.Globalization;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-497: demo tonnage band upgrade work items for local manual testing, run
/// only in Development with <c>WorkItems:SeedOnStartup</c>. Each is a request
/// as the operator backend sends it and <c>WorkItemService.SubmitAsync</c>
/// stores it: one work item per request, with its own submission reference,
/// <c>submissionSize</c> 1, its <c>IYC-TON</c> reference and the operator's
/// payment reference. All are <c>submitted</c>.
/// <para>
/// References come from the reserved seed blocks: submission references from
/// <see cref="SubmissionOrdinalOffset"/> places into
/// <see cref="WorkItemSeed.SeededSubmissionSequenceFloor"/>'s block, past the
/// ORS seed's (<see cref="InYearChangeSeedData"/>), and <c>IYC-TON</c>
/// references from the start of
/// <see cref="WorkItemSeed.SeededInYearChangeSequenceFloor"/>'s (the TON
/// series is its own). Operator request ids start <c>seed-</c>.
/// </para>
/// </summary>
internal sealed class TonnageBandUpgradeSeeder : IWorkItemSeeder
{
    /// <summary>The first submission ordinal this seed uses (<c>SUB-{yyyy}-9101</c>), clear of the ORS seed's.</summary>
    public const int SubmissionOrdinalOffset = 100;

    private const int AccreditationYear = InYearChangeSeedData.AccreditationYear;
    private const int AdminFeePence = 10_000;

    // The operator backend's tonnage fees (AccreditationChargeCalculator), in pence, in the order of
    // TonnageBandUpgradeType.Bands (lowest first), so each fee is keyed by the type's own band name.
    private static readonly Dictionary<string, int> s_feePence = TonnageBandUpgradeType
        .Bands.Zip(new[] { 54_600, 218_400, 327_600, 396_500 })
        .ToDictionary(band => band.First, band => band.Second, StringComparer.Ordinal);

    private sealed record Request(
        string Name,
        string Nation,
        int OrgNumber,
        string Material,
        string MaterialCode,
        string WasteProcessingType,
        string FromBand,
        string ToBand,
        int SubmittedDaysAgo,
        string SubmitterName,
        string SubmitterEmail
    );

    // Oldest first, so the references rise with submission time as the generators' would.
    private static readonly Request[] s_requests =
    [
        new("Thames Plastic Reprocessing Ltd", "England", 500511, "Plastic", "PL", "reprocessor",
            "UpTo500", "UpTo5000", 6, "Oliver Grant", "oliver.grant@example.com"),
        new("Dee Aluminium Exports Ltd", "Wales", 500512, "Aluminium", "AL", "exporter",
            "UpTo5000", "Over10000", 3, "Megan Price", "megan.price@example.com"),
        new("Forth Paper Reprocessing Ltd", "Scotland", 500513, "Paper", "PA", "reprocessor",
            "UpTo10000", "Over10000", 1, "Callum Reid", "callum.reid@example.com"),
    ];

    public string TypeId => TonnageBandUpgradeType.Id;

    public IEnumerable<WorkItem> Build(IWorkItemType type, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(time);

        var now = time.GetUtcNow().UtcDateTime;
        return s_requests.Select((request, ordinal) => ToSeedItem(request, ordinal).ToWorkItem(type, now)).ToList();
    }

    private static InYearChangeSeedItem ToSeedItem(Request request, int ordinal)
    {
        var submissionReference = WorkItemSeed.SubmissionReference(AccreditationYear, SubmissionOrdinalOffset + ordinal);
        var agency = request.Nation switch
        {
            "Scotland" => "S",
            "Wales" => "W",
            "NorthernIreland" => "N",
            _ => "E",
        };
        var org = request.OrgNumber.ToString(CultureInfo.InvariantCulture);
        var paymentPrefix = request.WasteProcessingType == "exporter" ? "EXP" : "REP";
        var payload = new BsonDocument
        {
            ["operatorRequestId"] = $"seed-ton-request-{submissionReference}",
            ["operatorOrganisationId"] = org,
            ["accreditationApplicationId"] = $"app-ton-{org}-{AccreditationYear}",
            ["organisationName"] = request.Name,
            ["registrationId"] = $"reg-ton-{org}",
            ["registrationReference"] = $"R26{agency}X{request.OrgNumber:D6}0001{request.MaterialCode}",
            ["accreditationReference"] = $"A26{agency}X{request.OrgNumber:D6}0001{request.MaterialCode}",
            ["material"] = request.Material,
            ["accreditationYear"] = AccreditationYear,
            ["nation"] = request.Nation,
            ["wasteProcessingType"] = request.WasteProcessingType,
            ["operatorOrgNumber"] = request.OrgNumber,
            ["chargePence"] = s_feePence[request.ToBand] - s_feePence[request.FromBand] + AdminFeePence,
            ["paymentReference"] = $"PR/PK/{paymentPrefix}/{org}",
            ["submittedBy"] = new BsonDocument
            {
                ["fullName"] = request.SubmitterName,
                ["jobTitle"] = "Compliance Manager",
                ["email"] = request.SubmitterEmail,
            },
            [TonnageBandUpgradeType.TonnageBandField] = new BsonDocument
            {
                [TonnageBandUpgradeType.FromBandField] = request.FromBand,
                [TonnageBandUpgradeType.ToBandField] = request.ToBand,
            },
            ["source"] = "seeder",
            ["submissionReference"] = submissionReference,
            ["submissionSize"] = 1,
            ["applicationReference"] = WorkItemSeed.InYearChangeReference(
                TonnageBandUpgradeType.Code,
                AccreditationYear,
                ordinal
            ),
        };
        return new InYearChangeSeedItem(
            $"ton-{submissionReference}",
            TonnageBandUpgradeType.Id,
            request.SubmittedDaysAgo,
            request.SubmitterEmail,
            request.SubmitterName,
            payload
        );
    }
}
