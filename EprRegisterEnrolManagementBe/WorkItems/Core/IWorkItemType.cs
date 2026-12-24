namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// Declarative description of a work item type. Modules implement this to expose
/// their states and the transitions between them. Implementations should
/// be pure, deterministic and side-effect free; they are queried by the framework
/// to advertise what a type can do, not to perform behaviour. Behaviour belongs in
/// the module's service objects.
///
/// RA-739: this is the single place a case type is configured. It declares the
/// display label (<see cref="DisplayName"/>), <see cref="Category"/>,
/// <see cref="InYearChangeCode"/>, <see cref="SplitsSubmissionPerSite"/> and
/// <see cref="Workflow"/>, so adding a case type that follows an existing
/// workflow is a configuration change.
/// </summary>
public interface IWorkItemType : IWorkItemTemplate
{
    /// <summary>Stable, machine-readable identifier (e.g. "re-accreditation").</summary>
    string TypeId { get; }

    /// <summary>
    /// The case type's display label, shown in UIs and audit logs (e.g.
    /// "Re-accreditation").
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// RA-739: the group this type belongs to (see
    /// <see cref="WorkItemCategories"/>), so the list can filter on every type
    /// in the group without naming each one. In-year change types declare
    /// <see cref="WorkItemCategories.InYearChange"/>. Defaults to <c>null</c>:
    /// the type is its own group (re-accreditation).
    /// </summary>
    string? Category => null;

    /// <summary>
    /// RA-739: whether a submission of this type carries a <c>sites[]</c>
    /// that is split into one work item per site, all sharing the
    /// submission's <c>SUB-{yyyy}-{sequence}</c> reference. Defaults to
    /// <c>false</c> (re-accreditation): one work item per submission, which
    /// still gets a submission reference of its own.
    /// </summary>
    bool SplitsSubmissionPerSite => false;

    /// <summary>
    /// RA-681: the <see cref="SubmissionPayload.SiteSelectedField"/> saved on
    /// a site of this type that was sent without one: <c>true</c> for a type
    /// whose ORS is approved, <c>false</c> (the default) for one whose ORS is
    /// registered. A flag that was sent is kept.
    /// </summary>
    bool DefaultSiteSelected => false;

    /// <summary>
    /// RA-948: the label of a work item of this type whose site is
    /// <see cref="SubmissionPayload.SiteSelectedField"/> (an approved ORS), as
    /// case management labels it (e.g. "New approved ORS"). Defaults to
    /// <see cref="DisplayName"/>: the type's name does not depend on the flag.
    /// </summary>
    string ApprovedDisplayName => DisplayName;

    /// <summary>
    /// RA-948: the label of a work item of this type whose site is not
    /// <see cref="SubmissionPayload.SiteSelectedField"/> (a registered ORS)
    /// (e.g. "New registered ORS"). Defaults to <see cref="DisplayName"/>.
    /// </summary>
    string RegisteredDisplayName => DisplayName;

    /// <summary>
    /// RA-739: the workflow this type follows. A type that follows a shared
    /// workflow returns it here (re-accreditation returns
    /// <c>StandardWorkflow.Definition</c>) and takes <see cref="InitialState"/>,
    /// <see cref="IWorkItemTemplate.States"/> and
    /// <see cref="IWorkItemTemplate.Transitions"/> from it. The default wraps
    /// the type's own states and transitions in a bespoke workflow named after
    /// the type, so a type that declares its state machine directly needs no
    /// change.
    /// </summary>
    WorkItemWorkflow Workflow => new(TypeId, InitialState, States, Transitions);

    /// <summary>The state a newly-ingested work item starts in.</summary>
    WorkItemState InitialState { get; }

    /// <summary>
    /// RA-492: the in-year change type code (for example <c>"ORS"</c>) when
    /// this type is an in-year change. A non-null code gives every submission
    /// an <c>IYC-{code}-{yyyy}-{sequence}</c> <c>applicationReference</c> (see
    /// <see cref="InYearChangeReferenceGenerator"/>). Defaults to <c>null</c>,
    /// which gives the AP format, so existing types need no change. The type
    /// declares its own code, so Core never lists module type ids.
    /// </summary>
    string? InYearChangeCode => null;

    /// <summary>
    /// RA-682: the payload fields a submission of this type must carry (see
    /// <see cref="SubmissionPayload.Validate"/>). Defaults to
    /// <see cref="SubmissionPayload.ChargedRequiredFields"/>, which include
    /// <c>paymentReference</c>, so existing types need no change. A type that
    /// is never charged (the ORS update and the ORS withdrawal) returns
    /// <see cref="SubmissionPayload.UnchargedRequiredFields"/>.
    /// </summary>
    IReadOnlyCollection<string> RequiredSubmissionFields => SubmissionPayload.ChargedRequiredFields;

    /// <summary>
    /// RA-667: the payload fields a submission holding this site of this type
    /// must carry, and so whether the site is charged (it then needs, and its
    /// work item keeps, the <c>paymentReference</c>). Defaults to
    /// <see cref="RequiredSubmissionFields"/>; a type charged for some of its
    /// sites only (a new ORS, when added to the accreditation) decides by the
    /// site.
    /// </summary>
    IReadOnlyCollection<string> RequiredSiteSubmissionFields(MongoDB.Bson.BsonDocument site) =>
        RequiredSubmissionFields;

    /// <summary>
    /// RA-497: why a submission of this type that is not split per site
    /// (<see cref="SplitsSubmissionPerSite"/> false) cannot be accepted, or
    /// <c>null</c> when it can. <see cref="WorkItemService.SubmitAsync"/> runs
    /// it after the replay check and before any reference is allocated, and
    /// refuses a failing payload with a 400. Defaults to <c>null</c>: a type
    /// that declares nothing (re-accreditation) is not checked, as before.
    /// It applies to the non-split submit path only: the split path
    /// (<see cref="SplitsSubmissionPerSite"/> true) never calls it, so a split
    /// type that overrides it is not checked by it. A split type's payload is
    /// checked by <see cref="SubmissionPayload.Validate"/> instead.
    /// </summary>
    SubmissionPayloadError? ValidateSubmissionPayload(MongoDB.Bson.BsonDocument payload) => null;

    /// <summary>
    /// Stable identifier for the current shape of this type's templates and
    /// Bump this whenever a change to <see cref="States"/> or
    /// <see cref="Transitions"/> would render historical work items
    /// inconsistently. Frontends use the same identifier to pick a matching
    /// detail template, so historical items keep their original look.
    /// Defaults to <c>"v1"</c> so types delivered before versioning existed
    /// continue to compile.
    /// </summary>
    string IWorkItemTemplate.TemplateVersion => "v1";

    /// <summary>
    /// Allowed state transitions, exposed as named actions (e.g. "approve",
    /// "reject"). The engine consults this list to decide whether an action
    /// invoked by a caller is permitted given the work item's current state
    /// Defaults to an empty list so types delivered
    /// before the engine existed continue to compile.
    /// </summary>
    IReadOnlyCollection<WorkItemTransition> IWorkItemTemplate.Transitions => Array.Empty<WorkItemTransition>();
}