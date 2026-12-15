using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

/// <summary>
/// RA-698 review: reports where an add-ORS item sitting in the <c>updated</c>
/// waypoint was queried from (submitted, duly-made, assessment or decision),
/// derived from its own audit history by <see cref="StandardUpdatedOrigin"/>.
/// Without it the item reports <c>updated</c>, so a query raised while the item
/// was being duly made offers "Continue review" (which sends it back to
/// Submitted) and refuses "Duly make". RA-884: a <c>queried</c> item reports where
/// its open query was raised from (<see cref="StandardQueriedOrigin"/>), so Duly make
/// or Make determination can be offered whilst it is open. Abstains in any other
/// state, and when the origin cannot be derived, so the engine falls back to the
/// item's own state.
/// RA-667: one per queryable ORS type (<see cref="OverseasSiteQueryTypes"/>), for the type named.
/// </summary>
internal sealed class AddOverseasSiteOriginStateResolver(string typeId)
    : IWorkItemOriginStateResolver
{
    public string TypeId => typeId;

    public string? ResolveOriginStateId(WorkItem workItem, IWorkItemTemplate template)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(template);

        if (!string.Equals(workItem.TypeId, typeId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(workItem.StateId, StandardQueryActions.QueriedStateId, StringComparison.OrdinalIgnoreCase))
        {
            return StandardQueriedOrigin.ResolveOriginStateId(workItem);
        }

        return string.Equals(workItem.StateId, StandardUpdatedOrigin.StateId, StringComparison.OrdinalIgnoreCase)
            ? StandardUpdatedOrigin.ResolveOriginatingStateId(workItem, template)
            : null;
    }
}
