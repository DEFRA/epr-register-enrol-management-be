using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// Persistence for <see cref="WorkItem"/>s. Owned by the framework so every
/// type shares a single envelope/index strategy; modules read/write their own
/// payload shape on top of it.
/// </summary>
public interface IWorkItemPersistence
{
    Task CreateAsync(WorkItem workItem, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="CreateAsync(WorkItem, CancellationToken)"/>, but inserts
    /// in the caller's <paramref name="session"/> (RA-739), so the work item
    /// exists only if the caller's transaction commits.
    /// </summary>
    Task CreateAsync(
        IClientSessionHandle session,
        WorkItem workItem,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Insert <paramref name="workItem"/> only if no document with the
    /// same <see cref="WorkItem.Id"/> exists. Returns <c>true</c> when
    /// the document was inserted and <c>false</c> when an item with
    /// that id already existed (the on-disk document is left
    /// untouched). The check is atomic — it relies on the unique
    /// <c>_id</c> index, so two callers racing with the same id
    /// produce exactly one insert and one <c>false</c> regardless of
    /// timing (epr-33c).
    /// </summary>
    Task<bool> CreateIfAbsentAsync(
        WorkItem workItem,
        CancellationToken cancellationToken = default
    );

    Task<WorkItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Return a single page of work items matching <paramref name="query"/>,
    /// most-recently-submitted first, together with the total number of
    /// matches across every page.
    ///
    /// The per-item <see cref="WorkItem.Notes"/> and
    /// <see cref="WorkItem.AuditLog"/> collections are excluded server-side
    /// (epr-4pf). The returned <see cref="WorkItem"/> instances therefore
    /// carry empty <c>Notes</c> / <c>AuditLog</c> lists regardless of
    /// what is on disk; callers that need the full timeline must
    /// <see cref="GetByIdAsync"/> the item individually. This keeps the
    /// list path's bandwidth bounded by the document envelope rather
    /// than by accumulated assessor activity.
    /// </summary>
    Task<WorkItemPage> QueryAsync(
        WorkItemQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persist updates made by the engine (state transitions, assignment, notes).
    /// Implementations replace the document in its entirety so callers can
    /// mutate any field on the supplied <see cref="WorkItem"/> before saving.
    /// </summary>
    Task ReplaceAsync(WorkItem workItem, CancellationToken cancellationToken = default);

    /// <summary>
    /// Set a single named field inside <see cref="WorkItem.Payload"/>, leaving
    /// every other field of the document byte-for-byte untouched. Returns
    /// <c>true</c> when a document was matched, <c>false</c> when no work item
    /// with that id exists.
    ///
    /// <para>
    /// Prefer this over load → mutate → <see cref="ReplaceAsync"/> whenever a
    /// module needs to stamp one payload field. A full replace round-trips the
    /// payload through the module's typed model, which MATERIALISES modelled-
    /// but-absent fields as explicit nulls. That is not cosmetic: the
    /// <c>payload.accreditationId</c> index is unique + <em>sparse</em>, and a
    /// sparse index excludes only documents where the field is ABSENT — so
    /// writing an explicit null pulls the document into the index and the
    /// second such write anywhere in the collection fails with a duplicate-key
    /// error (RA-291). A targeted <c>$set</c> cannot resurrect that class of
    /// bug for any modelled-but-absent field, now or in future.
    /// </para>
    ///
    /// <para>
    /// Deliberately does NOT participate in the <see cref="WorkItem.Version"/>
    /// optimistic-concurrency protocol and does not touch
    /// <see cref="WorkItem.LastModifiedAt"/>: it is a single-field write that
    /// cannot clobber a concurrent writer's changes to any other field, so
    /// taking part in the version dance would only manufacture spurious
    /// conflicts. Callers that need the version bumped should follow up with
    /// a normal engine operation.
    /// </para>
    /// </summary>
    Task<bool> SetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically replace <c>payload.{fieldName}</c> with
    /// <paramref name="newValue"/> AND append <paramref name="auditEntry"/>,
    /// but only while the field still holds <paramref name="expectedValue"/>.
    /// Returns <c>true</c> when the document was updated and <c>false</c>
    /// when no work item with that id still holds the expected value (it
    /// was never there, or something else changed it first) — in which
    /// case nothing at all is written, so the audit entry can never
    /// describe a change that did not happen.
    ///
    /// <para>
    /// Unlike <see cref="SetPayloadFieldAsync"/> this DOES bump
    /// <see cref="WorkItem.Version"/>: it appends to the audit log, and a
    /// concurrent load → mutate → <see cref="ReplaceAsync"/> holding the old
    /// version would otherwise silently overwrite both the corrected field
    /// and the new entry. With the bump that writer gets a
    /// <see cref="WorkItemConcurrencyException"/> and retries on fresh data.
    /// <see cref="WorkItem.StateId"/> and <see cref="WorkItem.LastModifiedAt"/>
    /// are left untouched: a correction is not a workflow event.
    /// </para>
    /// </summary>
    Task<bool> CorrectPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-867: atomically set each of <paramref name="payloadPaths"/> (dotted paths under
    /// <c>payload.</c>, such as <c>payload.overseasSites.sites.2.orsId</c>) AND append
    /// <paramref name="auditEntry"/>, but only while the work item is still at
    /// <paramref name="expectedVersion"/> and every one of <paramref name="expectedValues"/> still
    /// holds its value. Returns <c>false</c>, writing nothing, when either has changed.
    ///
    /// <para>
    /// The site-level form of <see cref="CorrectPayloadFieldAsync"/>. The version alone is not
    /// enough: <see cref="SetPayloadFieldAsync"/> replaces payload fields without bumping it, so an
    /// array index is only safe while the caller also checks what it read there (the site's id and
    /// its old value). Bumps <see cref="WorkItem.Version"/>; leaves <see cref="WorkItem.StateId"/>
    /// and <see cref="WorkItem.LastModifiedAt"/> untouched, as a correction is not a workflow event.
    /// </para>
    /// </summary>
    Task<bool> CorrectPayloadPathsAsync(
        Guid workItemId,
        int expectedVersion,
        IReadOnlyDictionary<string, BsonValue> expectedValues,
        IReadOnlyDictionary<string, BsonValue> payloadPaths,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-867: record on the work item that the ORS ID correction <paramref name="requestId"/> was put back, only
    /// while it is still at <paramref name="expectedVersion"/>, and bump its version. Returns <c>false</c>, writing
    /// nothing, when the version has moved. Because the bump fails any correction that read the work item earlier,
    /// that correction re-reads it, finds the request id and does not apply. Leaves everything else untouched.
    /// </summary>
    Task<bool> MarkOrsIdRequestReversedAsync(
        Guid workItemId,
        int expectedVersion,
        string requestId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Every work item of <paramref name="typeId"/> (archived included) whose
    /// <c>payload.{fieldName}</c> equals <paramref name="value"/>, returned in
    /// full (notes and audit log included).
    ///
    /// <para>
    /// RA-764: lets a one-off correction locate its targets by an exact
    /// identity (the registration number). RA-785's config-driven
    /// <c>ReAccreditationAccreditationNumberCorrectionMigration</c> finds the
    /// work item holding an accreditation number with it. For data corrections
    /// only; do not use it elsewhere.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<WorkItem>> FindByPayloadFieldAsync(
        string typeId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically replace <c>payload.{fieldName}</c> with
    /// <paramref name="newValue"/>, but only while it still holds
    /// <paramref name="expectedValue"/>. Returns <c>true</c> when the document
    /// was updated and <c>false</c> when no work item with that id still holds
    /// the expected value, in which case nothing is written.
    ///
    /// <para>
    /// RA-764: a data correction, not a workflow event. It appends NO audit
    /// entry and leaves <see cref="WorkItem.StateId"/> and
    /// <see cref="WorkItem.LastModifiedAt"/> untouched. It DOES bump
    /// <see cref="WorkItem.Version"/>, so a concurrent load, mutate,
    /// <see cref="ReplaceAsync"/> holding the old version gets a
    /// <see cref="WorkItemConcurrencyException"/> and retries on fresh data
    /// instead of silently writing the old value back.
    /// </para>
    ///
    /// <para>
    /// <strong>Bypasses the audit log deliberately</strong>: RA-764 requires the
    /// rename to leave Application history untouched. Temporary: it exists only
    /// for <c>ReAccreditationOrganisationNameCorrectionMigration</c> (RA-764) and
    /// <c>ReAccreditationOrganisationAddressCorrectionMigration</c> (RA-883), and
    /// is removed only once both are gone. It must not be used anywhere else;
    /// every other payload change goes through the engine or a module service,
    /// which audit it.
    /// </para>
    /// </summary>
    Task<bool> CompareAndSetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The work item of <paramref name="typeId"/> whose
    /// <c>payload.{payloadField}</c> equals <paramref name="value"/>, or
    /// <c>null</c> if none exists. Backs the idempotent-submit check in
    /// <see cref="WorkItemService.SubmitAsync"/>. A caller that retries after a
    /// client-side timeout must be handed back the work item created by the
    /// first attempt rather than creating a duplicate. The submission keys are
    /// <c>operatorApplicationId</c> (RA-311/MBE-3, applications) and
    /// <c>operatorRequestId</c> (RA-492, in-year change requests); both have a
    /// unique index (see <see cref="WorkItemPersistence.DefineIndexes"/>).
    /// </summary>
    Task<WorkItem?> FindBySubmissionKeyAsync(
        string typeId,
        string payloadField,
        string value,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// RA-495: every work item created from the submission whose
    /// <c>payload.submissionReference</c> is <paramref name="submissionReference"/>
    /// (one per site, see <see cref="IWorkItemType.SplitsSubmissionPerSite"/>),
    /// archived included, ordered by <c>payload.applicationReference</c>.
    /// Backs the Related change requests tab (RA-770).
    /// </summary>
    Task<IReadOnlyList<WorkItem>> FindBySubmissionReferenceAsync(
        string submissionReference,
        CancellationToken cancellationToken = default
    );
}

public sealed class WorkItemPersistence
    : MongoService<WorkItem>,
        IWorkItemPersistence,
        IWorkItemFixtureStore
{
    // Computed once: state id → workflow rank (RA-324), used by the Status sort.
    private readonly IReadOnlyDictionary<string, int> _statusRank;

    // RA-739: resolves a query's categories to typeIds (df7.16).
    private readonly IWorkItemRegistry _registry;

    public WorkItemPersistence(
        IMongoDbClientFactory connectionFactory,
        ILoggerFactory loggerFactory,
        IWorkItemRegistry registry
    )
        : base(connectionFactory, "workItems", loggerFactory)
    {
        _registry = registry;
        _statusRank = WorkItemSort.StatusRank(registry);
    }

    /// <summary>
    /// Test-only convenience overload that derives the registry from the
    /// shipping module set (currently re-accreditation). Production wiring
    /// always uses the registry-injecting constructor above; this keeps the
    /// many persistence-layer integration tests that predate it from having to
    /// thread a registry through, while still exercising the real Status sort
    /// ordering.
    /// </summary>
    [ExcludeFromCodeCoverage]
    internal WorkItemPersistence(
        IMongoDbClientFactory connectionFactory,
        ILoggerFactory loggerFactory
    )
        : this(
            connectionFactory,
            loggerFactory,
            new WorkItemRegistry([new ReAccreditation.ReAccreditationType()])
        ) { }

    [ExcludeFromCodeCoverage]
    public async Task CreateAsync(WorkItem workItem, CancellationToken cancellationToken = default)
    {
        await Collection.InsertOneAsync(workItem, cancellationToken: cancellationToken);
        Logger.LogInformation(
            "Submitted work item {WorkItemId} of type {WorkItemTypeId} by {SubmittedBy}",
            workItem.Id,
            workItem.TypeId,
            workItem.SubmittedBy ?? "unknown"
        );
    }

    [ExcludeFromCodeCoverage]
    public Task CreateAsync(
        IClientSessionHandle session,
        WorkItem workItem,
        CancellationToken cancellationToken = default
    ) => Collection.InsertOneAsync(session, workItem, cancellationToken: cancellationToken);

    public async Task<bool> CreateIfAbsentAsync(
        WorkItem workItem,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(workItem);

        try
        {
            await Collection.InsertOneAsync(workItem, cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (MongoDuplicateKey.Is(ex))
        {
            // _id already in the collection — another instance won the
            // race or the seeder has already run on this database.
            // Either way the caller treats this as a successful no-op.
            return false;
        }
    }

    [ExcludeFromCodeCoverage]
    public async Task ResetAsync(
        BsonDocument document,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.TryGetValue("_id", out var id))
        {
            throw new ArgumentException("A fixture document must carry an _id.", nameof(document));
        }

        // Untyped view of the same collection: a fixture may hold elements
        // WorkItem no longer declares, and must be stored exactly as built.
        var raw = Collection.Database.GetCollection<BsonDocument>(
            Collection.CollectionNamespace.CollectionName
        );
        await raw.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken
        );

        Logger.LogInformation("Reset test organisation fixture {WorkItemId}", id);
    }

    public async Task<WorkItem?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        return await Collection.Find(w => w.Id == id).FirstOrDefaultAsync(cancellationToken);
    }

    [ExcludeFromCodeCoverage]
    public async Task<WorkItem?> FindBySubmissionKeyAsync(
        string typeId,
        string payloadField,
        string value,
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<WorkItem>.Filter.And(
            Builders<WorkItem>.Filter.Eq(w => w.TypeId, typeId),
            Builders<WorkItem>.Filter.Eq($"payload.{payloadField}", value)
        );

        return await Collection.Find(filter).FirstOrDefaultAsync(cancellationToken);
    }

    [ExcludeFromCodeCoverage]
    public async Task<IReadOnlyList<WorkItem>> FindBySubmissionReferenceAsync(
        string submissionReference,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(submissionReference);

        return await Collection
            .Find(SubmissionReferenceFilter(submissionReference))
            .Sort(Builders<WorkItem>.Sort.Ascending(ApplicationReferencePath))
            .ToListAsync(cancellationToken);
    }

    private const string ApplicationReferencePath = "payload.applicationReference";

    private const string SubmissionReferencePath = "payload." + SubmissionPayload.SubmissionReferenceField;

    // RA-755: where each type keeps its accreditation number. Re-accreditation
    // stamps payload.accreditationId at approval; the overseas reprocessing
    // site change types arrive with payload.accreditationReference from the
    // operator backend's change-request submission.
    internal const string AccreditationIdPath = "payload.accreditationId";
    internal const string AccreditationReferencePath = "payload.accreditationReference";

    // RA-755: where each type keeps its registration number (re-accreditation:
    // registrationNumber; the overseas site change types: registrationReference,
    // both sent by the operator backend) and the ReEx organisation id, which
    // every type keeps in operatorOrganisationId.
    internal const string RegistrationNumberPath = "payload.registrationNumber";
    internal const string RegistrationReferencePath = "payload.registrationReference";
    internal const string OperatorOrganisationIdPath = "payload." + SubmissionPayload.OperatorOrganisationIdField;

    private const string OrganisationNamePath = "payload.organisationName";

    // RA-898: the org number regulators see on cases. The operator backend
    // sends it as a number (Int32), so a $regex never matches it.
    private const string OperatorOrgNumberPath = "payload.operatorOrgNumber";

    /// <summary>
    /// RA-770: the work items of one submission. The <c>$type</c> condition
    /// is what lets MongoDB use the partial index on the submission reference
    /// (its filter is <c>$type: string</c>): a plain equality match does not
    /// imply that filter, so without it the read scans the whole collection.
    /// </summary>
    internal static FilterDefinition<WorkItem> SubmissionReferenceFilter(string submissionReference) =>
        Builders<WorkItem>.Filter.And(
            Builders<WorkItem>.Filter.Eq(SubmissionReferencePath, submissionReference),
            Builders<WorkItem>.Filter.Type(SubmissionReferencePath, BsonType.String)
        );

    [ExcludeFromCodeCoverage]
    public async Task<WorkItemPage> QueryAsync(
        WorkItemQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(query);

        var filter = BuildFilter(query, _registry);

        var totalCount = await Collection.CountDocumentsAsync(
            filter,
            cancellationToken: cancellationToken
        );

        var page = query.NormalisedPage;
        var pageSize = query.NormalisedPageSize;
        var skip = (page - 1) * pageSize;

        var sortStages = WorkItemSort.BuildStages(query.Sort, query.SortDescending, _statusRank);

        // epr-4pf: the list endpoint never renders the per-item Notes /
        // AuditLog collections and they dominate document size on chatty
        // items, so every Find path projects them away.
        var projection = Builders<WorkItem>
            .Projection.Exclude(w => w.Notes)
            .Exclude(w => w.AuditLog);

        List<WorkItem> items;
        if (sortStages is null)
        {
            // Default path (RA-324: unchanged from the original behaviour) —
            // newest submitted first.
            items = await Collection
                .Find(filter)
                .Project<WorkItem>(projection)
                .SortByDescending(w => w.SubmittedAt)
                .Skip(skip)
                .Limit(pageSize)
                .ToListAsync(cancellationToken);
        }
        else if (sortStages.Value.AddFields is null)
        {
            // RA-751: a plain field sort (last-modified) needs no computed
            // field, so it stays on the Find path and can use an index.
            items = await Collection
                .Find(filter)
                .Project<WorkItem>(projection)
                .Sort(new BsonDocumentSortDefinition<WorkItem>(sortStages.Value.Sort))
                .Skip(skip)
                .Limit(pageSize)
                .ToListAsync(cancellationToken);
        }
        else
        {
            // Explicit RA-324 sort (organisation / status / due-date). Status
            // and due-date can't be expressed as a plain field sort, so an
            // aggregation computes the sort key. Two $unset stages: the first
            // drops the fat Notes / AuditLog collections (the same ones the
            // default projection excludes) BEFORE the in-memory $sort so the
            // sort buffers slim documents; the second drops the computed sort
            // scratch fields AFTER the $sort that reads them, so the result
            // still deserialises to WorkItem (which does not ignore extra BSON
            // elements).
            var (addFields, sort) = sortStages.Value;
            var serializer =
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<WorkItem>();
            var matchDoc = filter.Render(
                new RenderArgs<WorkItem>(
                    serializer,
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry
                )
            );

            var stages = new List<BsonDocument>
            {
                new("$match", matchDoc),
                new("$unset", new BsonArray { "notes", "auditLog" }),
            };
            if (addFields is not null)
            {
                stages.Add(new BsonDocument("$addFields", addFields));
            }
            stages.Add(new BsonDocument("$sort", sort));
            stages.Add(new BsonDocument("$unset", new BsonArray(WorkItemSort.ComputedFields)));
            stages.Add(new BsonDocument("$skip", skip));
            stages.Add(new BsonDocument("$limit", pageSize));

            PipelineDefinition<WorkItem, WorkItem> pipeline = stages;
            using var cursor = await Collection.AggregateAsync(
                pipeline,
                cancellationToken: cancellationToken
            );
            items = await cursor.ToListAsync(cancellationToken);
        }

        return new WorkItemPage(items, totalCount, page, pageSize);
    }

    internal static FilterDefinition<WorkItem> BuildFilter(
        WorkItemQuery query,
        IWorkItemRegistry registry
    )
    {
        var builder = Builders<WorkItem>.Filter;
        var clauses = new List<FilterDefinition<WorkItem>>();

        // RA-739: TypeIds plus any category resolved against the registry.
        // A category that resolved to no types still applies, so it matches
        // nothing rather than everything.
        if (query.ResolveTypeIds(registry) is { } typeIds)
        {
            clauses.Add(builder.In(w => w.TypeId, typeIds));
        }

        if (query.StateIds is { Count: > 0 } stateIds)
        {
            clauses.Add(builder.In(w => w.StateId, stateIds));
        }

        if (SearchClause(builder, query.NormalisedSearch) is { } search)
        {
            clauses.Add(search);
        }

        // RA-751: the Admin UI's q / assigned / archived filters.
        clauses.AddRange(SupportSearchClauses(builder, query));

        var orgId = query.NormalisedOrgId;
        if (!string.IsNullOrEmpty(orgId))
        {
            var pattern = ContainsRegex(orgId);
            clauses.Add(builder.Regex(ApplicationReferencePath, pattern));
        }

        var registrationId = query.NormalisedRegistrationId;
        if (!string.IsNullOrEmpty(registrationId))
        {
            var pattern = ContainsRegex(registrationId);
            clauses.Add(builder.Regex("_id", pattern));
        }

        var orgName = query.NormalisedOrgName;
        if (!string.IsNullOrEmpty(orgName))
        {
            // Wrap in quotes for phrase matching: prevents OR word-matching where common
            // words like "Org" in the query accidentally match unrelated items.
            clauses.Add(
                builder.Text($"\"{orgName}\"", new TextSearchOptions { CaseSensitive = false })
            );
        }

        // RA-324 Organisation and RA-863 Application reference text searches.
        // Extracted helpers (S3776) each return null when their box is blank.
        clauses.AddRange(
            new[]
            {
                OrganisationClause(builder, query.NormalisedOrganisation),
                ApplicationReferenceClause(builder, query.NormalisedApplicationReference),
            }.OfType<FilterDefinition<WorkItem>>()
        );

        // RA-324: material filter (multi-select). payload.material stores a
        // single lowercase token (plastic/glass/paper/steel/wood/aluminium/
        // fibre); match each requested value case-insensitively as an exact
        // token (anchored regex) so casing differences never hide a match, and
        // OR multiple selections together.
        if (query.Materials is { Count: > 0 } materials)
        {
            var materialClauses = materials
                .Select(m => CaseInsensitiveExactMatch(builder, "payload.material", m))
                .ToList();
            clauses.Add(
                materialClauses.Count == 1 ? materialClauses[0] : builder.Or(materialClauses)
            );
        }

        // RA-412 (self-review): applicant-type filter. payload.wasteProcessingType
        // has no backend enum, but it is NOT an open value set either — every
        // producer writes exactly "exporter" or "reprocessor"
        // (AccreditationIdGenerator.ResolveOperatorType / ApplicationReferenceGenerator
        // both branch on nothing else), and critically every other reader of
        // this field treats an ABSENT value as "reprocessor" — the documented
        // pre-RA-314 fallback that preserves on-screen behaviour for old data.
        // A naive per-value regex match on the literal stored string (the
        // original version of this clause) does not: Mongo's $regex never
        // matches a missing field, so filtering by Reprocessor would silently
        // exclude every pre-RA-314 item and 9 of the 11 seeded fixtures —
        // disagreeing with what the card label and every ID generator already
        // decide for those same items.
        //
        // So "exporter" is a positive, case-insensitive match on the literal
        // value; "reprocessor" is everything else — $not the exporter match,
        // which Mongo defines to include a missing/differently-typed field,
        // not just a literal "reprocessor" string. Selecting both collapses to
        // no restriction, which is correct: between the two buckets every item
        // matches exactly one.
        if (WasteProcessingTypeClause(builder, query.WasteProcessingTypes) is { } wasteProcessingType)
        {
            clauses.Add(wasteProcessingType);
        }

        if (AssigneeClause(builder, query) is { } assignee)
        {
            clauses.Add(assignee);
        }

        var submittedBy = query.NormalisedSubmittedBy;
        if (submittedBy is not null)
        {
            clauses.Add(builder.Eq(w => w.SubmittedBy, submittedBy));
        }

        if (query.Nations is { Count: > 0 } nations)
        {
            // Filter by payload.nation stored as a string in the BSON document
            // (the Nation enum is serialised as its member name, e.g. "England").
            clauses.Add(builder.In("payload.nation", nations));
        }

        // RA-313: there is deliberately NO terminal-state exclusion here.
        //
        // RA-224 used to hide every terminal state (approved/rejected/withdrawn)
        // from the list unless IncludeArchived was set, so that the worklist
        // showed only in-flight work. That ticket was closed as incorrectly
        // filed and should never have been built: RA-313 AC01 requires a
        // withdrawn application to be visible in the regulator's worklist with
        // its "Withdrawn" status, and the same reasoning applies to the other
        // two terminal states — a regulator looking for a decided application
        // should find it where every other application is.
        //
        // WorkItemQuery.IncludeArchived is retained and still bound from the
        // query string: management-fe continues to send it and the snapshot /
        // backfill migrations pass IncludeArchived: true. It now selects
        // nothing, because nothing is excluded. See epr-kenf for retiring the
        // parameter and its "Show archived items" checkbox — deliberately NOT
        // done here, because the Applications page UI was signed off against a
        // prototype that no story captures.
        //
        // payload.archivedAt is untouched: ArchiveBackgroundService still
        // stamps it after ArchiveAfterDays, and the list still renders it as
        // "Archived: <date>" on the card. It is now purely informational.

        return clauses.Count == 0 ? builder.Empty : builder.And(clauses);
    }

    // Extracted from BuildFilter (S3776: cognitive complexity) - the applicant-type
    // clause, or null when the selection restricts nothing (none, or both buckets).
    private static FilterDefinition<WorkItem>? WasteProcessingTypeClause(
        FilterDefinitionBuilder<WorkItem> builder,
        IReadOnlyCollection<string>? wasteProcessingTypes
    )
    {
        if (wasteProcessingTypes is not { Count: > 0 })
        {
            return null;
        }

        var wantsExporter = wasteProcessingTypes.Any(t =>
            t.Equals("exporter", StringComparison.OrdinalIgnoreCase)
        );
        var wantsReprocessor = wasteProcessingTypes.Any(t =>
            !t.Equals("exporter", StringComparison.OrdinalIgnoreCase)
        );
        if (wantsExporter == wantsReprocessor)
        {
            return null;
        }

        var exporterFilter = CaseInsensitiveExactMatch(
            builder,
            "payload.wasteProcessingType",
            "exporter"
        );
        return wantsExporter ? exporterFilter : builder.Not(exporterFilter);
    }

    // RA-324: the Applications page merges the old separate orgName / orgId
    // inputs into ONE "Organisation name or ID" box. Registration-id is
    // deliberately NOT matched here (dropped from the product per RA-324).
    // RA-898: the name is matched partially, an org ID exactly — see
    // OrganisationMatchClauses. Uses a regex on organisationName rather than the
    // $text index because Mongo forbids OR-ing a $text clause with other
    // conditions; fine at this volume since the list is always pre-filtered
    // by typeId/state. Null when blank.
    private static FilterDefinition<WorkItem>? OrganisationClause(
        FilterDefinitionBuilder<WorkItem> builder,
        string? organisation
    )
    {
        if (string.IsNullOrEmpty(organisation))
        {
            return null;
        }

        return builder.Or(OrganisationMatchClauses(builder, organisation));
    }

    // RA-898: what "this organisation" means to a search box, shared by the
    // Applications page's organisation filter and the Admin UI's q. The name
    // matches case-insensitively as a substring; the ReEx organisation id
    // (payload.operatorOrganisationId) only as a whole, ignoring case; and,
    // when the needle is all digits, the org number only as a whole —
    // whether it was stored as a number (Mongo compares Int32, Int64 and
    // Double by value) or as a string. So 522940 finds org 522940 but 5229
    // does not.
    private static IEnumerable<FilterDefinition<WorkItem>> OrganisationMatchClauses(
        FilterDefinitionBuilder<WorkItem> builder,
        string needle
    )
    {
        yield return builder.Regex(OrganisationNamePath, ContainsRegex(needle));
        yield return builder.Regex(OperatorOrganisationIdPath, WholeValueRegex(needle));

        if (needle.All(char.IsAsciiDigit))
        {
            var forms = new List<BsonValue> { new BsonString(needle) };
            if (long.TryParse(needle, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                forms.Add(new BsonInt64(number));
            }
            yield return builder.In(OperatorOrgNumberPath, forms);
        }
    }

    // RA-863: Case Management's Application reference search. The needle is
    // matched case-insensitively as a substring (escaped, so regex characters
    // are literal) of the application reference OR the submission reference,
    // so a full SUB reference lists every per-site item of a split submission.
    // Unindexed, like the RA-324 organisation search; null when blank.
    private static FilterDefinition<WorkItem>? ApplicationReferenceClause(
        FilterDefinitionBuilder<WorkItem> builder,
        string? applicationReference
    )
    {
        if (applicationReference is null)
        {
            return null;
        }

        var contains = ContainsRegex(applicationReference);
        return builder.Or(
            builder.Regex(ApplicationReferencePath, contains),
            builder.Regex(SubmissionReferencePath, contains)
        );
    }

    // Extracted from BuildFilter (S3776): case-insensitive substring on
    // submitter, plus prefix match on the string-serialised id (which lets a
    // user paste a full or partial id into the search box).
    private static FilterDefinition<WorkItem>? SearchClause(
        FilterDefinitionBuilder<WorkItem> builder,
        string? search
    )
    {
        if (string.IsNullOrEmpty(search))
        {
            return null;
        }

        var pattern = ContainsRegex(search);
        return builder.Or(
            builder.Regex("_id", pattern),
            builder.Regex(nameof(WorkItem.SubmittedBy), pattern)
        );
    }

    // RA-751 (extracted from BuildFilter, S3776): the Admin UI's filters. Each
    // is absent from the result when its parameter was not sent.
    private static IEnumerable<FilterDefinition<WorkItem>> SupportSearchClauses(
        FilterDefinitionBuilder<WorkItem> builder,
        WorkItemQuery query
    )
    {
        if (AdminSearchClause(builder, query.NormalisedQ) is { } adminSearch)
        {
            yield return adminSearch;
        }

        if (query.NormalisedAccreditationNumber is { } accreditationNumber)
        {
            // RA-755: exact and case-sensitive, so each branch is an index
            // equality lookup; an $or with an unindexed branch scans the
            // collection. Both indexes are partial on "is a string", and the
            // planner only uses a partial index when the predicate states
            // that condition itself (an equality on a string does not imply
            // it), so each branch repeats it. It changes nothing about which
            // items match: the value is a string.
            yield return builder.Or(
                StringEquals(builder, AccreditationIdPath, accreditationNumber),
                StringEquals(builder, AccreditationReferencePath, accreditationNumber)
            );
        }

        if (query.NormalisedRegistrationNumber is { } registrationNumber)
        {
            // RA-755: as accreditationNumber, over the registration number fields.
            yield return builder.Or(
                StringEquals(builder, RegistrationNumberPath, registrationNumber),
                StringEquals(builder, RegistrationReferencePath, registrationNumber)
            );
        }

        if (query.NormalisedOperatorOrganisationId is { } operatorOrganisationId)
        {
            // RA-755: as accreditationNumber; every type uses the one field.
            yield return StringEquals(builder, OperatorOrganisationIdPath, operatorOrganisationId);
        }

        if (query.Assigned is { } assigned)
        {
            // Any assignee, or none.
            yield return assigned
                ? builder.Ne(w => w.AssignedToId, null)
                : builder.Eq(w => w.AssignedToId, null);
        }

        if (query.Archived is { } archived)
        {
            // ArchiveBackgroundService stamps payload.archivedAt once a
            // terminal item has aged out; it is never removed.
            yield return builder.Exists(
                $"payload.{ArchiveBackgroundService.ArchivedAtPayloadKey}",
                archived
            );
        }
    }

    // RA-755: an exact match that can use an index partial on "is a string".
    private static FilterDefinition<WorkItem> StringEquals(
        FilterDefinitionBuilder<WorkItem> builder,
        string path,
        string value
    ) => builder.And(builder.Type(path, BsonType.String), builder.Eq(path, value));

    // A case-insensitive "contains" match on a needle taken literally (regex
    // metacharacters escaped, so no injection and no catastrophic pattern).
    private static MongoDB.Bson.BsonRegularExpression ContainsRegex(string needle) =>
        new(System.Text.RegularExpressions.Regex.Escape(needle), "i");

    // RA-898: as ContainsRegex, but anchored so only the whole value matches.
    private static MongoDB.Bson.BsonRegularExpression WholeValueRegex(string needle) =>
        new($"^{System.Text.RegularExpressions.Regex.Escape(needle)}$", "i");

    // RA-751: the Admin UI's free-text search. A case-insensitive substring
    // of any of the identifiers a support user might paste, OR-ed together;
    // RA-898: except the organisation's ids, which match only as a whole, as
    // in the Applications page's organisation filter (OrganisationMatchClauses).
    // Unanchored regexes cannot use an index; the same trade-off as the
    // RA-324 organisation search above, acceptable at this collection's size.
    private static FilterDefinition<WorkItem>? AdminSearchClause(
        FilterDefinitionBuilder<WorkItem> builder,
        string? needle
    )
    {
        if (needle is null)
        {
            return null;
        }

        var contains = ContainsRegex(needle);
        return builder.Or(
            new[]
            {
                builder.Regex("_id", contains),
                builder.Regex(AccreditationIdPath, contains),
                builder.Regex(ApplicationReferencePath, contains),
            }.Concat(OrganisationMatchClauses(builder, needle))
        );
    }

    // Extracted from BuildFilter (S3776: cognitive complexity) - the assignee
    // clause, or null when the query does not filter on assignment.
    private static FilterDefinition<WorkItem>? AssigneeClause(
        FilterDefinitionBuilder<WorkItem> builder,
        WorkItemQuery query
    )
    {
        var assigneeId = query.NormalisedAssigneeId;
        if (assigneeId is not null && query.UnassignedOnly)
        {
            // "Show me my work and anything still up for grabs" — assigned to
            // the user OR unassigned.
            return builder.Or(
                builder.Eq(w => w.AssignedToId, assigneeId),
                builder.Eq(w => w.AssignedToId, null)
            );
        }
        if (assigneeId is not null)
        {
            return builder.Eq(w => w.AssignedToId, assigneeId);
        }
        return query.UnassignedOnly ? builder.Eq(w => w.AssignedToId, null) : null;
    }

    /// <summary>
    /// Case-insensitive exact-token match on a single BSON field: an anchored
    /// regex so casing differences never hide a match without matching
    /// substrings of a longer value. Shared by the <c>Materials</c> and
    /// <c>WasteProcessingTypes</c> filter clauses above, which both need this
    /// exact idiom.
    /// </summary>
    private static FilterDefinition<WorkItem> CaseInsensitiveExactMatch(
        FilterDefinitionBuilder<WorkItem> builder,
        string field,
        string value
    ) =>
        builder.Regex(
            field,
            new MongoDB.Bson.BsonRegularExpression(
                $"^{System.Text.RegularExpressions.Regex.Escape(value)}$",
                "i"
            )
        );

    [ExcludeFromCodeCoverage]
    public async Task ReplaceAsync(WorkItem workItem, CancellationToken cancellationToken = default)
    {
        var expectedVersion = workItem.Version;
        workItem.Version = expectedVersion + 1;

        var result = await Collection.ReplaceOneAsync(
            w => w.Id == workItem.Id && w.Version == expectedVersion,
            workItem,
            cancellationToken: cancellationToken
        );

        if (result.MatchedCount != 1)
        {
            // Roll the in-memory version back so a caller that catches and
            // retries does not double-increment.
            workItem.Version = expectedVersion;
            throw new WorkItemConcurrencyException(workItem.Id, expectedVersion);
        }

        Logger.LogInformation(
            "Updated work item {WorkItemId} of type {WorkItemTypeId} now in state {WorkItemState} (version {Version})",
            workItem.Id,
            workItem.TypeId,
            workItem.StateId,
            workItem.Version
        );
    }

    public async Task<bool> SetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        // A C# null would be written as an explicit BSON null; callers must
        // pass BsonNull.Value deliberately if that is what they mean.
        ArgumentNullException.ThrowIfNull(value);
        EnsureTopLevelPayloadField(fieldName);

        var result = await Collection.UpdateOneAsync(
            Builders<WorkItem>.Filter.Eq(w => w.Id, workItemId),
            Builders<WorkItem>.Update.Set($"payload.{fieldName}", value),
            cancellationToken: cancellationToken
        );

        return result.MatchedCount > 0;
    }

    public async Task<bool> CorrectPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(expectedValue);
        ArgumentNullException.ThrowIfNull(newValue);
        ArgumentNullException.ThrowIfNull(auditEntry);
        EnsureTopLevelPayloadField(fieldName);

        var result = await Collection.UpdateOneAsync(
            Builders<WorkItem>.Filter.And(
                Builders<WorkItem>.Filter.Eq(w => w.Id, workItemId),
                Builders<WorkItem>.Filter.Eq($"payload.{fieldName}", expectedValue)
            ),
            Builders<WorkItem>.Update
                .Set($"payload.{fieldName}", newValue)
                .Push(w => w.AuditLog, auditEntry)
                .Inc(w => w.Version, 1),
            cancellationToken: cancellationToken
        );

        return result.ModifiedCount > 0;
    }

    public async Task<bool> CorrectPayloadPathsAsync(
        Guid workItemId,
        int expectedVersion,
        IReadOnlyDictionary<string, BsonValue> expectedValues,
        IReadOnlyDictionary<string, BsonValue> payloadPaths,
        WorkItemAuditEntry auditEntry,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(expectedValues);
        ArgumentNullException.ThrowIfNull(payloadPaths);
        ArgumentNullException.ThrowIfNull(auditEntry);
        if (payloadPaths.Count == 0)
        {
            throw new ArgumentException("At least one payload path is required.", nameof(payloadPaths));
        }

        var updates = new List<UpdateDefinition<WorkItem>>();
        foreach (var (path, value) in payloadPaths)
        {
            EnsurePayloadPath(path);
            ArgumentNullException.ThrowIfNull(value);
            updates.Add(Builders<WorkItem>.Update.Set(path, value));
        }
        updates.Add(Builders<WorkItem>.Update.Push(w => w.AuditLog, auditEntry));
        updates.Add(Builders<WorkItem>.Update.Inc(w => w.Version, 1));

        var filters = new List<FilterDefinition<WorkItem>>
        {
            Builders<WorkItem>.Filter.Eq(w => w.Id, workItemId),
            Builders<WorkItem>.Filter.Eq(w => w.Version, expectedVersion),
        };
        foreach (var (path, value) in expectedValues)
        {
            EnsurePayloadPath(path);
            ArgumentNullException.ThrowIfNull(value);
            filters.Add(Builders<WorkItem>.Filter.Eq(path, value));
        }

        var result = await Collection.UpdateOneAsync(
            Builders<WorkItem>.Filter.And(filters),
            Builders<WorkItem>.Update.Combine(updates),
            cancellationToken: cancellationToken
        );

        return result.ModifiedCount > 0;
    }

    public async Task<bool> MarkOrsIdRequestReversedAsync(
        Guid workItemId,
        int expectedVersion,
        string requestId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);

        var result = await Collection.UpdateOneAsync(
            Builders<WorkItem>.Filter.And(
                Builders<WorkItem>.Filter.Eq(w => w.Id, workItemId),
                Builders<WorkItem>.Filter.Eq(w => w.Version, expectedVersion)
            ),
            Builders<WorkItem>.Update.AddToSet(w => w.ReversedOrsIdRequests, requestId).Inc(w => w.Version, 1),
            cancellationToken: cancellationToken
        );

        return result.ModifiedCount > 0;
    }

    // RA-867: a dotted path is allowed here, but only inside the payload, and never an
    // update operator or positional operator ($, $[]), which would retarget the write.
    private static void EnsurePayloadPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (
            !path.StartsWith("payload.", StringComparison.Ordinal)
            || path.Contains('$', StringComparison.Ordinal)
            || path.Split('.').Any(string.IsNullOrEmpty)
        )
        {
            throw new ArgumentException(
                "A payload path must be a dotted path under 'payload.' with no operators.",
                nameof(path)
            );
        }
    }

    public async Task<IReadOnlyList<WorkItem>> FindByPayloadFieldAsync(
        string typeId,
        string fieldName,
        BsonValue value,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfNotSinglePayloadField(fieldName);

        var filter = Builders<WorkItem>.Filter.And(
            Builders<WorkItem>.Filter.Eq(w => w.TypeId, typeId),
            Builders<WorkItem>.Filter.Eq($"payload.{fieldName}", value)
        );

        return await Collection.Find(filter).ToListAsync(cancellationToken);
    }

    public async Task<bool> CompareAndSetPayloadFieldAsync(
        Guid workItemId,
        string fieldName,
        BsonValue expectedValue,
        BsonValue newValue,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(expectedValue);
        ArgumentNullException.ThrowIfNull(newValue);
        ThrowIfNotSinglePayloadField(fieldName);

        var result = await Collection.UpdateOneAsync(
            Builders<WorkItem>.Filter.And(
                Builders<WorkItem>.Filter.Eq(w => w.Id, workItemId),
                Builders<WorkItem>.Filter.Eq($"payload.{fieldName}", expectedValue)
            ),
            Builders<WorkItem>.Update
                .Set($"payload.{fieldName}", newValue)
                .Inc(w => w.Version, 1),
            cancellationToken: cancellationToken
        );

        return result.ModifiedCount > 0;
    }

    // The same dotted-path / operator guard as the other payload-field methods,
    // for FindByPayloadFieldAsync and CompareAndSetPayloadFieldAsync. Both
    // came with RA-764. FindByPayloadFieldAsync (and so this guard) stays when
    // they go, because the accreditation number correction uses it;
    // CompareAndSetPayloadFieldAsync goes once RA-764 and RA-883 are both gone.
    private static void ThrowIfNotSinglePayloadField(string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (fieldName.Contains('.', StringComparison.Ordinal) || fieldName.StartsWith('$'))
        {
            throw new ArgumentException(
                "Payload field name must be a single field directly under 'payload'.",
                nameof(fieldName)
            );
        }
    }

    // Guard the dotted-path injection: a caller passing "a.b" or a "$"
    // operator would target a nested document or rewrite a different part
    // of the envelope entirely. The payload-field methods' contract is one
    // field directly under `payload`.
    private static void EnsureTopLevelPayloadField(string fieldName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (fieldName.Contains('.', StringComparison.Ordinal) || fieldName.StartsWith('$'))
        {
            throw new ArgumentException(
                "Payload field name must be a single field directly under 'payload' "
                    + "(no dotted paths, no update operators).",
                nameof(fieldName)
            );
        }
    }

    /// <summary>
    /// RA-739: the RA-492 unique index on <c>payload.operatorRequestId</c>
    /// alone, replaced by the (operatorRequestId, site.siteId) index in
    /// <see cref="DefineIndexes"/>.
    /// </summary>
    internal const string LegacyOperatorRequestIdIndexName = "payload.operatorRequestId_1";

    protected override IReadOnlyCollection<string> ObsoleteIndexNames =>
        [LegacyOperatorRequestIdIndexName];

    [ExcludeFromCodeCoverage]
    protected override List<CreateIndexModel<WorkItem>> DefineIndexes(
        IndexKeysDefinitionBuilder<WorkItem> builder
    )
    {
        var typeAndSubmitted = new CreateIndexModel<WorkItem>(
            builder.Combine(
                builder.Ascending(w => w.TypeId),
                builder.Descending(w => w.SubmittedAt)
            )
        );
        var stateAndSubmitted = new CreateIndexModel<WorkItem>(
            builder.Combine(
                builder.Ascending(w => w.StateId),
                builder.Descending(w => w.SubmittedAt)
            )
        );
        var submittedDescending = new CreateIndexModel<WorkItem>(
            builder.Descending(w => w.SubmittedAt)
        );
        // RA-751: the Admin UI's "most recently updated first" sort
        // (sort=last-modified). Matches WorkItemSort's { lastModifiedAt, _id }
        // sort key, walked forwards or backwards for either direction, so the
        // sort never runs in memory over the whole collection.
        var lastModifiedDescending = new CreateIndexModel<WorkItem>(
            builder.Combine(builder.Descending(w => w.LastModifiedAt), builder.Descending("_id"))
        );
        var assigneeAndSubmitted = new CreateIndexModel<WorkItem>(
            builder.Combine(
                builder.Ascending(w => w.AssignedToId),
                builder.Descending(w => w.SubmittedAt)
            )
        );
        // RA-125: nation-based routing filter; most useful when also
        // filtering by state so both fields appear in the compound key.
        var nationAndState = new CreateIndexModel<WorkItem>(
            builder.Combine(builder.Ascending("payload.nation"), builder.Ascending(w => w.StateId))
        );
        // Search by org name: text index supports word-level case-insensitive $text queries.
        // Only one text index is allowed per collection; scope it to organisationName.
        var orgNameText = new CreateIndexModel<WorkItem>(builder.Text(OrganisationNamePath));
        // Search by org ID / applicationReference: ascending index lets anchored prefix
        // regex queries avoid a full collection scan.
        //
        // RA-219: the backend now owns reference generation, so the index is
        // UNIQUE to enforce one applicationReference per work item and to give
        // the engine a duplicate-key signal to retry on. It is SPARSE so legacy
        // documents that predate server-side generation (and therefore have no
        // payload.applicationReference) are simply not indexed and cannot trip
        // the unique constraint — only documents that actually carry the field
        // are constrained, and every new submission sets it.
        var applicationReference = new CreateIndexModel<WorkItem>(
            builder.Ascending(ApplicationReferencePath),
            new CreateIndexOptions { Unique = true, Sparse = true }
        );
        // RA-311/MBE-3: the operator backend forwards the operator's own
        // "submit application" call and may retry it after a client-side
        // timeout even though the original request already succeeded here
        // (CDP logs show the Registration & Accreditation service frontend aborting at 5s while this round-trip can take
        // up to 100s). Unique + sparse on the same principle as
        // applicationReference above: only documents that actually carry
        // payload.operatorApplicationId are constrained, so items submitted
        // without one (e.g. case-management-created items, legacy items)
        // are unaffected, but two submissions carrying the same operator
        // application id can never both persist — the engine's retry-lookup
        // in WorkItemService.SubmitAsync uses this as its duplicate-key
        // signal to hand back the original work item instead of erroring.
        var operatorApplicationId = new CreateIndexModel<WorkItem>(
            builder.Ascending("payload.operatorApplicationId"),
            new CreateIndexOptions { Unique = true, Sparse = true }
        );
        // RA-492: the in-year change counterpart of operatorApplicationId. The
        // operator backend sends payload.operatorRequestId (its change request
        // id) on every change-request submission, so a retry after a timeout
        // must hand back the original work item and allocate no new IYC
        // number. Unique, so two concurrent submissions of one request can
        // never both persist; the engine treats the collision as a replay.
        // PARTIAL on "is a string" rather than sparse, for the reason given on
        // accreditationId below: a payload round-tripped through a typed model
        // can carry an explicit null, which sparse would still index.
        //
        // RA-739: one add-ORS submission becomes one work item per site, all
        // carrying the same operatorRequestId, so the key is now
        // (operatorRequestId, site.siteId). A work item without a site (the
        // RA-492 single-item shape) indexes site.siteId as null, so it stays
        // unique on operatorRequestId alone. The RA-492 single-field index is
        // dropped through ObsoleteIndexNames.
        var operatorRequestId = new CreateIndexModel<WorkItem>(
            builder.Combine(
                builder.Ascending("payload.operatorRequestId"),
                builder.Ascending("payload.site.siteId")
            ),
            new CreateIndexOptions<WorkItem>
            {
                Unique = true,
                PartialFilterExpression = Builders<WorkItem>.Filter.Type(
                    "payload.operatorRequestId",
                    BsonType.String
                ),
            }
        );
        // epr-r9oy: defined here (not on a dedicated MongoService for
        // payload.accreditationId) because index definitions only take effect
        // when the owning MongoService is constructed, and WorkItemPersistence
        // is resolved by WorkItemMigrationHostedService on every boot — so a
        // definition here reaches every environment on deploy, unlike a lazily
        // constructed singleton nothing resolves during startup would.
        // RA-448 phase 2: originally also read by AccreditationIdLookup.ExistsAsync
        // (the retired local generator's own uniqueness pre-check); that reader
        // is gone now that accreditation numbers come from the backend, which
        // guarantees uniqueness itself via its own atomic counters, but this
        // index stays as a defence-in-depth backstop against two concurrent
        // approvals stamping the same id onto this collection.
        //
        // PARTIAL, not sparse. Sparse excludes only documents where the field is
        // ABSENT; a document carrying an EXPLICIT null is indexed like any other,
        // so the second one collides on the unique constraint. That is not
        // hypothetical: duly making a re-accreditation round-trips the payload
        // through ReAccreditationPayload and merges ToBsonDocument()
        // (ReAccreditationLifecycleStrategy.TryStampPaymentDate), which
        // materialises every modelled-but-absent field as an explicit null,
        // accreditationId among them (it is null until approval). Under Sparse
        // that made the first duly making in a collection succeed and every one
        // after it fail with E11000, which reached the regulator as a 500.
        //
        // "Is a string" excludes explicit nulls and absent fields alike while
        // keeping uniqueness over real ids, so the backstop against two
        // concurrent approvals stamping the same id survives.
        var accreditationId = new CreateIndexModel<WorkItem>(
            builder.Ascending(AccreditationIdPath),
            new CreateIndexOptions<WorkItem>
            {
                Unique = true,
                PartialFilterExpression = Builders<WorkItem>.Filter.Type(
                    AccreditationIdPath,
                    BsonType.String
                ),
            }
        );
        // RA-495: the work items of one per-site submission, read together for
        // the Related change requests tab (RA-770). Not unique (a submission
        // has one work item per site); partial so work items with no
        // submission reference (every type that does not split) are left out.
        var submissionReference = new CreateIndexModel<WorkItem>(
            builder.Ascending(SubmissionReferencePath),
            new CreateIndexOptions<WorkItem>
            {
                PartialFilterExpression = Builders<WorkItem>.Filter.Type(
                    SubmissionReferencePath,
                    BsonType.String
                ),
            }
        );
        // RA-755: the accreditationNumber filter's second branch. Not unique:
        // one accreditation has a work item per overseas site change. Partial
        // on "is a string" like accreditationId above, so re-accreditation
        // items (which have no accreditationReference) and a registration-only
        // change request's explicit null are left out.
        var accreditationReference = StringFieldIndex(AccreditationReferencePath);
        // RA-755: the registrationNumber and operatorOrganisationId filters,
        // likewise non-unique (one registration or organisation has many work
        // items) and partial on "is a string".
        var registrationNumber = StringFieldIndex(RegistrationNumberPath);
        var registrationReference = StringFieldIndex(RegistrationReferencePath);
        var operatorOrganisationId = StringFieldIndex(OperatorOrganisationIdPath);
        return
        [
            typeAndSubmitted,
            stateAndSubmitted,
            submittedDescending,
            lastModifiedDescending,
            assigneeAndSubmitted,
            nationAndState,
            orgNameText,
            applicationReference,
            operatorApplicationId,
            operatorRequestId,
            accreditationId,
            accreditationReference,
            registrationNumber,
            registrationReference,
            operatorOrganisationId,
            submissionReference,
        ];
    }

    // RA-755: a non-unique ascending index on one payload field, partial on
    // "is a string" so items without the field, or with an explicit null, are
    // left out. Served by StringEquals, which states the same condition.
    private static CreateIndexModel<WorkItem> StringFieldIndex(string path) =>
        new(
            Builders<WorkItem>.IndexKeys.Ascending(path),
            new CreateIndexOptions<WorkItem>
            {
                PartialFilterExpression = Builders<WorkItem>.Filter.Type(path, BsonType.String),
            }
        );
}

/// <summary>
/// Conversions between API-facing <see cref="JsonElement"/> payloads and the
/// <see cref="BsonDocument"/> form persisted in MongoDB. Lifted to a static
/// helper so endpoints, tests and future modules share one implementation.
/// </summary>
public static class WorkItemPayloadConverter
{
    private static readonly BsonDocument s_emptyDocument = new();

    /// <summary>
    /// Pinned BSON-to-JSON output mode for every payload we hand to API
    /// consumers. Relaxed extended JSON keeps int/long/double/decimal as
    /// plain JSON numbers and emits dates as <c>{ "$date": "ISO-8601" }</c>,
    /// so frontends see a stable shape regardless of driver version
    /// defaults (epr-b0x).
    /// </summary>
    private static readonly JsonWriterSettings s_jsonWriterSettings = new()
    {
        OutputMode = JsonOutputMode.RelaxedExtendedJson,
    };

    public static BsonDocument ToBson(JsonElement? payload)
    {
        if (
            !payload.HasValue
            || payload.Value.ValueKind == JsonValueKind.Undefined
            || payload.Value.ValueKind == JsonValueKind.Null
        )
        {
            return new BsonDocument();
        }

        if (payload.Value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidWorkItemPayloadException(
                $"Work item payload must be a JSON object, got {payload.Value.ValueKind}."
            );
        }

        var json = payload.Value.GetRawText();
        return BsonDocument.Parse(json);
    }

    public static JsonElement ToJson(BsonDocument? document)
    {
        var bson = document ?? s_emptyDocument;
        var json = bson.ToJson(s_jsonWriterSettings);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

public sealed class InvalidWorkItemPayloadException(string message) : Exception(message);
