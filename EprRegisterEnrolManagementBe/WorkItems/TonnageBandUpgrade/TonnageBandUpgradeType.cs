using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-497/RA-499/RA-838: the case type for an operator's request to move an
/// approved accreditation to a higher tonnage band during the year. It is an
/// in-year change (<see cref="WorkItemCategories.InYearChange"/>) with the
/// code <c>TON</c>, so its work items take <c>IYC-TON-{yyyy}-{sequence}</c>
/// references from a series of their own. A request concerns the
/// accreditation, not a site, so it is not split per site: one request is one
/// work item with its own <c>SUB-{yyyy}-{sequence}</c> submission reference.
/// It is charged (the band fee difference plus the admin fee), so it needs the
/// operator's payment reference. It follows the same workflow rules as the ORS
/// types (<see cref="StandardWorkflow.WithdrawNotCallerInvocable"/>) under its
/// own workflow id, and is never queried.
/// <para>
/// The framework's submit path checks no payload for a type that is not split
/// per site, so this type checks its own (<see cref="ValidateSubmissionPayload"/>):
/// its <see cref="RequiredSubmissionFields"/>, a 4-digit <c>accreditationYear</c>, a
/// whole <c>chargePence</c> of 0 or more, and <c>tonnageBand</c> naming two
/// PlannedTonnageBand values (as the operator backend's enum) with
/// <c>toBand</c> higher than <c>fromBand</c>.
/// </para>
/// </summary>
internal sealed class TonnageBandUpgradeType : IWorkItemType
{
    /// <summary>The type id; management-fe's <c>tonnage-band-upgrade</c> filter maps to it.</summary>
    public const string Id = "upgrade-tonnage-band";

    /// <summary>The in-year change code: its references are <c>IYC-TON-{yyyy}-{sequence}</c>.</summary>
    public const string Code = "TON";

    /// <summary>The payload object holding the bands.</summary>
    public const string TonnageBandField = "tonnageBand";

    public const string FromBandField = "fromBand";
    public const string ToBandField = "toBand";

    /// <summary>The request's charge, in pence, at the top level of the payload (there is no site).</summary>
    public const string ChargePenceField = "chargePence";

    /// <summary><c>errorCode</c> for a <see cref="TonnageBandField"/> that is missing, unknown or not an upgrade.</summary>
    public const string InvalidTonnageBandErrorCode = "invalid-tonnage-band";

    /// <summary>
    /// The operator backend's PlannedTonnageBand names, lowest first, so a
    /// band's index is its rank.
    /// </summary>
    private static readonly string[] s_bands = ["UpTo500", "UpTo5000", "UpTo10000", "Over10000"];

    public static IReadOnlyList<string> Bands => s_bands;

    private static readonly WorkItemWorkflow s_workflow = StandardWorkflow.WithdrawNotCallerInvocable(
        "standard-upgrade-tonnage-band"
    );

    public string TypeId => Id;

    // Kept in step with management-fe's upgrade-tonnage-band/module.js.
    public string DisplayName => "Upgrade tonnage";

    /// <summary>
    /// RA-884: v2 declares the Standard workflow's duly make whilst queried and query close for a
    /// determination. A tonnage band upgrade cannot be queried, so neither is reachable; the bump keeps the
    /// version in step with the rules, and
    /// <see cref="TonnageBandUpgradeQueryDeterminationSnapshotMigration"/> brings v1 snapshots onto them.
    /// </summary>
    public string TemplateVersion => "v2";

    public string? Category => WorkItemCategories.InYearChange;

    public string? InYearChangeCode => Code;

    /// <summary>
    /// The charged fields, plus the ones a request with no site cannot do
    /// without: <c>nation</c> (routing), <c>accreditationApplicationId</c>
    /// (the Accreditation summary tab) and <c>accreditationReference</c> (the
    /// case header).
    /// </summary>
    private static readonly IReadOnlyCollection<string> s_requiredSubmissionFields =
    [
        .. SubmissionPayload.ChargedRequiredFields,
        "nation",
        "accreditationApplicationId",
        "accreditationReference",
    ];

    public IReadOnlyCollection<string> RequiredSubmissionFields => s_requiredSubmissionFields;

    public WorkItemWorkflow Workflow => s_workflow;
    public WorkItemState InitialState => Workflow.InitialState;
    public IReadOnlyCollection<WorkItemState> States => Workflow.States;
    public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;

    /// <summary>The request's charge, or <c>null</c> when it carries no whole, non-negative one.</summary>
    public static int? ReadChargePence(BsonDocument? payload) =>
        payload is not null
        && payload.TryGetValue(ChargePenceField, out var charge)
        && BsonWholeNumber.TryGet(charge, 0, int.MaxValue, out var pence)
            ? pence
            : null;

    public SubmissionPayloadError? ValidateSubmissionPayload(BsonDocument payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (SubmissionPayload.ValidateRequestFields(payload, RequiredSubmissionFields) is { } error)
        {
            return new SubmissionPayloadError(error);
        }

        if (ReadChargePence(payload) is null)
        {
            return new SubmissionPayloadError($"payload.{ChargePenceField} must be a whole number of pence, 0 or more.");
        }

        if (!payload.TryGetValue(TonnageBandField, out var bandValue) || !bandValue.IsBsonDocument)
        {
            return BandError($"payload.{TonnageBandField} must be an object with {FromBandField} and {ToBandField}.");
        }

        var band = bandValue.AsBsonDocument;
        var from = Rank(band, FromBandField);
        if (from < 0)
        {
            return UnknownBand(FromBandField);
        }

        var to = Rank(band, ToBandField);
        if (to < 0)
        {
            return UnknownBand(ToBandField);
        }

        return to > from ? null : BandError($"payload.{TonnageBandField}.{ToBandField} must be higher than {FromBandField}.");
    }

    private static int Rank(BsonDocument band, string field) =>
        band.TryGetValue(field, out var value) && value.IsString
            ? Array.IndexOf(s_bands, value.AsString)
            : -1;

    private static SubmissionPayloadError UnknownBand(string field) =>
        BandError($"payload.{TonnageBandField}.{field} must be one of {string.Join(", ", Bands)}.");

    private static SubmissionPayloadError BandError(string message) => new(message, InvalidTonnageBandErrorCode);
}
