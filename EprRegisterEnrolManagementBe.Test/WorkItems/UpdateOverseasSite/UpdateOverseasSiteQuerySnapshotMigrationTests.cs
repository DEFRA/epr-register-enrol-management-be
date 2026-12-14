using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-856: v1 ORS update snapshots are brought onto the v2 rules: the query, resume and continue-review transitions
/// present and non-invocable, so a live update is queried and answered only through the bespoke endpoints.
/// </summary>
public sealed class UpdateOverseasSiteQuerySnapshotMigrationTests
{
    private static bool IsBespoke(WorkItemTransition t) =>
        t.ActionId.StartsWith("query-during-", StringComparison.Ordinal)
        || t.ActionId.StartsWith("resume-during-", StringComparison.Ordinal)
        || t.ActionId.StartsWith("continue-review-during-", StringComparison.Ordinal);

    private static WorkItem BuildItem(WorkItemTemplateSnapshot snapshot) =>
        new()
        {
            TypeId = UpdateOverseasSiteType.Id,
            StateId = "submitted",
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

    private static UpdateOverseasSiteQuerySnapshotMigration BuildSut() =>
        new(NullLogger<UpdateOverseasSiteQuerySnapshotMigration>.Instance);

    /// <summary>A v1 snapshot as an update was saved before the query: every query transition caller-invocable.</summary>
    private static WorkItemTemplateSnapshot Invocable() =>
        new()
        {
            TemplateVersion = "v1",
            States = StandardWorkflow.Definition.States,
            Transitions = StandardWorkflow
                .Definition.Transitions.Select(t => IsBespoke(t) ? t with { CallerInvocable = true } : t)
                .ToList(),
        };

    [Fact]
    public async Task ApplyAsync_brings_a_v1_snapshot_onto_the_v2_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = BuildItem(Invocable());
        var persistence = PersistenceReturning(item, ct);

        await BuildSut().ApplyAsync(persistence, ct);

        var snapshot = item.TemplateSnapshot!;
        Assert.Equal("v2", snapshot.TemplateVersion);
        Assert.Equal("v2", item.TemplateVersion);
        Assert.Equal(13, snapshot.Transitions.Count(IsBespoke));
        Assert.All(snapshot.Transitions.Where(IsBespoke), t => Assert.False(t.CallerInvocable));
        // Exactly the live v2 rules.
        Assert.Equal(new UpdateOverseasSiteType().Transitions, snapshot.Transitions);

        // Only the snapshot and version move.
        Assert.Equal("submitted", item.StateId);
        Assert.Equal("bob-1", item.AssignedToId);
        await persistence.Received(1).ReplaceAsync(item, ct);
    }

    [Fact]
    public async Task ApplyAsync_adds_a_declaration_the_snapshot_lacks()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = Invocable();
        var snapshot = new WorkItemTemplateSnapshot
        {
            TemplateVersion = full.TemplateVersion,
            States = full.States,
            Transitions = full.Transitions.Where(t => t.ActionId != "resume-during-decision").ToList(),
        };
        var item = BuildItem(snapshot);
        var persistence = PersistenceReturning(item, ct);

        await BuildSut().ApplyAsync(persistence, ct);

        var resume = Assert.Single(item.TemplateSnapshot!.Transitions, t => t.ActionId == "resume-during-decision");
        Assert.Equal(("queried", "updated", false), (resume.FromStateId, resume.ToStateId, resume.CallerInvocable));
    }

    [Fact]
    public async Task ApplyAsync_skips_an_item_already_on_the_v2_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = BuildItem(WorkItemTemplateSnapshot.Capture(new UpdateOverseasSiteType()));
        var persistence = PersistenceReturning(item, ct);

        await BuildSut().ApplyAsync(persistence, ct);

        await persistence.DidNotReceiveWithAnyArgs().GetByIdAsync(default, ct);
        await persistence.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, ct);
    }

    [Fact]
    public async Task ApplyAsync_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = BuildItem(Invocable());
        var persistence = PersistenceReturning(item, ct);

        await BuildSut().ApplyAsync(persistence, ct);
        await BuildSut().ApplyAsync(persistence, ct);

        await persistence.Received(1).ReplaceAsync(item, ct);
    }

    [Fact]
    public async Task ApplyAsync_skips_an_item_another_instance_migrated_concurrently()
    {
        var ct = TestContext.Current.CancellationToken;
        var item = BuildItem(Invocable());
        var persistence = PersistenceReturning(item, ct);
        persistence.ReplaceAsync(item, ct).ThrowsAsync(new WorkItemConcurrencyException(item.Id, 0));

        await BuildSut().ApplyAsync(persistence, ct);

        await persistence.Received(1).ReplaceAsync(item, ct);
    }

    [Fact]
    public void It_is_registered_by_the_module()
    {
        var services = new ServiceCollection();
        new UpdateOverseasSiteModule().RegisterServices(services, new ConfigurationBuilder().Build());

        Assert.Contains(
            services,
            d => d.ServiceType == typeof(IWorkItemMigration)
                && d.ImplementationType == typeof(UpdateOverseasSiteQuerySnapshotMigration)
        );
    }
}
