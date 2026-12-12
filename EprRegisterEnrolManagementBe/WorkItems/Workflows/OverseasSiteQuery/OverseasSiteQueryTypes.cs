namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

/// <summary>A work item type a module has opted in to the shared ORS query (<see cref="OverseasSiteQueryServiceCollectionExtensions.AddOverseasSiteQuery"/>).</summary>
/// <param name="TypeId">The work item type id.</param>
/// <param name="StoresResponseSeparately">
/// RA-856: the type's query response is kept beside the submitted values (on <c>latestQueryResponse</c>) rather than
/// written over them, so the caseworker sees what was proposed and what the response changed.
/// </param>
internal sealed record OverseasSiteQueryType(string TypeId, bool StoresResponseSeparately = false);

/// <summary>
/// RA-667: the ORS case types a regulator can query and the operator can answer, with RA-698's rules: an add-ORS
/// and, RA-667, a new ORS (approved or registered); RA-856 adds an ORS update (approved or registered). Each module opts its own type in, so the query, resume,
/// continue-review and push services take any of them without naming them.
/// </summary>
internal sealed class OverseasSiteQueryTypes(IEnumerable<OverseasSiteQueryType> types)
{
    private readonly IReadOnlyList<OverseasSiteQueryType> _types = types.ToList();
    private readonly IReadOnlyList<string> _ids = types.Select(t => t.TypeId).ToList();

    /// <summary>Whether a work item of <paramref name="typeId"/> can be queried and answered.</summary>
    public bool IsQueryable(string? typeId) =>
        typeId is not null && _ids.Contains(typeId, StringComparer.OrdinalIgnoreCase);

    /// <summary>RA-856: whether <paramref name="typeId"/>'s response is stored beside, not over, the submitted values.</summary>
    public bool StoresResponseSeparately(string? typeId) =>
        _types.Any(t => t.StoresResponseSeparately && string.Equals(t.TypeId, typeId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The failure message for an item of another type.</summary>
    public string NotQueryableMessage(Guid workItemId, string typeId) =>
        $"Work item {workItemId} is of type '{typeId}', not {string.Join(" or ", _ids.Select(id => $"'{id}'"))}.";
}
