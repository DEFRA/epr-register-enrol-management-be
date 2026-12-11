using System.Text.RegularExpressions;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-863: the in-year change demo seed stays a set of submissions the real
/// submit path could have produced, and its references stay out of the
/// generators' way.
/// </summary>
public class InYearChangeSeederTests
{
    private static readonly IWorkItemType[] s_types =
    [
        new AddOverseasSiteType(),
        new AddNewOverseasSiteType(),
        new UpdateOverseasSiteType(),
        new WithdrawOverseasSiteType(),
    ];

    private static readonly WorkItemRegistry s_registry = new(s_types);

    private static List<WorkItem> BuildAll()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        return s_types.SelectMany(type => new InYearChangeSeeder(type.TypeId).Build(type, time)).ToList();
    }

    private static Dictionary<string, List<WorkItem>> BySubmission() =>
        BuildAll()
            .GroupBy(item => item.Payload["submissionReference"].AsString)
            .ToDictionary(group => group.Key, group => group.ToList());

    private static string Variant(WorkItem item) =>
        $"{item.TypeId}:{(item.Payload["site"]["selected"].AsBoolean ? "approved" : "registered")}";

    [Fact]
    public void Each_seeder_yields_only_its_own_type()
    {
        var time = new FakeTimeProvider();
        foreach (var type in s_types)
        {
            var items = new InYearChangeSeeder(type.TypeId).Build(type, time).ToList();
            Assert.NotEmpty(items);
            Assert.All(items, item => Assert.Equal(type.TypeId, item.TypeId));
        }
    }

    [Fact]
    public void Every_type_and_variant_is_seeded_and_no_other()
    {
        var variants = BuildAll().Select(Variant).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                "add-overseas-site:registered",
                "add-new-overseas-site:registered",
                "add-new-overseas-site:approved",
                "update-overseas-site:approved",
                "update-overseas-site:registered",
                "withdraw-overseas-site:approved",
            },
            variants
        );
    }

    [Fact]
    public void Some_submissions_hold_one_type_and_some_mix_types()
    {
        var typeCounts = BySubmission().Values.Select(items => items.Select(i => i.TypeId).Distinct().Count()).ToList();

        Assert.Contains(typeCounts, count => count == 1);
        Assert.Contains(typeCounts, count => count >= 3);
    }

    [Fact]
    public void Organisations_span_every_nation_mostly_England()
    {
        var nationBySubmission = BySubmission()
            .Values.Select(items => items.Select(i => i.Payload["nation"].AsString).Distinct().Single())
            .ToList();

        Assert.Equal(
            new[] { "England", "NorthernIreland", "Scotland", "Wales" },
            nationBySubmission.Distinct().Order(StringComparer.Ordinal).ToArray()
        );
        Assert.True(nationBySubmission.Count(n => n == "England") > nationBySubmission.Count / 3);
    }

    [Fact]
    public void Every_submission_passes_the_per_site_submit_validation()
    {
        // Rebuilds each submission's request (its shared fields plus every site,
        // naming its own type) and checks it as WorkItemService.ValidatePerSitePayload does.
        foreach (var (reference, items) in BySubmission())
        {
            var request = items[0].Payload.DeepClone().AsBsonDocument;
            foreach (var field in new[] { "site", "submissionReference", "submissionSize", "applicationReference" })
            {
                request.Remove(field);
            }
            var charged = items.Any(i => i.Payload["paymentReference"] != i.Payload["applicationReference"]);
            if (!charged)
            {
                request.Remove("paymentReference");
            }
            else
            {
                request["paymentReference"] = items.First(i =>
                    i.Payload["paymentReference"] != i.Payload["applicationReference"])
                    .Payload["paymentReference"];
            }
            request["sites"] = new BsonArray(items.Select(i =>
            {
                var site = i.Payload["site"].DeepClone().AsBsonDocument;
                site["typeId"] = i.TypeId;
                return site;
            }));

            var siteTypes = SubmissionPayload.ResolveSiteTypes(request, s_types[0], s_registry.Find, out var error);
            Assert.Null(error);
            var required = request["sites"]
                .AsBsonArray.Zip(siteTypes)
                .SelectMany(pair => pair.Second.RequiredSiteSubmissionFields(pair.First.AsBsonDocument))
                .Distinct(StringComparer.Ordinal);
            Assert.True(SubmissionPayload.Validate(request, required) is null, reference);
            Assert.Null(new InYearChangeReferenceGenerator(new NoSequences()).Validate(request));
        }
    }

    [Fact]
    public void Items_of_one_submission_share_its_request_and_size_as_the_split_does()
    {
        foreach (var (reference, items) in BySubmission())
        {
            Assert.All(items, item =>
            {
                Assert.Equal(items.Count, item.Payload["submissionSize"].AsInt32);
                Assert.Equal(items[0].Payload["operatorRequestId"], item.Payload["operatorRequestId"]);
                Assert.Equal(items[0].Payload["chargePence"], item.Payload["chargePence"]);
                Assert.Equal(items[0].SubmittedAt, item.SubmittedAt);
                Assert.False(item.Payload.Contains("sites"), reference);
            });
            Assert.Equal(
                items.Count,
                items.Select(i => i.Payload["site"]["siteId"].AsInt32).Distinct().Count()
            );
        }
    }

    [Fact]
    public void Charged_sites_carry_the_operator_payment_reference_and_the_rest_their_own_reference()
    {
        foreach (var item in BuildAll())
        {
            var charge = item.Payload["site"]["chargePence"].AsInt32;
            var expected = charge > 0
                ? $"PR/PK/EXP/{item.Payload["operatorOrgNumber"].AsInt32}"
                : item.Payload["applicationReference"].AsString;
            Assert.Equal(expected, item.Payload["paymentReference"].AsString);
        }

        foreach (var items in BySubmission().Values)
        {
            var total = items.Sum(i => i.Payload["site"]["chargePence"].AsInt32);
            Assert.All(items, item => Assert.Equal(total, item.Payload["chargePence"].AsInt32));
        }
    }

    [Fact]
    public void References_are_well_formed_unique_and_in_the_reserved_seed_blocks()
    {
        var items = BuildAll();
        var applicationReferences = items.Select(i => i.Payload["applicationReference"].AsString).ToList();
        Assert.Equal(applicationReferences.Count, applicationReferences.Distinct(StringComparer.Ordinal).Count());

        foreach (var item in items)
        {
            var submissionReference = item.Payload["submissionReference"].AsString;
            Assert.True(SubmissionReferenceFormat.IsValid(submissionReference), submissionReference);
            var submission = Regex.Match(submissionReference, @"^SUB-(\d{4})-(\d+)$");
            Assert.Equal(item.Payload["accreditationYear"].AsInt32.ToString(), submission.Groups[1].Value);
            Assert.True(long.Parse(submission.Groups[2].Value) >= WorkItemSeed.SeededSubmissionSequenceFloor);

            var application = Regex.Match(item.Payload["applicationReference"].AsString, @"^IYC-ORS-(\d{4})-(\d{5})$");
            Assert.True(application.Success, item.Payload["applicationReference"].AsString);
            Assert.Equal(submission.Groups[1].Value, application.Groups[1].Value);
            Assert.True(long.Parse(application.Groups[2].Value) >= WorkItemSeed.SeededInYearChangeSequenceFloor);

            Assert.StartsWith("seed-", item.Payload["operatorRequestId"].AsString);
        }
    }

    [Fact]
    public async Task The_generators_issue_none_of_the_seeded_references_below_the_reserved_blocks()
    {
        var items = BuildAll();
        var seededSubmissions = items.Select(i => i.Payload["submissionReference"].AsString).ToHashSet();
        var seededApplications = items.Select(i => i.Payload["applicationReference"].AsString).ToHashSet();
        var sequences = new CountingSequences();
        var submissions = new SubmissionReferenceGenerator(sequences);
        var inYearChanges = new InYearChangeReferenceGenerator(sequences);
        var payload = new BsonDocument { ["accreditationYear"] = InYearChangeSeedData.AccreditationYear };
        var token = TestContext.Current.CancellationToken;

        for (var i = 1; i < WorkItemSeed.SeededSubmissionSequenceFloor; i++)
        {
            var reference = await submissions.GenerateAsync(null, InYearChangeSeedData.AccreditationYear, token);
            Assert.DoesNotContain(reference, seededSubmissions);
        }
        for (var i = 1; i < WorkItemSeed.SeededInYearChangeSequenceFloor; i++)
        {
            var reference = await inYearChanges.GenerateAsync("ORS", payload, token);
            Assert.DoesNotContain(reference, seededApplications);
        }
    }

    [Fact]
    public void Work_items_are_submitted_with_a_birth_entry_and_stable_ids()
    {
        var first = BuildAll();
        var second = BuildAll();

        Assert.Equal(first.Select(i => i.Id), second.Select(i => i.Id));
        Assert.Equal(first.Count, first.Select(i => i.Id).Distinct().Count());
        Assert.All(first, item =>
        {
            Assert.Equal("submitted", item.StateId);
            Assert.Null(item.SlaClock);
            Assert.Null(item.AssignedToId);
            Assert.Equal("epr-register-enrol-backend", item.SubmittedBy);
            var birth = Assert.Single(item.AuditLog);
            Assert.Equal("work-item-submitted", birth.Action);
            Assert.Equal(item.Payload["applicationReference"].AsString, birth.Details["applicationReference"]);
            Assert.Equal(item.TypeId, birth.Details["typeId"]);
            Assert.Equal(item.Payload["submittedBy"]["email"].AsString, birth.CreatedBy);
        });
    }

    private sealed class NoSequences : IReferenceSequenceStore
    {
        public Task<long> NextAsync(string sequenceKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Validation allocates nothing.");

        public Task<long> NextAsync(
            IClientSessionHandle session,
            string sequenceKey,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Validation allocates nothing.");
    }

    private sealed class CountingSequences : IReferenceSequenceStore
    {
        private readonly Dictionary<string, long> _counters = new(StringComparer.Ordinal);

        public Task<long> NextAsync(string sequenceKey, CancellationToken cancellationToken = default)
        {
            _counters[sequenceKey] = _counters.GetValueOrDefault(sequenceKey) + 1;
            return Task.FromResult(_counters[sequenceKey]);
        }

        public Task<long> NextAsync(
            IClientSessionHandle session,
            string sequenceKey,
            CancellationToken cancellationToken = default
        ) => NextAsync(sequenceKey, cancellationToken);
    }
}
