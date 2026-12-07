using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

namespace EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;

/// <summary>
/// RA-667: the ORS case types a regulator can query and the operator can answer, with RA-698's rules: an add-ORS
/// (<see cref="AddOverseasSiteType"/>) and, RA-667, a new ORS (<see cref="AddNewOverseasSiteType"/>, approved or
/// registered). The query, resume, continue-review and push services take any of them.
/// </summary>
internal static class OverseasSiteQueryTypes
{
    public static readonly IReadOnlySet<string> Ids = new HashSet<string>(
        [AddOverseasSiteType.Id, AddNewOverseasSiteType.Id],
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>Whether a work item of <paramref name="typeId"/> can be queried and answered.</summary>
    public static bool IsQueryable(string? typeId) => typeId is not null && Ids.Contains(typeId);

    /// <summary>The failure message for an item of another type.</summary>
    public static string NotQueryableMessage(Guid workItemId, string typeId) =>
        $"Work item {workItemId} is of type '{typeId}', not '{AddOverseasSiteType.Id}' or '{AddNewOverseasSiteType.Id}'.";
}
