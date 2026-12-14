using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.IdGenerators;

namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// A persisted work item. The framework owns the envelope (id, type, state,
/// timestamps, submitted-by, payload); modules describe what their payload
/// means via their <see cref="IWorkItemType"/> and operate on it via their
/// own service objects.
///
/// RA-410: ignores extra BSON elements. The task framework's
/// <c>completedTaskIdsByState</c> / <c>taskStatusesByState</c> fields were
/// removed from this model but remain on every document persisted before that
/// change; without this attribute each of those documents would throw a
/// <see cref="System.FormatException"/> on read and take the whole worklist
/// batch down with it. Stale fields are simply ignored and disappear from a
/// document the next time it is written, so no backfill is needed. This also
/// makes a rolling deploy safe in both directions.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class WorkItem
{
    [BsonId(IdGenerator = typeof(GuidGenerator))]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>The <see cref="IWorkItemType.TypeId"/> this item is an instance of.</summary>
    public required string TypeId { get; init; }

    /// <summary>Current <see cref="WorkItemState.Id"/>. Set to the type's initial state on creation.</summary>
    public required string StateId { get; set; }

    /// <summary>
    /// UTC timestamp the work item was first accepted into the system. Has no
    /// default initializer — the engine must always stamp this from the
    /// injected <see cref="TimeProvider"/> at submission so tests with a
    /// <c>FakeTimeProvider</c> are not silently undermined by a wallclock
    /// fallback. An unset value (<see cref="DateTime.MinValue"/>) signals a
    /// construction-site bug.
    /// </summary>
    public DateTime SubmittedAt { get; init; }

    /// <summary>
    /// UTC timestamp of the last engine-driven mutation (state
    /// transition). Equal to <see cref="SubmittedAt"/> for a freshly-submitted
    /// item. Has no default initializer for the same reason as
    /// <see cref="SubmittedAt"/>.
    /// </summary>
    public DateTime LastModifiedAt { get; set; }

    /// <summary>Identifier of the upstream caller that submitted the item (CDP client id).</summary>
    public string? SubmittedBy { get; init; }

    /// <summary>
    /// Identifier of the user the work item is currently assigned to, or
    /// <c>null</c> when no one is assigned. Set via the assignment endpoints
    /// rather than directly by modules so the engine can enforce role-based
    /// rules consistently.
    /// </summary>
    public string? AssignedToId { get; set; }

    /// <summary>
    /// Human-readable name of the assignee (snapshotted at assignment time so
    /// list views do not need a separate user lookup). <c>null</c> when no one
    /// is assigned.
    /// </summary>
    public string? AssignedToName { get; set; }

    /// <summary>UTC timestamp the current assignment was made; <c>null</c> when unassigned.</summary>
    public DateTime? AssignedAt { get; set; }

    /// <summary>Identifier of the user who made the current assignment; <c>null</c> when unassigned.</summary>
    public string? AssignedBy { get; set; }

    /// <summary>
    /// Frozen copy of the type's template (states,
    /// transitions and version) captured at submission time. Used by the
    /// engine in preference to the live <see cref="IWorkItemType"/> so that
    /// the work item — and its audit history — keep rendering as they did at
    /// the time they were assessed, even when the live module's template
    /// changes later. Optional only to support legacy items submitted before
    /// versioning existed.
    /// </summary>
    public WorkItemTemplateSnapshot? TemplateSnapshot { get; set; }

    /// <summary>
    /// Convenience copy of <see cref="WorkItemTemplateSnapshot.TemplateVersion"/>
    /// so it can be queried/indexed without deserialising the whole snapshot.
    /// </summary>
    public string? TemplateVersion { get; set; }

    /// <summary>
    /// Free-form, type-specific payload supplied by the upstream caller. Stored
    /// verbatim so modules can interpret it however they choose. Persisted as a
    /// BSON sub-document; the API converts to/from JSON at the boundary.
    ///
    /// The property has a public setter to satisfy the BSON auto-mapper on
    /// deserialisation. Call-site mutations should go through
    /// <see cref="ReplacePayload"/> so the intent is explicit and
    /// discoverable.
    /// </summary>
    public BsonDocument Payload { get; set; } = new();

    /// <summary>
    /// RA-132: swap the payload for a freshly-built <paramref name="payload"/>
    /// document. Used by module service objects (e.g. the re-accreditation
    /// approval service) that need to rebuild the payload as part of the same
    /// atomic <see cref="IWorkItemPersistence.ReplaceAsync"/> that records
    /// the state transition and audit entries.
    /// </summary>
    internal void ReplacePayload(BsonDocument payload) => Payload = payload;

    /// <summary>
    /// Append-only audit narrative attached to the work item by assessors
    /// (RA-96). Stored in insertion order; projected newest-first by the
    /// engine. Framework-owned so every type behaves identically. The
    /// standalone "add a note" FE feature and task-scoped notes have been
    /// removed; the withdraw and decision-rationale flows are the only
    /// current callers of the underlying add-note API.
    /// </summary>
    public List<WorkItemNote> Notes { get; init; } = new();

    /// <summary>
    /// Append-only system audit log (RA-97). The framework writes one entry
    /// here for every successful state-changing engine call (action
    /// application, assignment / unassignment, note added). Entries are
    /// stored in chronological (insertion) order and projected
    /// reverse-chronologically (newest-first, RA-568) on the wire so a UI
    /// renders the most recent activity at the top of the timeline.
    /// Framework-owned so every work item type inherits the same audit
    /// behaviour without writing any audit code.
    /// </summary>
    public List<WorkItemAuditEntry> AuditLog { get; init; } = new();

    /// <summary>
    /// SLA clock stamped when the operator completes payment (moves the item
    /// into <c>assessment-in-progress</c>). <c>null</c> for items that have
    /// not yet received payment (pre-payment states).
    /// </summary>
    public WorkItemSlaClock? SlaClock { get; set; }

    /// <summary>
    /// Optimistic concurrency token. Incremented by
    /// <see cref="IWorkItemPersistence.ReplaceAsync"/> on every successful
    /// save and used as a filter so two concurrent writers cannot silently
    /// overwrite one another's changes.
    /// </summary>
    public int Version { get; set; }

    /// <summary>
    /// RA-867: the request ids of ORS ID corrections that were put back on this work item. A correction carrying one
    /// of them is not applied, so a slow original cannot land after its own reversal. <c>null</c> until a put-back.
    /// </summary>
    [BsonIgnoreIfNull]
    public List<string>? ReversedOrsIdRequests { get; set; }
}