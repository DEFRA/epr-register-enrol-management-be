using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// An <see cref="IWorkItemPersistence"/> that forwards every call to
/// <paramref name="inner"/>. Test decorators derive from it and override only
/// the calls they intercept, so a new interface member is added here once
/// rather than to every decorator.
/// </summary>
public abstract class ForwardingWorkItemPersistence(IWorkItemPersistence inner) : IWorkItemPersistence
{
    protected IWorkItemPersistence Inner { get; } = inner;

    public virtual Task CreateAsync(WorkItem workItem, CancellationToken cancellationToken = default) =>
        Inner.CreateAsync(workItem, cancellationToken);

    public virtual Task CreateAsync(
        IClientSessionHandle session,
        WorkItem workItem,
        CancellationToken cancellationToken = default
    ) => Inner.CreateAsync(session, workItem, cancellationToken);

    public virtual Task<bool> CreateIfAbsentAsync(
        WorkItem workItem,
        CancellationToken cancellationToken = default
    ) => Inner.CreateIfAbsentAsync(workItem, cancellationToken);

    public virtual Task<WorkItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Inner.GetByIdAsync(id, cancellationToken);

    public virtual Task<WorkItemPage> QueryAsync(
        WorkItemQuery query,
        CancellationToken cancellationToken = default
    ) => Inner.QueryAsync(query, cancellationToken);

    public virtual Task ReplaceAsync(WorkItem workItem, CancellationToken cancellationToken = default) =>
        Inner.ReplaceAsync(workItem, cancellationToken);

    public virtual Task<bool> SetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    ) => Inner.SetPayloadFieldAsync(workItemId, fieldName, value, cancellationToken);

    public virtual Task<IReadOnlyList<WorkItem>> FindByPayloadFieldAsync(
        string typeId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    ) => Inner.FindByPayloadFieldAsync(typeId, fieldName, value, cancellationToken);

    public virtual Task<bool> CompareAndSetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        CancellationToken cancellationToken = default
    ) => Inner.CompareAndSetPayloadFieldAsync(workItemId, fieldName, expectedValue, newValue, cancellationToken);

    public virtual Task<bool> CorrectPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    ) =>
        Inner.CorrectPayloadFieldAsync(
            workItemId,
            fieldName,
            expectedValue,
            newValue,
            auditEntry,
            cancellationToken
        );

    public virtual Task<bool> CorrectPayloadPathsAsync(
        Guid workItemId,
        int expectedVersion,
        IReadOnlyDictionary<string, BsonValue> expectedValues,
        IReadOnlyDictionary<string, BsonValue> payloadPaths,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    ) =>
        Inner.CorrectPayloadPathsAsync(
            workItemId,
            expectedVersion,
            expectedValues,
            payloadPaths,
            auditEntry,
            cancellationToken
        );

    public virtual Task<bool> MarkOrsIdRequestReversedAsync(
        Guid workItemId,
        int expectedVersion,
        string requestId,
        CancellationToken cancellationToken = default
    ) => Inner.MarkOrsIdRequestReversedAsync(workItemId, expectedVersion, requestId, cancellationToken);

    public virtual Task<WorkItem?> FindBySubmissionKeyAsync(
        string typeId,
        string payloadField,
        string value,
        CancellationToken cancellationToken = default
    ) => Inner.FindBySubmissionKeyAsync(typeId, payloadField, value, cancellationToken);

    public virtual Task<IReadOnlyList<WorkItem>> FindBySubmissionReferenceAsync(
        string submissionReference,
        CancellationToken cancellationToken = default
    ) => Inner.FindBySubmissionReferenceAsync(submissionReference, cancellationToken);
}
