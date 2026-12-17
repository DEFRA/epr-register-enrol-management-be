using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Workflows;

/// <summary>
/// RA-884: every type on the Standard workflow gets the duly make whilst
/// queried and the query close for a determination: its template version is
/// bumped and its snapshot migration adds the two declarations to the frozen
/// snapshot of every work item already in flight.
/// </summary>
public sealed class StandardQueryDeterminationSnapshotMigrationTests
{
    private static readonly string[] s_ra884ActionIds =
    [
        StandardWorkflow.DulyMakeWhilstQueriedActionId,
        StandardWorkflow.CloseQueryForDeterminationActionId,
    ];

    /// <summary>Each type, the version before RA-884, the version it is now, and its migration.</summary>
    public static TheoryData<string> TypeIds =>
        new(
            ReAccreditationType.Id,
            AddOverseasSiteType.Id,
            AddNewOverseasSiteType.Id,
            UpdateOverseasSiteType.Id,
            WithdrawOverseasSiteType.Id,
            TonnageBandUpgradeType.Id
        );

    private sealed record Case(IWorkItemType Type, string PreviousVersion, string Version, IWorkItemMigration Migration);

    private static Case For(string typeId) =>
        typeId switch
        {
            ReAccreditationType.Id => new(
                new ReAccreditationType(),
                "v19",
                "v20",
                new ReAccreditationQueryDeterminationSnapshotMigration(
                    NullLogger<ReAccreditationQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            AddOverseasSiteType.Id => new(
                new AddOverseasSiteType(),
                "v3",
                "v4",
                new AddOverseasSiteQueryDeterminationSnapshotMigration(
                    NullLogger<AddOverseasSiteQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            AddNewOverseasSiteType.Id => new(
                new AddNewOverseasSiteType(),
                "v1",
                "v2",
                new AddNewOverseasSiteQueryDeterminationSnapshotMigration(
                    NullLogger<AddNewOverseasSiteQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            UpdateOverseasSiteType.Id => new(
                new UpdateOverseasSiteType(),
                "v2",
                "v3",
                new UpdateOverseasSiteQueryDeterminationSnapshotMigration(
                    NullLogger<UpdateOverseasSiteQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            WithdrawOverseasSiteType.Id => new(
                new WithdrawOverseasSiteType(),
                "v1",
                "v2",
                new WithdrawOverseasSiteQueryDeterminationSnapshotMigration(
                    NullLogger<WithdrawOverseasSiteQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            TonnageBandUpgradeType.Id => new(
                new TonnageBandUpgradeType(),
                "v1",
                "v2",
                new TonnageBandUpgradeQueryDeterminationSnapshotMigration(
                    NullLogger<TonnageBandUpgradeQueryDeterminationSnapshotMigration>.Instance
                )
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(typeId)),
        };

    /// <summary>The type's rules as they stood before RA-884: its live rules without the two declarations.</summary>
    private static WorkItemTemplateSnapshot PreRa884(Case c) =>
        new()
        {
            TemplateVersion = c.PreviousVersion,
            States = c.Type.States,
            Transitions = c.Type.Transitions.Where(t => !s_ra884ActionIds.Contains(t.ActionId)).ToList(),
        };

    private static WorkItem Item(string typeId, WorkItemTemplateSnapshot snapshot) =>
        new()
        {
            TypeId = typeId,
            StateId = "queried",
            AssignedToId = "bob-1",
            TemplateSnapshot = snapshot,
            TemplateVersion = snapshot.TemplateVersion,
            SubmittedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow,
        };

    private static IWorkItemPersistence PersistenceReturning(WorkItem item, CancellationToken ct)
    {
        var persistence = Substitute.For<IWorkItemPersistence>();
        persistence
            .QueryAsync(Arg.Any<WorkItemQuery>(), ct)
            .Returns(new WorkItemPage([item], 1, 1, WorkItemQuery.MaxPageSize));
        persistence.GetByIdAsync(item.Id, ct).Returns(item);
        return persistence;
    }

    private static IEnumerable<(string, string, string, string, bool)> Keys(IEnumerable<WorkItemTransition> transitions) =>
        transitions
            .Select(t => (t.ActionId, t.DisplayName, t.FromStateId, t.ToStateId, t.CallerInvocable))
            .OrderBy(k => k.ActionId, StringComparer.Ordinal)
            .ThenBy(k => k.FromStateId, StringComparer.Ordinal)
            .ThenBy(k => k.ToStateId, StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(TypeIds))]
    public void The_type_is_on_the_new_version_and_declares_both(string typeId)
    {
        var c = For(typeId);

        Assert.Equal(c.Version, c.Type.TemplateVersion);
        var dulyMake = Assert.Single(c.Type.Transitions, t => t.ActionId == "duly-make-during-query");
        Assert.Equal(("queried", "queried", false), (dulyMake.FromStateId, dulyMake.ToStateId, dulyMake.CallerInvocable));
        var close = Assert.Single(c.Type.Transitions, t => t.ActionId == "close-query-for-determination");
        Assert.Equal(
            ("queried", "awaiting-decision", false, "Query closed by determination"),
            (close.FromStateId, close.ToStateId, close.CallerInvocable, close.DisplayName)
        );
    }

    [Theory]
    [MemberData(nameof(TypeIds))]
    public async Task ApplyAsync_brings_a_pre_ra_884_snapshot_onto_the_live_rules(string typeId)
    {
        var ct = TestContext.Current.CancellationToken;
        var c = For(typeId);
        var item = Item(typeId, PreRa884(c));
        var persistence = PersistenceReturning(item, ct);

        await c.Migration.ApplyAsync(persistence, ct);

        Assert.Equal(c.Version, item.TemplateVersion);
        Assert.Equal(c.Version, item.TemplateSnapshot!.TemplateVersion);
        Assert.Equal(Keys(c.Type.Transitions), Keys(item.TemplateSnapshot.Transitions));
        Assert.Equal("queried", item.StateId);
        Assert.Equal("bob-1", item.AssignedToId);
        await persistence.Received(1).ReplaceAsync(item, ct);
    }

    [Theory]
    [MemberData(nameof(TypeIds))]
    public async Task ApplyAsync_skips_an_item_already_on_the_live_rules_and_is_idempotent(string typeId)
    {
        var ct = TestContext.Current.CancellationToken;
        var c = For(typeId);
        var current = Item(typeId, WorkItemTemplateSnapshot.Capture(c.Type));
        var persistence = PersistenceReturning(current, ct);

        await c.Migration.ApplyAsync(persistence, ct);

        await persistence.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, ct);
    }

    /// <summary>
    /// A snapshot already past the target version keeps its own version: the
    /// migration adds what it lacks but never takes its label back.
    /// </summary>
    [Theory]
    [MemberData(nameof(TypeIds))]
    public async Task ApplyAsync_keeps_the_version_of_a_snapshot_already_past_the_target(string typeId)
    {
        var ct = TestContext.Current.CancellationToken;
        var c = For(typeId);
        var later = $"v{int.Parse(c.Version[1..], System.Globalization.CultureInfo.InvariantCulture) + 1}";
        var pre = PreRa884(c);
        var item = Item(
            typeId,
            new WorkItemTemplateSnapshot
            {
                TemplateVersion = later,
                States = pre.States,
                Transitions = pre.Transitions,
            }
        );
        var persistence = PersistenceReturning(item, ct);

        await c.Migration.ApplyAsync(persistence, ct);

        Assert.Equal(later, item.TemplateVersion);
        Assert.Equal(later, item.TemplateSnapshot!.TemplateVersion);
        Assert.Equal(Keys(c.Type.Transitions), Keys(item.TemplateSnapshot.Transitions));
        await persistence.Received(1).ReplaceAsync(item, ct);
    }

    /// <summary>
    /// Every earlier snapshot migration of the type leaves a live snapshot
    /// alone, so none of them takes it back to an older version.
    /// </summary>
    [Theory]
    [MemberData(nameof(TypeIds))]
    public async Task No_registered_migration_changes_a_snapshot_on_the_live_rules(string typeId)
    {
        var ct = TestContext.Current.CancellationToken;
        var c = For(typeId);
        var current = Item(typeId, WorkItemTemplateSnapshot.Capture(c.Type));
        var persistence = PersistenceReturning(current, ct);

        foreach (var migration in RegisteredSnapshotMigrations(typeId))
        {
            await migration.ApplyAsync(persistence, ct);
        }

        await persistence.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, ct);
        Assert.Equal(c.Version, current.TemplateVersion);
    }

    [Theory]
    [MemberData(nameof(TypeIds))]
    public void The_module_registers_it_after_its_other_snapshot_migrations(string typeId)
    {
        var migrations = RegisteredSnapshotMigrations(typeId).ToList();

        Assert.IsType(For(typeId).Migration.GetType(), migrations[^1]);
    }

    private static IEnumerable<IWorkItemMigration> RegisteredSnapshotMigrations(string typeId)
    {
        IWorkItemModule module = typeId switch
        {
            ReAccreditationType.Id => new ReAccreditationModule(),
            AddOverseasSiteType.Id => new AddOverseasSiteModule(),
            AddNewOverseasSiteType.Id => new AddNewOverseasSiteModule(),
            UpdateOverseasSiteType.Id => new UpdateOverseasSiteModule(),
            WithdrawOverseasSiteType.Id => new WithdrawOverseasSiteModule(),
            TonnageBandUpgradeType.Id => new TonnageBandUpgradeModule(),
            _ => throw new ArgumentOutOfRangeException(nameof(typeId)),
        };
        var services = new ServiceCollection();
        services.AddLogging();
        module.RegisterServices(services, new ConfigurationBuilder().Build());
        var types = services
            .Where(d => d.ServiceType == typeof(IWorkItemMigration) && d.ImplementationType is not null)
            .Select(d => d.ImplementationType!)
            .Where(t => t.IsAssignableTo(typeof(WorkItemSnapshotMigrationBase)))
            .ToList();
        var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        return types.Select(t => (IWorkItemMigration)ActivatorUtilities.CreateInstance(provider, t));
    }
}
