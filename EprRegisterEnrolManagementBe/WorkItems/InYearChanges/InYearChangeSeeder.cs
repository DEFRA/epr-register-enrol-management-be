using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-863: the demo in-year change (ORS) work items of one type, for local
/// manual testing of the Application type and Application reference filters.
/// Every ORS module registers one with its own type id, and each yields its
/// share of <see cref="InYearChangeSeedData"/>, so the framework stamps every
/// item with its own type's template snapshot even when one submission mixes
/// types.
/// </summary>
internal sealed class InYearChangeSeeder(string typeId) : IWorkItemSeeder
{
    public string TypeId => typeId;

    public IEnumerable<WorkItem> Build(IWorkItemType type, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(time);

        var now = time.GetUtcNow().UtcDateTime;
        return InYearChangeSeedData
            .Items.Where(item => string.Equals(item.TypeId, TypeId, StringComparison.Ordinal))
            .Select(item => item.ToWorkItem(type, now))
            .ToList();
    }
}

/// <summary>
/// RA-863: in-year change submissions seeded for local dev, as the operator
/// backend's <c>HttpCaseWorkingApiAdapter.BuildChangeRequestPayload</c> sends
/// them and <c>WorkItemService.SubmitPerSiteAsync</c> splits them: one work
/// item per site, each holding the request's fields and its one
/// <c>site</c>, the shared <c>submissionReference</c>,
/// <c>submissionSize</c> (the request's site count) and its own
/// <c>applicationReference</c>. A charged site (an add, or a new approved ORS)
/// keeps the operator's <c>paymentReference</c>; an uncharged one gets its
/// own <c>applicationReference</c> there. Sites are in the adapter's order:
/// charged first.
/// <para>
/// Every type and variant is covered: add (registered ORS, charged), new ORS
/// (registered, free; approved, charged), update (approved; registered) and
/// withdraw (approved). Some submissions hold one type, others mix types, and
/// the organisations span all four nations. All are <c>submitted</c>: any
/// later state is reached through duly making, whose payment, SLA clock and
/// operator push a seed cannot honestly fake.
/// </para>
/// <para>
/// References come from the reserved blocks
/// (<see cref="WorkItemSeed.SeededSubmissionSequenceFloor"/>,
/// <see cref="WorkItemSeed.SeededInYearChangeSequenceFloor"/>), so they never
/// meet a generated one. Operator request ids start <c>seed-</c>, so no real
/// request can replay onto a seed item through the
/// (<c>operatorRequestId</c>, <c>site.siteId</c>) unique index. No
/// <see cref="SubmissionRecord"/> is written: only the replay guard reads it.
/// </para>
/// </summary>
internal static class InYearChangeSeedData
{
    /// <summary>The accreditation year every seeded change belongs to.</summary>
    public const int AccreditationYear = 2026;

    /// <summary>Each charged site's fee, as the operator backend's InYearCharges config.</summary>
    public const int ChargePerSitePence = 32_800;

    private const string InYearChangeCode = "ORS";

    // The ORS modules' type ids, and below the nations as Nation.ToString() writes them, as
    // plain strings: InYearChanges is shared by those modules, so it must not depend on them
    // (docs/work-items.md, Conventions). InYearChangeSeederTests fails if an id drifts.
    private const string AddTypeId = "add-overseas-site";
    private const string AddNewTypeId = "add-new-overseas-site";
    private const string UpdateTypeId = "update-overseas-site";
    private const string WithdrawTypeId = "withdraw-overseas-site";

    private const string SeedSource = "seeder";
    private const string BesBucket = "epr-register-enrol-bes-evidence";

    // The S3 object the re-accreditation seed's BES evidence already uses, so download links resolve.
    private const string BesKey = "bes-evidence/full-payload-verification/bes-evidence.pdf";

    // Lazy: static fields initialise in declaration order, and the organisations are declared below.
    private static readonly Lazy<IReadOnlyList<InYearChangeSeedItem>> s_items = new(BuildItems);

    /// <summary>Every seeded work item, in submission and site order.</summary>
    public static IReadOnlyList<InYearChangeSeedItem> Items => s_items.Value;

    private sealed record Organisation(
        string Name,
        string Nation,
        int OrgNumber,
        string Material,
        string MaterialCode,
        string SubmitterName,
        string SubmitterEmail
    )
    {
        private string Agency => Nation switch
        {
            "Scotland" => "S",
            "Wales" => "W",
            "NorthernIreland" => "N",
            _ => "E",
        };

        public string OrganisationId => OrgNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public string RegistrationReference => $"R26{Agency}X{OrgNumber:D6}0001{MaterialCode}";

        public string AccreditationReference => $"A26{Agency}X{OrgNumber:D6}0001{MaterialCode}";

        public string AccreditationApplicationId => $"app-iyc-{OrgNumber}-{AccreditationYear}";

        public string RegistrationId => $"reg-iyc-{OrgNumber}";

        public string PaymentReference => $"PR/PK/EXP/{OrgNumber}";
    }

    private sealed record Ors(
        int SiteId,
        string OrsId,
        string SiteName,
        string AddressLine1,
        string TownOrCity,
        string Country,
        string Coordinates,
        string ContactName,
        string ContactPhone,
        bool IsEu,
        bool IsOecd,
        string OperationCode = "R3",
        string Code1 = "B3011"
    )
    {
        public string SiteAddress => $"{AddressLine1}, {TownOrCity}, {Country}";

        public string ContactEmail =>
            $"{ContactName.Split(' ')[0].ToLowerInvariant()}.{ContactName.Split(' ')[^1].ToLowerInvariant()}@example.com";
    }

    private sealed record Site(string TypeId, bool Charged, BsonDocument Document);

    private sealed record Submission(Organisation Organisation, int SubmittedDaysAgo, Site[] Sites);

    private static readonly Organisation s_humber = new(
        "Humber Polymer Exports Ltd", "England", 500501, "Plastic", "PL", "Hannah Lee", "hannah.lee@example.com");

    private static readonly Organisation s_mersey = new(
        "Mersey Fibre Exports Ltd", "England", 500502, "Fibre", "FB", "Daniel Okafor", "daniel.okafor@example.com");

    private static readonly Organisation s_clyde = new(
        "Clyde Glass Exports Ltd", "Scotland", 500503, "Glass", "GR", "Fiona MacLeod", "fiona.macleod@example.com");

    private static readonly Organisation s_severn = new(
        "Severn Paper Exports Ltd", "Wales", 500504, "Paper", "PA", "Rhys Evans", "rhys.evans@example.com");

    private static readonly Organisation s_lagan = new(
        "Lagan Steel Exports Ltd", "NorthernIreland", 500505, "Steel", "ST", "Ciara Byrne", "ciara.byrne@example.com");

    // Oldest first, so the reference sequence rises with submission time as the generator's would.
    private static Submission[] Submissions() =>
    [
        // SUB-2026-9001: two registered ORS added to the accreditation.
        new(s_humber, 14,
        [
            Add(s_humber, new(1, "001", "Rotterdam Polymer Recovery BV", "12 Waalhaven Oostzijde", "Rotterdam", "Netherlands", "51.8970, 4.4370", "Pieter de Vries", "+31 10 555 0101", true, true)),
            Add(s_humber, new(2, "002", "Antwerp Plastics Reprocessing NV", "40 Haven 1200", "Antwerp", "Belgium", "51.2600, 4.3600", "Lotte Peeters", "+32 3 555 0102", true, true)),
        ]),
        // SUB-2026-9002: one new registered ORS.
        new(s_humber, 12,
        [
            NewRegistered(new(4, "004", "Valencia Plastic Recyclers SL", "3 Calle del Puerto", "Valencia", "Spain", "39.4500, -0.3200", "Lucia Garcia", "+34 96 555 0104", true, true)),
        ]),
        // SUB-2026-9003: two approved ORS updated.
        new(s_mersey, 10,
        [
            UpdateApproved(s_mersey, new(1, "001", "Hamburg Fibre Mill GmbH", "5 Kehrwieder", "Hamburg", "Germany", "53.5430, 9.9850", "Anna Schmidt", "+49 40 555 0201", true, true, "R3", "B3020"), changeInterimSite: true),
            UpdateApproved(s_mersey, new(2, "002", "Porto Paper Fibre Lda", "88 Rua do Porto", "Porto", "Portugal", "41.1500, -8.6100", "Joao Silva", "+351 22 555 0202", true, true, "R3", "B3020"), addBesEvidence: true),
        ]),
        // SUB-2026-9004: one approved ORS withdrawn.
        new(s_mersey, 9,
        [
            Withdraw(s_mersey, new(3, "003", "Ghent Fibre Recovery NV", "21 Kanaaldok", "Ghent", "Belgium", "51.0900, 3.7400", "Wout Jacobs", "+32 9 555 0203", true, true, "R3", "B3020")),
        ]),
        // SUB-2026-9005: mixed - a new approved ORS, a registered ORS update and an approved ORS withdrawal.
        new(s_humber, 7,
        [
            NewApproved(s_humber, new(5, "005", "Lyon Polymer Recovery SAS", "1 Rue du Port", "Lyon", "France", "45.7640, 4.8357", "Marie Dubois", "+33 4 555 0105", true, true)),
            UpdateRegistered(new(6, "006", "Izmir Plastic Recovery AS", "14 Liman Caddesi", "Izmir", "Turkey", "38.4400, 27.1400", "Emre Yilmaz", "+90 232 555 0106", false, true)),
            Withdraw(s_humber, new(3, "003", "Gdansk Polymer Works", "1 Harbour Estate", "Gdansk", "Poland", "54.3520, 18.6466", "Marta Kowalska", "+48 58 555 0103", true, true)),
        ]),
        // SUB-2026-9006: mixed - a registered ORS added and an approved ORS updated.
        new(s_lagan, 5,
        [
            Add(s_lagan, new(1, "001", "Rotterdam Steel Scrap BV", "7 Merwehaven", "Rotterdam", "Netherlands", "51.9000, 4.4300", "Sanne Bakker", "+31 10 555 0501", true, true, "R4", "B1010")),
            UpdateApproved(s_lagan, new(2, "002", "Dunkirk Steel Recovery SAS", "9 Quai de la Citadelle", "Dunkirk", "France", "51.0340, 2.3770", "Luc Martin", "+33 3 555 0502", true, true, "R4", "B1010")),
        ]),
        // SUB-2026-9007: mixed - new approved and new registered ORS, and a registered ORS update.
        new(s_clyde, 4,
        [
            NewApproved(s_clyde, new(4, "004", "Bergen Glass Recovery AS", "2 Bryggen", "Bergen", "Norway", "60.3970, 5.3240", "Ingrid Hansen", "+47 55 555 0304", false, true, "R5", "B2020")),
            NewRegistered(new(5, "005", "Aarhus Cullet Processing ApS", "6 Havnegade", "Aarhus", "Denmark", "56.1530, 10.2140", "Mads Nielsen", "+45 86 555 0305", true, true, "R5", "B2020")),
            UpdateRegistered(new(2, "002", "Cork Glass Reprocessing Ltd", "11 Marina Road", "Cork", "Ireland", "51.8990, -8.4520", "Siobhan Murphy", "+353 21 555 0302", true, true, "R5", "B2020")),
        ]),
        // SUB-2026-9008: mixed - one of each: add, new registered ORS, approved ORS update and withdrawal.
        new(s_severn, 2,
        [
            Add(s_severn, new(1, "001", "Le Havre Paper Recovery SAS", "4 Quai de Southampton", "Le Havre", "France", "49.4840, 0.1070", "Claire Bernard", "+33 2 555 0401", true, true, "R3", "B3020")),
            NewRegistered(new(4, "004", "Tallinn Paper Recovery OU", "10 Sadama", "Tallinn", "Estonia", "59.4420, 24.7650", "Kati Tamm", "+372 6 555 0404", true, true, "R3", "B3020")),
            UpdateApproved(s_severn, new(2, "002", "Turin Paper Mill SpA", "30 Via Nizza", "Turin", "Italy", "45.0700, 7.6860", "Marco Rossi", "+39 011 555 0402", true, true, "R3", "B3020")),
            Withdraw(s_severn, new(3, "003", "Klang Paper Fibre Sdn Bhd", "88 Jalan Pelabuhan", "Port Klang", "Malaysia", "3.0044, 101.3928", "Aisyah Rahman", "+60 3 555 0403", false, false, "R3", "B3020")),
        ]),
        // SUB-2026-9009: two new approved ORS.
        new(s_clyde, 1,
        [
            NewApproved(s_clyde, new(6, "006", "Rouen Glass Remelt SAS", "15 Quai de Boisguilbert", "Rouen", "France", "49.4430, 1.0890", "Julien Petit", "+33 2 555 0306", true, true, "R5", "B2020")),
            NewApproved(s_clyde, new(7, "007", "Bilbao Cullet Works SL", "8 Muelle de Zorroza", "Bilbao", "Spain", "43.2630, -2.9350", "Ane Etxeberria", "+34 94 555 0307", true, true, "R5", "B2020")),
        ]),
    ];

    private static IReadOnlyList<InYearChangeSeedItem> BuildItems()
    {
        var items = new List<InYearChangeSeedItem>();
        var applicationOrdinal = 0;
        foreach (var (submission, submissionOrdinal) in Submissions().Select((s, i) => (s, i)))
        {
            var organisation = submission.Organisation;
            var submissionReference = WorkItemSeed.SubmissionReference(AccreditationYear, submissionOrdinal);
            var charged = submission.Sites.Count(s => s.Charged);
            var operatorRequestId = $"seed-iyc-request-{submissionReference}";
            var request = new BsonDocument
            {
                ["operatorRequestId"] = operatorRequestId,
                ["operatorOrganisationId"] = organisation.OrganisationId,
                ["accreditationApplicationId"] = organisation.AccreditationApplicationId,
                ["organisationName"] = organisation.Name,
                ["registrationId"] = organisation.RegistrationId,
                ["registrationReference"] = organisation.RegistrationReference,
                ["accreditationReference"] = organisation.AccreditationReference,
                ["material"] = organisation.Material,
                ["accreditationYear"] = AccreditationYear,
                ["nation"] = organisation.Nation,
                ["wasteProcessingType"] = "exporter",
                ["operatorOrgNumber"] = organisation.OrgNumber,
                ["chargePence"] = charged * ChargePerSitePence,
                ["submittedBy"] = new BsonDocument
                {
                    ["fullName"] = organisation.SubmitterName,
                    ["jobTitle"] = "Compliance Manager",
                    ["email"] = organisation.SubmitterEmail,
                },
            };
            if (charged > 0)
            {
                request["paymentReference"] = organisation.PaymentReference;
            }
            request["source"] = SeedSource;

            foreach (var (site, siteIndex) in submission.Sites.Select((s, i) => (s, i)))
            {
                var applicationReference = WorkItemSeed.InYearChangeReference(
                    InYearChangeCode, AccreditationYear, applicationOrdinal++);
                var payload = request.DeepClone().AsBsonDocument;
                payload["site"] = site.Document.DeepClone();
                payload["submissionReference"] = submissionReference;
                payload["submissionSize"] = submission.Sites.Length;
                payload["applicationReference"] = applicationReference;
                payload["paymentReference"] = site.Charged ? organisation.PaymentReference : applicationReference;
                items.Add(new InYearChangeSeedItem(
                    $"iyc-{submissionReference}-{siteIndex + 1}",
                    site.TypeId,
                    submission.SubmittedDaysAgo,
                    organisation.SubmitterEmail,
                    organisation.SubmitterName,
                    payload));
            }
        }
        return items;
    }

    // RA-739: as CaseManagementSiteFrom, the ORS as the accreditation holds it.
    private static BsonDocument OrsAsHeld(Ors ors, bool selected) =>
        new()
        {
            ["siteId"] = ors.SiteId,
            ["selected"] = selected,
            ["orsId"] = ors.OrsId,
            ["siteName"] = ors.SiteName,
            ["siteAddress"] = ors.SiteAddress,
            ["addressLine1"] = ors.AddressLine1,
            ["townOrCity"] = ors.TownOrCity,
            ["country"] = ors.Country,
            ["coordinates"] = ors.Coordinates,
            ["contactName"] = ors.ContactName,
            ["contactEmail"] = ors.ContactEmail,
            ["contactPhone"] = ors.ContactPhone,
            ["operationCodes"] = new BsonArray { ors.OperationCode },
            ["code1"] = ors.Code1,
            ["repatriatedLoads"] = "Rejected loads are returned to the UK exporter.",
            ["conditionsOfExport"] = true,
            ["isEu"] = ors.IsEu,
            ["isOecd"] = ors.IsOecd,
            ["interimSites"] = new BsonArray { InterimSite(ors) },
            ["besEvidence"] = BesEvidence($"seed-bes-{ors.OrsId}-{ors.SiteId}"),
        };

    // RA-681: an add's ORS is registered (not selected) until the add is granted; it is charged.
    private static Site Add(Organisation organisation, Ors ors)
    {
        var site = OrsAsHeld(ors, selected: false);
        site["suppliedFields"] = new BsonArray();
        site["chargePence"] = ChargePerSitePence;
        site["accreditationApplicationId"] = organisation.AccreditationApplicationId;
        return new Site(AddTypeId, Charged: true, site);
    }

    // RA-659: a new ORS the operator only registers: its own details, not selected, free, registration-only.
    private static Site NewRegistered(Ors ors) =>
        new(AddNewTypeId, Charged: false, NewOrs(ors, selected: false));

    // RA-667: a new ORS added to the accreditation: selected, with its answers, BES evidence and charge.
    private static Site NewApproved(Organisation organisation, Ors ors)
    {
        var site = NewOrs(ors, selected: true);
        site["accreditationApplicationId"] = organisation.AccreditationApplicationId;
        return new Site(AddNewTypeId, Charged: true, site);
    }

    private static BsonDocument NewOrs(Ors ors, bool selected)
    {
        var site = new BsonDocument
        {
            ["siteId"] = ors.SiteId,
            ["selected"] = selected,
            ["orsId"] = ors.OrsId,
            ["siteName"] = ors.SiteName,
            ["siteAddress"] = ors.SiteAddress,
            ["addressLine1"] = ors.AddressLine1,
            ["townOrCity"] = ors.TownOrCity,
            ["country"] = ors.Country,
            ["coordinates"] = ors.Coordinates,
            ["contactName"] = ors.ContactName,
            ["contactEmail"] = ors.ContactEmail,
            ["contactPhone"] = ors.ContactPhone,
            ["operationCodes"] = new BsonArray { ors.OperationCode },
        };
        if (selected)
        {
            site["code1"] = ors.Code1;
            site["repatriatedLoads"] = "Rejected loads are returned to the UK exporter.";
            site["conditionsOfExport"] = true;
        }
        site["interimSites"] = new BsonArray();
        site["besEvidence"] = selected
            ? BesEvidence($"seed-bes-{ors.OrsId}-{ors.SiteId}")
            : new BsonDocument { ["files"] = new BsonArray() };
        if (selected)
        {
            site["interimSiteChanges"] = new BsonArray
            {
                new BsonDocument
                {
                    ["changeId"] = $"seed-change-{ors.OrsId}-1",
                    ["action"] = "add",
                    ["proposed"] = InterimDetails(ors, $"{ors.TownOrCity} Transfer Depot"),
                },
            };
        }
        site["chargePence"] = selected ? ChargePerSitePence : 0;
        site["accreditationApplicationId"] = BsonNull.Value;
        return site;
    }

    // RA-682: an approved ORS's update, as the ORS stands plus its details as they were and as proposed.
    private static Site UpdateApproved(
        Organisation organisation,
        Ors ors,
        bool changeInterimSite = false,
        bool addBesEvidence = false
    )
    {
        var site = OrsAsHeld(ors, selected: true);
        site["chargePence"] = 0;
        site["previous"] = Details(ors, ors.SiteName, ors.ContactName);
        site["proposed"] = Details(ors, ors.SiteName, "Alex Morgan");
        var changes = new BsonArray();
        if (changeInterimSite)
        {
            changes.Add(new BsonDocument
            {
                ["changeId"] = $"seed-change-{ors.OrsId}-1",
                ["action"] = "change",
                ["interimSiteId"] = 100 + ors.SiteId,
                ["previous"] = InterimDetails(ors, $"{ors.TownOrCity} Transfer Hub"),
                ["proposed"] = InterimDetails(ors, $"{ors.TownOrCity} Port Hub"),
            });
        }
        site["interimSiteChanges"] = changes;
        if (addBesEvidence)
        {
            site["addedBesEvidence"] = BesEvidence($"seed-bes-{ors.OrsId}-{ors.SiteId}-added");
        }
        site["accreditationApplicationId"] = organisation.AccreditationApplicationId;
        return new Site(UpdateTypeId, Charged: false, site);
    }

    // RA-683: a registered ORS's update, as it stood (previous) and as proposed; registration-only and free.
    private static Site UpdateRegistered(Ors ors)
    {
        var previous = Details(ors, ors.SiteName, ors.ContactName);
        previous["country"] = ors.Country;
        previous["coordinates"] = ors.Coordinates;
        previous["operationCodes"] = new BsonArray { ors.OperationCode };
        var proposed = Details(ors, $"{ors.SiteName} (renamed)", ors.ContactName);
        proposed["country"] = ors.Country;
        proposed["coordinates"] = ors.Coordinates;
        proposed["operationCodes"] = new BsonArray { ors.OperationCode, "R13" };
        var site = new BsonDocument
        {
            ["siteId"] = ors.SiteId,
            ["selected"] = false,
            ["orsId"] = ors.OrsId,
            ["siteName"] = ors.SiteName,
            ["siteAddress"] = ors.SiteAddress,
            ["addressLine1"] = ors.AddressLine1,
            ["townOrCity"] = ors.TownOrCity,
            ["country"] = ors.Country,
            ["coordinates"] = ors.Coordinates,
            ["contactName"] = ors.ContactName,
            ["contactEmail"] = ors.ContactEmail,
            ["contactPhone"] = ors.ContactPhone,
            ["operationCodes"] = new BsonArray { ors.OperationCode },
            ["interimSites"] = new BsonArray(),
            ["besEvidence"] = new BsonDocument { ["files"] = new BsonArray() },
            ["chargePence"] = 0,
            ["previous"] = previous,
            ["proposed"] = proposed,
            ["interimSiteChanges"] = new BsonArray(),
            ["accreditationApplicationId"] = BsonNull.Value,
        };
        return new Site(UpdateTypeId, Charged: false, site);
    }

    // RA-676: a withdrawal is the ORS as it stands; only an approved ORS can be withdrawn, so it is selected.
    private static Site Withdraw(Organisation organisation, Ors ors)
    {
        var site = OrsAsHeld(ors, selected: true);
        site["chargePence"] = 0;
        site["accreditationApplicationId"] = organisation.AccreditationApplicationId;
        return new Site(WithdrawTypeId, Charged: false, site);
    }

    private static BsonDocument Details(Ors ors, string siteName, string contactName) =>
        new()
        {
            ["siteName"] = siteName,
            ["addressLine1"] = ors.AddressLine1,
            ["townOrCity"] = ors.TownOrCity,
            ["contactName"] = contactName,
            ["contactEmail"] = ors.ContactEmail,
            ["contactPhone"] = ors.ContactPhone,
            ["repatriatedLoads"] = "Rejected loads are returned to the UK exporter.",
        };

    private static BsonDocument InterimSite(Ors ors) =>
        new()
        {
            ["siteId"] = 100 + ors.SiteId,
            ["siteNumber"] = "001",
            ["isNewSite"] = false,
            ["country"] = ors.Country,
            ["siteName"] = $"{ors.TownOrCity} Transfer Hub",
            ["addressLine1"] = "1 Quay Street",
            ["townOrCity"] = ors.TownOrCity,
            ["contactName"] = "Alex Morgan",
            ["contactEmail"] = "alex.morgan@example.com",
            ["contactPhone"] = "0123456789",
            ["operationCodes"] = new BsonArray { "R13" },
            ["createdAt"] = "2025-09-01T09:00:00Z",
        };

    private static BsonDocument InterimDetails(Ors ors, string siteName) =>
        new()
        {
            ["country"] = ors.Country,
            ["siteName"] = siteName,
            ["addressLine1"] = "1 Quay Street",
            ["townOrCity"] = ors.TownOrCity,
            ["contactName"] = "Alex Morgan",
            ["contactEmail"] = "alex.morgan@example.com",
            ["contactPhone"] = "0123456789",
            ["operationCodes"] = new BsonArray { "R13" },
        };

    private static BsonDocument BesEvidence(string fileId) =>
        new()
        {
            ["files"] = new BsonArray
            {
                new BsonDocument
                {
                    ["fileId"] = fileId,
                    ["filename"] = "bes-evidence.pdf",
                    ["contentType"] = "application/pdf",
                    ["uploadedAt"] = "2026-01-15T10:00:00Z",
                    ["scanStatus"] = "Clean",
                    ["besEvidenceValidFromDate"] = "2026-01-01",
                    ["besEvidenceExpiryDate"] = "2027-12-31",
                    ["s3Key"] = BesKey,
                    ["s3Bucket"] = BesBucket,
                },
            },
        };
}

/// <summary>
/// One seeded in-year change work item before it is stamped with its type:
/// <see cref="ToWorkItem"/> builds the work item as
/// <c>WorkItemService.NewSubmittedWorkItem</c> does, with its birth audit entry.
/// </summary>
internal sealed record InYearChangeSeedItem(
    string SeedKey,
    string TypeId,
    int SubmittedDaysAgo,
    string SubmitterEmail,
    string SubmitterName,
    BsonDocument Payload
)
{
    /// <summary>The client every real in-year change arrives from: the operator backend.</summary>
    public const string SubmittedByClientId = CallerAccessPolicies.BackendClientIdDefault;

    public WorkItem ToWorkItem(IWorkItemType type, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(type);
        var submittedAt = now.AddDays(-SubmittedDaysAgo);
        var payload = Payload.DeepClone().AsBsonDocument;
        var workItem = new WorkItem
        {
            Id = WorkItemSeed.DeterministicId(TypeId, SeedKey),
            TypeId = TypeId,
            StateId = type.InitialState.Id,
            SubmittedAt = submittedAt,
            LastModifiedAt = submittedAt,
            SubmittedBy = SubmittedByClientId,
            Payload = payload,
        };
        workItem.AuditLog.Add(
            new WorkItemAuditEntry
            {
                Action = "work-item-submitted",
                ActionDisplayName = "Work item submitted",
                Details = new Dictionary<string, string?>
                {
                    ["typeId"] = TypeId,
                    ["stateId"] = type.InitialState.Id,
                    ["templateVersion"] = type.TemplateVersion,
                    ["source"] = payload["source"].AsString,
                    ["clientId"] = SubmittedByClientId,
                    ["userId"] = SubmitterEmail,
                    ["applicationReference"] = payload["applicationReference"].AsString,
                },
                CreatedAt = submittedAt,
                CreatedBy = SubmitterEmail,
                CreatedByName = SubmitterName,
                StateId = type.InitialState.Id,
            }
        );
        return workItem;
    }
}
