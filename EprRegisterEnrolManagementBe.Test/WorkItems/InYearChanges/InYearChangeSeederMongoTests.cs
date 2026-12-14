using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-863: the whole demo seed (re-accreditation and in-year change) goes
/// into a real collection, with its unique indexes, in one boot, and a mixed
/// submission reads back whole by its reference, as the Related requests tab
/// (RA-770) and the Application reference filter read it.
/// </summary>
public sealed class InYearChangeSeederMongoTests : IAsyncDisposable
{
    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _clientFactory;
    private readonly WorkItemPersistence _persistence;

    public InYearChangeSeederMongoTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("in_year_change_seed");
        _clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new WorkItemPersistence(_clientFactory, NullLoggerFactory.Instance);
    }

    public async ValueTask DisposeAsync() => await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

    [Fact]
    public async Task Every_seed_item_is_inserted_and_a_mixed_submission_reads_back_whole()
    {
        IWorkItemType[] types =
        [
            new ReAccreditationType(),
            new AddOverseasSiteType(),
            new AddNewOverseasSiteType(),
            new UpdateOverseasSiteType(),
            new WithdrawOverseasSiteType(),
        ];
        var services = new ServiceCollection()
            .AddSingleton<IWorkItemPersistence>(_persistence)
            .AddSingleton<IWorkItemRegistry>(new WorkItemRegistry(types))
            .AddSingleton<INationResolver, NationResolver>()
            .AddSingleton<IWorkItemSeeder, ReAccreditationSeeder>();
        foreach (var type in types.Skip(1))
        {
            services.AddSingleton<IWorkItemSeeder>(new InYearChangeSeeder(type.TypeId));
        }
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WorkItems:SeedOnStartup"] = "true" })
            .Build();
        var token = TestContext.Current.CancellationToken;

        await new WorkItemSeederHostedService(
            services.BuildServiceProvider(),
            config,
            NullLogger<WorkItemSeederHostedService>.Instance
        ).StartAsync(token);

        foreach (var seeded in InYearChangeSeedData.Items)
        {
            var stored = await _persistence.GetByIdAsync(WorkItemSeed.DeterministicId(seeded.TypeId, seeded.SeedKey), token);
            Assert.NotNull(stored);
            Assert.NotNull(stored.TemplateSnapshot);
            Assert.Equal(types.Single(t => t.TypeId == seeded.TypeId).TemplateVersion, stored.TemplateVersion);
        }

        var mixed = WorkItemSeed.SubmissionReference(InYearChangeSeedData.AccreditationYear, 7);
        var related = await _persistence.FindBySubmissionReferenceAsync(mixed, token);
        Assert.Equal(4, related.Count);
        Assert.Equal(4, related.Select(i => i.TypeId).Distinct().Count());
    }
}
