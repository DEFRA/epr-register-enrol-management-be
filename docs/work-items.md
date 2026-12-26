# Work item framework (backend)

The case management system manages **work items**. Re-accreditation is one
type, but the design must accommodate other types in future without rewrites.
This document describes the framework that makes adding a new work item type
a localised change to a new module.

## Goals

- Each work item type is **self-contained** in its own module.
- The core application provides the framework; modules provide the behaviour.
- **Adding a new type is one folder + one line in `Program.cs`.** No other
  module changes; no core changes beyond the registration call.
- It is obvious from reading a module which **transitions** are allowed for each
  **state** of the work item.

## Building blocks

Defined in `EprRegisterEnrolManagementBe/WorkItems/Core/`:

| Type | Purpose |
| --- | --- |
| `WorkItemState` | Identifier + display name for a state. `IsTerminal` marks completion states (e.g. approved/rejected). |
| `WorkItemTask` | Identifier + display name for a unit of work to be completed in a state. |
| `WorkItemTransition` | A named action (`approve`, `reject`, `withdraw`) that moves a work item from one state to another. `CallerInvocable` (default `true`) decides whether the generic action endpoint may select it by id, or whether it is reachable only through a module's own service resolving it server-side. |
| `IWorkItemType` | The case type configuration (RA-739): `TypeId`, display label (`DisplayName`, and the RA-948 `ApprovedDisplayName` / `RegisteredDisplayName` by the site's `selected` flag), `Category`, `InYearChangeCode`, `SplitsSubmissionPerSite`, `Workflow` and, for a type not split per site, the submission check `ValidateSubmissionPayload`, plus the `InitialState`, `States` and `Transitions` the engine reads (taken from the workflow). Pure & side-effect free. See [Case type configuration](#case-type-configuration-ra-739). |
| `WorkItemWorkflow` | A reusable state machine (RA-739): `Id`, `InitialState`, `States` and `Transitions`. `WorkItemRegistry` rejects, at startup, a type whose `InitialState`, `States` or `Transitions` differ from its `Workflow`'s. Shared definitions live in `WorkItems/Workflows/` (`StandardWorkflow`). |
| `WorkItemCategories` | The category values a type can declare (RA-739): `in-year-change`. |
| `IWorkItemModule` | A module's entry point. Exposes the `Type` and contributes `RegisterServices(services)` and `MapEndpoints(endpoints)`. |
| `IWorkItemOriginStateResolver` | Optional, module-supplied. Lets a type say "this item is in a waypoint and will return to some *other* state" — see [Waypoint origin state](#waypoint-origin-state-ra-410). |
| `IWorkItemRegistry` | DI-resolvable lookup of every registered type. |
| `IWorkItemService` | Framework service object that drives state transitions. Resolves the work item, validates the request against the type, persists the change and writes an audit log. |
| `WorkItem` | The persisted work item envelope: id, type id, state id, submitted-at, last-modified-at, submitted-by (CDP client id), free-form payload. |
| `IWorkItemPersistence` | Framework-owned MongoDB persistence for `WorkItem`s. |
| `WorkItemModuleExtensions` | `AddWorkItemFramework()`, `AddWorkItemModule<T>()`, `MapWorkItemModules()`, `MapWorkItemFrameworkEndpoints()`. |

> The **state engine** validates progressions and handles the
> corresponding HTTP requests.
> Module-specific business logic belongs in module service objects which
> may call (or wrap) `IWorkItemService`.

## Ingestion API

The framework exposes generic, type-agnostic endpoints for accepting,
listing and progressing work items. They live in `WorkItemEndpoints` and
are mounted by `MapWorkItemFrameworkEndpoints()`:

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/work-items` | Submit a new work item. Body: `{ "typeId": "<type>", "payload": { ... } }`. The `typeId` must be registered with the framework; the server stamps the item with the type's `InitialState`, the caller's CDP client id and a server-side timestamp. Returns `201 Created` with `Location: /work-items/{id}`, except a split submission (below), which has no `Location` because it creates one work item per site. |
| `GET` | `/work-items/{id}` | Fetch a single work item by id, projected with the actions the engine will currently allow. |
| `GET` | `/work-items` | List persisted work items (with the same projection), newest first, with filter / search / pagination per RA-93. Query string parameters: `typeId` (repeatable), `stateId` (repeatable), `search` (free-text — matched on id and submitter), `q` (RA-751 Admin UI search — case-insensitive substring of the id, `payload.accreditationId`, `payload.applicationReference` or `payload.organisationName`; RA-898: the organisation ids only as a whole value, as in `organisation`), `organisation` (RA-324 Case Management "Organisation name or ID" search, RA-898 — `payload.organisationName` contains the value, case-insensitively; `payload.operatorOrganisationId` equals the whole value, case-insensitively; and, when the value is all digits, `payload.operatorOrgNumber` equals it, whether stored as a number or a string, so `522940` finds org 522940 but `5229` does not; regex characters matched literally; the first value is used, trimmed, blank means no filter, never a `400`; unindexed), `assigned` (`true`/`false`, RA-751), `archived` (`true` = `payload.archivedAt` set, `false` = not set, RA-751), `accreditationNumber` (RA-755 Admin UI Linked records panel — every work item of one accreditation: `payload.accreditationId` (re-accreditation) or `payload.accreditationReference` (add, update and withdraw overseas site) equal to the value, exactly and case-sensitively after trimming; any type, combined with the other filters; no archive default, so approved and archived items are included unless `archived` is sent; backed by the partial indexes on both fields), `registrationNumber` (RA-755 — every work item of one registration: `payload.registrationNumber` (re-accreditation) or `payload.registrationReference` (add, update and withdraw overseas site) equal to the value; the registration number, not the ReEx registration id; otherwise as `accreditationNumber`), `operatorOrganisationId` (RA-755 — every work item of one organisation: `payload.operatorOrganisationId`, the ReEx organisation id every type carries, equal to the value; otherwise as `accreditationNumber`), `applicationReference` (RA-863 Case Management Application reference search — `payload.applicationReference` or `payload.submissionReference` contains the value, case-insensitively, regex characters matched literally, so a full `SUB-…` reference lists every per-site work item of a split submission; lenient like `organisation`: the first value is used, trimmed, blank means no filter, never a `400`; combined with the other filters; unindexed), `sort` (`organisation`, A→Z by default; `status`, workflow order by default; `due-date`, soonest first by default; `last-modified` (RA-751), most recently updated first by default, ties broken on id in the same direction, backed by the `{ lastModifiedAt: -1, _id: -1 }` index; an absent or blank token keeps the default newest-submitted order, and any other token is a `400` ValidationProblem keyed `sort`, RA-751), `dir` (`asc`/`ascending` or `desc`/`descending`, any case; reverses a sort's default direction; any other non-blank value is a `400` keyed `dir`), `page` (1-based, default 1), `pageSize` (default 20, capped at 100). Returns a paged envelope: `{ items, totalCount, page, pageSize }`. |
| `POST` | `/work-items/{id}/actions/{actionId}` | Invoke a named action declared by the type's transitions. `409` if the work item is in a terminal state; `400` for unknown actions, transitions whose from-state does not match, and transitions declared `CallerInvocable: false`. The `CallerInvocable` check and the engine resolve the transition with the same `WorkItemEngineRules.ResolveTransition` lookup (ids match case-insensitively; the declaration for the item's current state wins, else the first), so the guard always checks the transition the engine would apply. |

**Split submissions (RA-739).** For a type that declares
`SplitsSubmissionPerSite` (add-ORS, `add-overseas-site`, the ORS withdrawal, `withdraw-overseas-site`, the ORS update,
`update-overseas-site`, and, RA-659, the new registered ORS, `add-new-overseas-site`), `POST /work-items`
splits the payload's `sites[]` into one work item per site. Each work item's
payload is the shared request fields (organisation, `material`, `nation`,
`accreditationYear` and so on, which the list's filters read as for
re-accreditation) plus a single `site`, its own
`applicationReference` (`IYC-ORS-{yyyy}-{seq:D4}`), the shared
`submissionReference` (`SUB-{yyyy}-{seq:D4}`, one counter per year in
`referenceSequences` keyed `SUB-{yyyy}`, starting at `0001` and growing past
`9999`), `submissionSize` and `paymentReference`. The response is `201` with
`{ "submissionReference": "SUB-2026-0001", "workItems": [{ "siteId", "id",
"applicationReference", "typeId" }] }`. `siteId` is echoed as sent: the operator backend
sends a number. The unique index on `payload.operatorRequestId`
is now on (`payload.operatorRequestId`, `payload.site.siteId`); startup drops
the RA-492 single-field index. Re-accreditation's request and response are
unchanged, but its single work item also gets a `submissionReference` from the
same counter, keyed on the payload's `accreditationYear` (or the submission
date's year without one), with `submissionSize` 1. It is allocated after the
replay check, outside a transaction, so a failed write skips that number.

**The add-ORS site.** Each `sites[]` entry, and so each work item's `site`, is
in re-accreditation's overseas site shape (the operator backend shares one
projection between the two), so both case types can use the same site helpers:

- `siteId`, `orsId`, `siteName`
- `siteAddress`, `addressLine1`, `addressLine2`, `townOrCity`, `country`,
  `coordinates`
- `contactName`, `contactEmail`, `contactPhone`
- `operationCodes`, `code1`–`code3`, `repatriatedLoads`, `conditionsOfExport`
- `isEu`, `isOecd`
- `interimSites`: every interim site, withdrawn ones included with `removedAt`
- `besEvidence: { files: [...] }`, each file with `fileId`, `filename`,
  `contentType`, `uploadedAt`, `scanStatus`, `besEvidenceValidFromDate`,
  `besEvidenceExpiryDate`, `s3Key` and `s3Bucket`
- `suppliedFields`: the fields the operator answered because the ORS had no
  value. `country`, `coordinates`, `operationCodes` and `conditionsOfExport`
  are the values in force for the request: the operator's answer where the ORS
  had none, otherwise the ORS's.
- `chargePence`: this site's own charge (the per-site in-year ORS fee). The
  payload's shared `chargePence` stays the submission's total.
- `selected` (RA-681): whether the ORS is approved (true) or registered (false).
  An add is sent as false, as its ORS isn't approved until the add is granted. An
  ORS update is sent with its ORS's own flag, which management-fe labels the
  request from. It is always saved: a site sent without it takes its type's
  `DefaultSiteSelected`. Items saved before RA-681 may have none.

Re-accreditation's site has `selected` too, and adds `isNewSite`,
`registeredNowAccredited` and the `interimSite` mirror; in-year ORS sites
don't carry those three. The service validates only `siteId`, `orsId` and `siteName` and
stores the rest of the site as sent.

- **Validation (400, nothing created).** `SubmissionPayload.Validate` requires
  `operatorRequestId`, `operatorOrganisationId`, `organisationName`,
  `material` and, when any site's type has it in its `RequiredSubmissionFields`
  (every type but the ORS update and the ORS withdrawal, which are never charged), `paymentReference`
  (non-blank strings), a 4-digit
  `accreditationYear`, and at least one site, each with a `siteId` (string or
  whole number), `orsId` and `siteName`. `siteId`s must be unique within the
  submission (`7` and `"7"` are different sites, as in a Mongo index). Every
  other field is optional.
- **All or nothing.** One transaction (`IMongoTransactionRunner`, the driver's
  `WithTransactionAsync`, which retries write conflicts) holds both sequence
  increments, every work item and the submission record. Any failure aborts
  it: nothing is created, no number is used, and the caller gets an error.
  Submit hooks run per work item only after the commit. `submissions` and
  `referenceSequences` are created when their stores are constructed
  (`MongoService`), never inside the transaction, since creating a collection
  in a transaction is not supported on every Mongo deployment.
- **Replay guard.** The `submissions` collection (`MongoSubmissionStore`)
  holds one document per POST: `_id` = `operatorRequestId`, `typeId` (the
  request's), `submissionReference`, `workItems: [{ siteId, workItemId,
  applicationReference, typeId }]` (each work item's own type, RA-767; absent
  on records stored before it) and `submittedAt`. A sequential replay finds it
  before validation or allocation and gets the stored body back, every site's
  work item included, with `X-Idempotent-Replay: true`. A concurrent duplicate
  either sees the winner's record when its transaction retries after a write
  conflict, or collides on `_id`; either way it returns the winner's response.
  A replay with a different payload returns the stored submission and ignores
  the edits, as RA-492 documents below. An `operatorRequestId` on file under
  a different request `typeId` is `409` (`SubmissionRequestIdReused`).
- **One operator request, one POST (RA-767 AC2).** An operator change request
  holding both adds and updates is one POST, so it is all or nothing. The
  request's `typeId` is a split-per-site type (`add-overseas-site` or
  `update-overseas-site`), and each site may carry its own `typeId`: a
  registered split-per-site type that is the request's type or in its
  category (`in-year-change`). A site without one takes the request's
  `typeId`. A site `typeId` that is not a registered split-per-site type is
  `400` with `errorCode` `unknown-site-type`; one in another category is
  `400` `site-type-mismatch`. Each work item is created as its site's type:
  its own `IYC-{code}` reference series, workflow, template snapshot and
  lifecycle strategy. The site's `typeId` is not kept on the work item's
  `site` (the work item's `typeId` holds it). Every work item shares the one
  `submissionReference`, and `submissionSize` is the number of sites in the
  POST. The required fields are every site type's, so `paymentReference` is
  required when any site is an add and not for an update-only request. An
  update's work item never takes the operator's `paymentReference` (it falls
  back to its own `applicationReference`, as for any submission without one).
  Each `workItems[]` entry of the response also carries its `typeId`.
- **Collisions inside the transaction.** A duplicate key aborts the whole
  transaction. An `applicationReference` collision (only once an IYC
  sequence has wrapped) fails with `503` (`ApplicationReferenceExhausted`),
  because the aborted increment means a retry would collide again. Any other
  duplicate key (two first-ever allocations racing to create a counter) is
  retried whole, up to `MaxSubmissionAttempts`.

**Release.** Deploy management-be and management-fe before the operator
backend (`epr-register-enrol-backend`). With
`FeatureFlags__InYearChangesEnabled` on, the operator backend sends the
add-overseas-site shape above and parses the split response, which an older
management-be does not have. cdp-app-config sets the flag per environment.

All three endpoints require authentication via the CDP client id
header (`x-cdp-client-id`) per RA-89/RA-85b.

The persisted envelope is owned by the framework; modules describe the shape
of their payload via their `IWorkItemType` and operate on it via their own
service objects.

## Application reference (RA-219, RA-492)

`WorkItemService.SubmitAsync` generates `payload.applicationReference` on
the server. Any value the caller sends is overwritten. The response also
returns it as the top-level `applicationReference`. There are two formats,
and `WorkItemReferenceGenerator` picks one from the type's
`IWorkItemType.InYearChangeCode`:

| `InYearChangeCode` | Format | Example | Generator |
| --- | --- | --- | --- |
| Non-null (an in-year change type) | `IYC-{code}-{yyyy}-{seq:D4}` | `IYC-ORS-2026-0021` | `InYearChangeReferenceGenerator` |
| `null` (the default; every other type) | `AP` + year + agency + organisation + postcode + material (RA-318, RA-503, RA-526) | `AP26EA5005001ABPL` | `ApplicationReferenceGenerator` |

- **The type declares its code.** `IWorkItemType.InYearChangeCode` is a
  default interface member that returns `null`. An in-year change type
  overrides it in its own module folder, so Core never lists module type ids.
  The `add-overseas-site` type (RA-739, `WorkItems/AddOverseasSite/`) sets
  `InYearChangeCode => "ORS"`, and each work item a submission is split into
  gets its own IYC reference (see [Ingestion API](#ingestion-api)). The
  `update-overseas-site` type (RA-682, `WorkItems/UpdateOverseasSite/`) sets
  the same `"ORS"` code.
- **ORS withdrawal (RA-813).** The `withdraw-overseas-site` type
  (`WorkItems/WithdrawOverseasSite/`, display name "Withdraw approved ORS") shares the
  `"ORS"` code, so withdrawals take `IYC-ORS-{yyyy}-{seq}` references from the
  same series as add and update. It and the update share
  `InYearChanges/UnchargedOrsChangeType`, which sets `DefaultSiteSelected => true`
  (RA-681). That only fills a missing flag. From RA-683 an update may also be of a
  registered ORS (`selected` false, no accreditation application id, uncharged);
  only a withdrawal stays approved-only.
- **Tonnage band upgrade (RA-497).** The `upgrade-tonnage-band` type
  (`WorkItems/TonnageBandUpgrade/`) sets `"TON"`, a series of its own:
  `IYC-TON-{yyyy}-{seq:D4}`. It is not split per site, so each request is one
  work item (see [Tonnage band upgrade](#tonnage-band-upgrade-ra-497-ra-499-ra-838)).
- **Decided on RA-682 (26 Nov 2026): the ORS update shares the `ORS` code.**
  Adds and updates are both ORS changes and take numbers from one
  `IYC-ORS-{yyyy}` counter. The reference identifies the ORS change; whether it
  is an add or an update is the work item's type (`add-overseas-site` or
  `update-overseas-site`), which Case Management shows alongside it.
- **What regulators agreed (Jira comment, 10 Nov 2026):** the shape
  `IYC-<type code>-<year>-<5-digit sequence>`, with one sequence per change
  type per year.
- **Decided on RA-492 (10 Nov 2026):**
  - **The year is mandatory.** It is `payload.accreditationYear`, a whole
    number from 1000 to 9999. An in-year change submitted without one is
    rejected with `400` ProblemDetails (`WorkItemActionFailureCode.InvalidSubmissionPayload`).
    The check runs before any number is allocated, so a rejected submission
    uses up no number. A string year such as `"2026"` is rejected too; that is
    stricter than asked but harmless, because the operator backend sends an int.
    The AP format reads the year through the same `AccreditationYear` reader,
    but keeps its fallback to the current year.
  - **The sequence wraps after `99999`.** The stored counter only grows.
    (RA-497 made it 4 digits, wrapping after `9999`; see below.)
- **Changed on RA-739:** each counter starts at **`00001`**, not `00000`, and
  wraps after `99999` back to `00001`, so `00000` is never shown. The store
  hands out 1, 2, 3, ... and the reference shows `(n - 1) mod 99999 + 1`. No
  production data used the old start, so nothing was migrated. A counter
  created before the change simply skips one number.
- **Changed on RA-497:** new references use a **4-digit** sequence for every
  change type (`ORS`, `TON`, ...): `0001` to `9999`, then back to `0001`; the
  reference shows `(n - 1) mod 9999 + 1`. References already stored with 5
  digits (`IYC-ORS-2026-00021`) are not migrated. They never equal a 4-digit
  one, so counters carry on from where they are with no collision. Nothing in
  this service parses the sequence, and the reference filter is a substring
  match, so both lengths are found.
- **The wrap acts as a cap (accepted, not fixed).**
  - A counter is keyed `IYC-{code}-{yyyy}`, so every number in one counter has
    the same code and the same year (for `ORS`, adds and updates; see RA-682
    above).
  - After a wrap, the reference for the next number already exists with that
    same code and year. The `applicationReference` unique index makes each
    retry take the next number, and every one collides.
  - So once one code passes 9,999 changes in a year, every later
    submission with that code fails with `503` (`ApplicationReferenceExhausted`,
    labelled transient) until the year changes. For `ORS`, adds and updates
    count together.
  - RA-492 judged that many changes of one type in one year unrealistic.
- **Sequence storage.** Counters live in the `referenceSequences` collection
  as `{ _id: "IYC-ORS-2026", seq: <long> }`, where `seq` is how many numbers
  have been allocated for the key, which is also the last number handed out.
  They are allocated atomically by `MongoReferenceSequenceStore` (`$inc` with
  upsert). A caller can pass its own session (RA-739): inside a transaction
  the increment commits or aborts with it, so an aborted transaction leaves no
  gap. Run such a transaction with `WithTransactionAsync`, because two
  transactions allocating from one key write-conflict and the loser must be
  retried whole. Outside a transaction a number can be skipped but is never
  reused:
  - Concurrent submits with one submission key (below) each allocate a number
    before all but one return the winner as a replay.
  - An insert failure after allocation also leaves a gap.
- **Replays.** A submission carrying a key already on file for its type is an
  idempotent replay. It returns the original work item, and nothing is
  validated, allocated or written. The keys are:
  - `payload.operatorApplicationId`, which applications send (RA-311/MBE-3).
  - `payload.operatorRequestId`, which the operator backend sends for an
    in-year change request (RA-492).

  Each key has a unique index on `workItems`: `operatorApplicationId` is
  sparse, and `operatorRequestId` is partial on "is a string". The check runs
  before payload validation and before any sequence number is allocated, so a
  sequential replay uses no number. Two concurrent submits with one key both
  reach the insert. The loser collides on that key's index and returns the
  winner as a replay.

  **What a replay does with a different payload:** the lookup matches on the
  type id and the key value only (`FindBySubmissionKeyAsync`). The resubmitted
  payload is not compared with the stored one, not merged into it and not
  stored. Both the up-front path and the concurrent-insert path return the
  stored work item unchanged.

  **Known, deferred to the case-management in-year change story:** after a
  case-management timeout the operator backend reopens the change request.
  If the operator then edits the sites and resubmits with the same
  `operatorRequestId`, management-be replays the original work item, which
  still holds the old sites, and the edits are silently dropped. Locking the
  request after a timeout (on the operator side) is deferred to that story,
  and replay behaviour is deliberately unchanged here.
- **Collisions.** On an `applicationReference` unique-index collision the
  engine regenerates, up to `MaxApplicationReferenceAttempts`. An IYC retry
  takes the next number. An AP retry appends a disambiguator character.
- **Pinning the code.** `AddOverseasSiteTypeTests` asserts the
  `add-overseas-site` type's `InYearChangeCode == "ORS"`.
- **Wiring.** `AddWorkItemReferenceGenerators()` (in
  `WorkItemReferenceGenerator.cs`) registers the chooser, both generators,
  the RA-739 `SubmissionReferenceGenerator` and the sequence store.

## Adding a new work item type

1. **Create a folder** under `EprRegisterEnrolManagementBe/WorkItems/<TypeName>/` containing:

   ```
   WorkItems/MyType/
     MyType.cs            // implements IWorkItemType
     MyTypeModule.cs      // implements IWorkItemModule
     Endpoints/           // module-scoped HTTP endpoints
     Services/            // module-scoped service objects
     Models/              // module-scoped models
   ```

2. **Implement `IWorkItemType`** with the type's case type configuration
   (see [Case type configuration](#case-type-configuration-ra-739)). A type
   that follows an existing workflow references it rather than redeclaring
   states and transitions. A type with a lifecycle of its own declares a new
   `WorkItemWorkflow`. Make the static structure obvious at a glance and keep
   the declaration co-located with the type (or, if shared, in
   `WorkItems/Workflows/`).

3. **Implement `IWorkItemModule`** to register the module's services and
   endpoints. Namespace type-specific routes under `/work-items/<type-id>/...`
   to keep modules isolated from each other; routes keyed by work item id alone
   are allowed only under the exception in [Conventions](#conventions).

4. **Register the module** in `Program.cs`:

   ```csharp
   static void ConfigureWorkItems(IServiceCollection services)
   {
       services.AddWorkItemFramework();
       services.AddWorkItemModule<MyTypeModule>();   // <-- one line per module
   }
   ```

   `MapWorkItemModules()` is already invoked from `ConfigureEndpoints`.

That is the complete list of changes required outside the new module folder.

An in-year change type sets `InYearChangeCode` on its `IWorkItemType` inside
the module folder (see [Application reference](#application-reference-ra-219-ra-492)).
That is still a module-only change.

### Case type configuration (RA-739)

The work item type definition (`IWorkItemType`) is the single place a case
type is configured. Every setting is code, not runtime data:

| Setting | Member | Default | Re-accreditation | Add-ORS (`add-overseas-site`) | ORS update (`update-overseas-site`) | ORS withdrawal (`withdraw-overseas-site`) | New ORS (`add-new-overseas-site`, RA-659; approved, RA-667) | Tonnage band upgrade (`upgrade-tonnage-band`, RA-497) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Display label | `DisplayName` | — (required) | `"Re-accreditation"` | `"Add registered ORS to accreditation"` | `"Update ORS"` | `"Withdraw approved ORS"` | `"New registered ORS"` | `"Upgrade tonnage"` |
| Label by the site's `selected` flag (approved / registered) | `ApprovedDisplayName` / `RegisteredDisplayName` (RA-948) | `DisplayName` for both | the default | the default | `"Update approved ORS"` / `"Update registered ORS"` | the default | `"New approved ORS"` / the default | the default |
| Category | `Category` | `null` (the type is its own group) | `null` | `in-year-change` | `in-year-change` | `in-year-change` | `in-year-change` | `in-year-change` |
| In-year change code | `InYearChangeCode` (RA-492) | `null` (AP reference) | `null` | `"ORS"` | `"ORS"` (shared, RA-682) | `"ORS"` (shared, RA-813) | `"ORS"` (shared) | `"TON"` (its own series) |
| Splits a submission per site | `SplitsSubmissionPerSite` | `false` | `false` | `true` | `true` | `true` | `true` | `false`: one work item per request |
| `selected` for a site sent without one | `DefaultSiteSelected` (RA-681) | `false` | the default (unused) | the default: its ORS is registered | `true`: only an approved ORS can be updated | `true`: only an approved ORS can be withdrawn | the default: a new ORS on a registration is registered | the default (unused: no sites) |
| Required submission fields | `RequiredSubmissionFields` (RA-682) | `SubmissionPayload.ChargedRequiredFields` (includes `paymentReference`) | the default | the default | `SubmissionPayload.UnchargedRequiredFields` (no `paymentReference`) | `SubmissionPayload.UnchargedRequiredFields` (no `paymentReference`) | `SubmissionPayload.UnchargedRequiredFields` (no charge) | the charged fields plus `nation`, `accreditationApplicationId` and `accreditationReference`, checked by its own `ValidateSubmissionPayload` (see [Tonnage band upgrade](#tonnage-band-upgrade-ra-497-ra-499-ra-838)) |
| Required fields for one site | `RequiredSiteSubmissionFields(site)` (RA-667) | `RequiredSubmissionFields` | the default | the default | the default | the default | `ChargedRequiredFields` when the site is `selected` (a "New approved ORS", charged £328.00), otherwise the uncharged fields | the default (unused) |
| Submission payload check (non-split submit path only) | `ValidateSubmissionPayload(payload)` (RA-497) | `null` (no check) | the default | not called (split: `SubmissionPayload.Validate` checks it) | not called (split) | not called (split) | not called (split) | its own: the required fields, `accreditationYear`, `chargePence` and `tonnageBand` |
| Workflow | `Workflow` | a bespoke workflow built from the type's own `InitialState`, `States` and `Transitions` | `StandardWorkflow.Definition` | `StandardWorkflow.WithdrawNotCallerInvocable("standard-add-overseas-site")`: the Standard workflow with every `withdraw*` declaration `CallerInvocable: false` | the same rules under `standard-update-overseas-site` (`StandardWorkflow.WithdrawNotCallerInvocable`) | the same rules under `standard-withdraw-overseas-site` (`StandardWorkflow.WithdrawNotCallerInvocable`) | the same rules under `standard-add-new-overseas-site` | the same rules under `standard-upgrade-tonnage-band` |
| Template version | `TemplateVersion` | — (required) | `v20` | `v4` | `v3` | `v2` | `v2` | `v2` |

- **Required submission fields** leave out `paymentReference` only for a type
  that is never charged. Its submission may leave `paymentReference` out, and its work
  items never take one that is sent (it pays an add in the same request), so each
  gets the RA-503 fallback: `paymentReference` is set to the item's own
  `applicationReference`. So an ORS update work item shows its IYC reference
  as its payment reference, which a detail page (RA-767) shouldn't present as
  a payment.

- **Category** groups related types so the list can filter on the group
  without naming each type: `GET /work-items?category=in-year-change`
  (repeatable, and unioned with any `typeId`). In-year change types (add-ORS, the ORS update, the ORS withdrawal and the new registered ORS now;
  tonnage band upgrade later) declare `WorkItemCategories.InYearChange`
  (`in-year-change`). Each change type still has its own `TypeId`, so a
  type's workflow can change on its own.
- **Splits a submission per site** marks types whose `sites[]` is split into
  one work item per site, all sharing the submission's
  `SUB-{yyyy}-{sequence}` reference (see
  [Ingestion API](#ingestion-api)). A type without it (re-accreditation)
  still gets a submission reference, on its single work item.
- **Workflow** is a `WorkItemWorkflow`: the states (in status sort order),
  their labels, the transitions and the initial state. `StandardWorkflow`
  (`WorkItems/Workflows/StandardWorkflow.cs`) is re-accreditation's lifecycle
  (duly making, assessment, query and response, two-step determination,
  withdrawal), defined once so any type can reference it. A type that
  references a workflow takes its states from it (the registry rejects a type whose states differ from its workflow's at startup):

  ```csharp
  internal sealed class MyType : IWorkItemType
  {
      public string TypeId => "my-type";
      public string DisplayName => "My type";
      public string? Category => WorkItemCategories.InYearChange;
      public string? InYearChangeCode => "XYZ";
      public bool SplitsSubmissionPerSite => true;
      public string TemplateVersion => "v1";
      public WorkItemWorkflow Workflow => StandardWorkflow.Definition;
      public WorkItemState InitialState => Workflow.InitialState;
      public IReadOnlyCollection<WorkItemState> States => Workflow.States;
      public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
  }
  ```

- **Template version stays on the type.** Each work item still freezes its
  type's states and transitions into its template snapshot at submission (see
  [Template versioning](#template-versioning-ra-94)). Changing a shared
  workflow changes every type that references it, so each of those types
  needs a new `TemplateVersion` and a snapshot migration. A type that needs
  different rules from a shared workflow derives its own instead of changing
  the shared one: add-ORS v2 (RA-495 review, v3 for RA-698) is `StandardWorkflow.Definition`
  with its `withdraw*` transitions made `CallerInvocable: false`, because
  withdraw is re-accreditation-only and re-accreditation still withdraws
  through the shared workflow.
- A workflow's transitions name its own states, so only a service reaches
  its `CallerInvocable: false` transitions. Re-accreditation's query, resume
  and continue review are its own (`/work-items/re-accreditation/{id}/...`).
- **Accreditation summary (RA-769).** `GET /work-items/{id}/accreditation-summary`
  (`WorkItems/InYearChanges`) serves an In-Year Change case's Accreditation
  summary tab: the accreditation as it stands today, read live from the
  operator backend (`IAccreditationSummaryAdapter`, typed outcomes, never
  throws) by `payload.operatorOrganisationId` and the case's own site's
  `payload.site.accreditationApplicationId` (RA-659: one submission may mix
  accreditation and registration-only items). The operator backend always
  sends the key on each site: a value for an accreditation site, an explicit
  `null` for a registration-only one, which is registration-only whatever the
  top level names. Only a site without the key, from a payload sent before
  sites carried it, falls back to the top-level
  `payload.accreditationApplicationId`.
  - **Which types.** Any type whose category is `in-year-change` has it;
    another type is a 400 `wrong-work-item-type`. A new In-Year Change type
    must be added deliberately to management-fe's tab list too.
  - **Resolution order.** Unknown work item 404; wrong type 400; then the
    read through `IAccreditationSummaryAdapter`: 200, 404 (not found or not
    `Approved`, or no `accreditationApplicationId`, as for a registration-only
    case, which `HttpAccreditationSummaryAdapter` answers before its
    `Enabled` check and with no operator call) or 503 (the read failed,
    including `OperatorBackendApi:Enabled=false`). The endpoint reads no
    configuration and has no test-organisation branch.
  - **Test organisations.** With `TestOrganisations__Enabled` on, the
    registered adapter is `TestOrganisationAccreditationSummaryAdapter`, a
    decorator over `HttpAccreditationSummaryAdapter` (chosen at DI time, as
    `TestOrganisationReExAccreditationClient` is, so there is no test branch
    on a production request path; startup refuses the switch in prod). It
    answers an `e2e-` organisation from the stable test accreditation
    (`TestOrganisationAccreditationSummary`), whatever its application id
    (a case posted directly has none), with no operator call, and delegates
    every other organisation. The start date below is resolved for it as for
    any case: nothing holds the stub's accreditation number, so it shows 1
    January of the stub's year, with the fallback Warning.
  - **Deploy order.** The operator backend route (backend#296) must deploy
    first. A bare 404 cannot be told from "no Approved accreditation", so the
    adapter logs a Warning naming both causes.
  - **Retry budget.** One retry, 2s per attempt, backoff capped at 300ms
    (worst case about 4.3s), to fit management-fe's 5s timeout.
  - **Summary content.** `prns` (tonnage band, authorisers by name and email)
    and `businessPlan` as the operator backend allow-lists them, never the
    per-contact new marker. `overseasSites` are the sites the operator backend
    answers: selected ones only (a requested ORS is absent until granted), in
    ORS id then site id order, with no new-site markers, each with its active
    interim sites only (the operator backend never answers a withdrawn one);
    the `e2e-` stub has four, with one, three and no interim sites.
  - **Files.** The `samplingPlan` and each site's `besEvidence` carry `files`,
    each with its S3 key and bucket, for management-fe's server-side download
    (the stub's S3 locations are made up, so a clean stub file is an S3
    failure on download).
  - **Start date.** The stored start date of the Granted (`approved`)
    re-accreditation that issued this accreditation number
    (`IReAccreditationStartDateResolver`, reading
    `ReAccreditationPayload.AccreditationStartDate`). When there is none (no
    work item holds the number, it is not yet Granted, or it has no usable
    date) the fallback is 1 January of the accreditation year, and a Warning
    is logged with the work item, accreditation number and reason. That is
    right for every grant before mid-year grants exist and a date too early
    for one granted later. A failed lookup is a 503, never a guessed date.
- **Related change requests (RA-770).** `GET /work-items/{id}/related-work-items?page=`
  (`WorkItems/Workflows/StandardLifecycle/RelatedWorkItemsEndpoints.cs`) serves
  an In-Year Change case's Related change requests tab: `{ totalCount, page,
  pageSize, items }`, ten to a page, the work item asked about first on page 1
  and the rest of its submission in reference order, each item a
  `RelatedWorkItemResponse`. It reads the whole
  submission with `IWorkItemPersistence.FindBySubmissionReferenceAsync` (one
  work item per site, so small) and pages in memory. Any `page` value answers a
  page: not a whole number or below 1 is page 1, past the end is the last page.
  A work item with no submission reference lists only itself. The tab's
  "(n)" label comes from the work item's own `payload.submissionSize`, not a
  separate count. The submission-reference read filters on `$type: string` as
  well as the value, because its index is partial on that type and a plain
  equality match would not use it.
- RA-854: re-accreditation takes a valid-from date (`TakesEffectiveDate` and
  `DefaultsEffectiveDate`). `GET /work-items/{id}` returns `defaultEffectiveDate`
  (1 January of a later accreditation year, today's UK date in the year itself)
  until the item is determined. Step 1 stamps `payload.effectiveDate`; step 2
  uses it as `accreditationStartDate`, falling back to the computed date for
  items determined before RA-854. `POST /work-items/re-accreditation/{id}/change-valid-from`
  corrects it while contact is pending. An item with no `accreditationYear` is checked
  and defaulted against `Accreditation:CurrentYear`; a malformed one is still refused.
- **Whilst a query is open (RA-884).** A `queried` item reports the stage its
  open query was raised from as `originStateId` (`StandardQueriedOrigin`, from
  the latest move onto `queried`): `submitted` until it is duly made, then
  that stage, or `duly-made` once duly made whilst queried. `POST .../duly-make`
  accepts a queried item whose origin is `submitted`: the self-loop
  `duly-make-during-query` (`queried` → `queried`, the query stays open)
  stamps the payment date and starts the SLA clock as `duly-make` does, and
  sends the DulyMade email (re-accreditation) or `InYearDulyMade` (the four
  in-year ORS types). The operator's later response then resumes via
  `resume-during-duly-made` (`StandardQueriedOrigin.EffectiveQueryActionId`).
  `POST .../decision` accepts a queried item whose origin is past duly making
  (otherwise 409). The type's step 1 write closes the query and records the
  determination in one write: `close-query-for-determination` ("Query closed
  by determination", `queried` → `awaiting-decision`), then
  `make-determination-*` and `determination-made` with `queryOpen: "true"`,
  landing in pending contact (`StandardQueriedOrigin.CloseForDetermination`).
  A response that reaches this service afterwards is a 409 (the item is no
  longer queried). Only then is the close pushed to the operator journey, as a
  decision push (`queried` → `awaiting-decision`, its retry budget, the close
  entry's time as `occurredAt`), recorded as `status-push-sent`/`-skipped` or
  `status-push-failed`. A failed push leaves the determination recorded:
  confirm contact pushes the undelivered close again before the outcome, and
  is a 500 with nothing else written while it still fails, because the
  operator journey refuses the outcome while its query is open. A replay of
  the decision writes and pushes nothing. No email is sent for the close and
  `StandardStatusPushHook` does not push it. `POST .../decision` also accepts
  an item in `updated` whose Continue review lands in assessment or
  `awaiting-decision`: it applies that `continue-review-during-*` hop first
  (through the engine, its own write) and records a normal determination (no
  close, no flag, no close push), so a call that fails part way is finished by
  replaying it. If the operator answers the query between a decision's read
  and its write, the write closes nothing and the decision is made again from
  `updated`.
- **Standard-workflow lifecycle (RA-495).** Duly make, make determination and
  confirm applicant contact are shared services
  (`WorkItems/Workflows/StandardLifecycle`) behind type-less routes:
  `GET|POST /work-items/{id}/duly-make` (the GET returns the work item's own
  charge and whether it takes a payment date; RA-893 removed the
  `relatedWorkItems` list it used to carry, which the Related change requests
  tab serves instead),
  `POST /work-items/{id}/decision` and `POST /work-items/{id}/confirm-contact`.
  A type opts in with an `IStandardLifecycleStrategy`
  (`services.AddStandardLifecycle<TStrategy>()` in its module), which holds
  what differs per type: the operator-journey push target (`null`: nothing
  pushed, no `status-push-*` entry), the determination writes
  (re-accreditation mints an accreditation number; `StandardDeterminationWrites`
  for a type that mints none), the charge source and the payment-date stamp.
  `AddStandardLifecycle` also registers the type's post-commit status push
  hook (`StandardStatusPushHook`), so a module calls it before registering
  its email hook: hooks run in registration order. Emails stay
  the module's own post-action hooks. A work item of a type
  that has not opted in gets `400` with `errorCode: wrong-work-item-type`.
  One whose type has opted in but whose template cannot be resolved (the type
  is not registered and the item has no snapshot) is a server-side problem,
  not a wrong type: `WorkItemActionFailureCode.TemplateUnavailable`, a generic
  `500` with no `errorCode` (RA-495 review).
  Re-accreditation's own routes (`/work-items/re-accreditation/{id}/duly-make`,
  `/decision`, `/confirm-contact`) are unchanged: they run the same shared
  services limited to re-accreditation, registered by its module keyed by
  the type id and sharing its one registered strategy.
  Add-ORS (`AddOverseasSiteLifecycleStrategy`) opts in with the operator
  journey's change-request status route as its push target
  (`POST api/v1/accreditation-changes/case-management/{workItemId}/status`,
  same body, signing and retries as re-accreditation's route), no minting
  (`StandardDeterminationWrites`), the in-year change emails (RA-658), and the site's own charge
  (`payload.site.chargePence`). Its confirm-contact push also carries the
  `effectiveDate` (`yyyy-MM-dd`) the determination stamped on
  `payload.effectiveDate` (RA-495 AC6), which the operator journey grants the
  site from and requires on `approved`; re-accreditation stamps none, so its
  body has no `effectiveDate`.
  The operator journey numbers the interim sites an add-ORS or a New approved
  ORS adds only when it grants it. The change-request status route answers
  with the item, whose `interimSiteChanges[]` carry each granted add's
  `interimSiteNumber` keyed by `changeId` (again on a repeated push, so a
  retried confirmation gets them too). The adapter reads them
  (`OperatorBackendPushResult.InterimSiteNumbers`; an answer it cannot read is
  logged and read as none, never a failed push) and the confirm-contact write
  stamps each on its `payload.site.interimSiteChanges` `add` entry as
  `interimSiteNumber`, in the same write that moves the item to `approved`, so
  management-fe shows it once Granted and "-" before.
  The ORS withdrawal (`WithdrawOverseasSiteLifecycleStrategy`, RA-813) opts
  in like add-ORS: same push route and status push hook, no minting, the in-year
  change emails (RA-658, see "In-year change emails" below), `TakesEffectiveDate` true so
  the caseworker enters the date the ORS leaves the accreditation on approval
  (past or future, within the accreditation year, as add-ORS; RA-812 labels it
  the "Valid to date", `EffectiveDateLabel`). A refusal records
  the submission date. The charge is always 0 and the type declares
  `UnchargedRequiredFields`, so, as for the ORS update, duly making takes no payment
  date and the SLA clock starts when it is duly made.
  The ORS update (`UpdateOverseasSiteLifecycleStrategy`, RA-682) opts in like
  add-ORS (same push route and status push hook, no minting, the in-year change
  emails of RA-658) with two differences (RA-782). The caseworker
  enters no valid-from date (`TakesEffectiveDate` false): the decision records
  none (an `effectiveDate` sent with it is ignored)
  and `change-valid-from` gets `400 wrong-work-item-type`. An approval still
  takes effect from the approval date (AC6): its confirm-contact push carries
  `effectiveDate`, the UK calendar date of the Approved `determination-made`
  audit entry (`IStandardLifecycleStrategy.AutomaticEffectiveDate`). A
  refusal's push has no `effectiveDate` (null is omitted on the wire). It takes no payment date, as it is never charged.
  The new registered ORS (`AddNewOverseasSiteLifecycleStrategy`, RA-659) opts
  in like the ORS update, except that a grant takes effect from the GRANT
  date: its confirm-contact push carries the UK calendar date contact is
  confirmed (when the registration changes), not the approval's determination
  date (RA-797 AC6). `AutomaticEffectiveDate` is handed that instant.
  RA-659: whether duly making takes a payment date follows the work item's
  charge, for every Standard-lifecycle type, not a per-type flag
  (`StandardDulyMakingRulesExtensions.TakesPaymentDate`): RA-893: only a
  charge above 0 on the work item itself takes one; a charge of 0, or none
  recorded, takes none, whatever other work items from the same submission
  are charged. For a work item with no charge (an ORS update, a work item with
  no charge recorded, or any other type whose charge is 0)
  `GET /work-items/{id}/duly-make` returns `takesPaymentDate: false` so the
  page asks for none; `POST /work-items/{id}/duly-make` needs no `paymentDate` and refuses
  any non-blank one that is sent, well-formed or not, with
  `400 errorCode: payment-date-not-taken` (`field: paymentDate`); nothing is
  stamped on `payload.paymentDate`, and the SLA clock starts at midnight UTC
  of the day it is duly made (as a paid type's starts at midnight UTC of the
  payment date), over the same 12 weeks, with `sla-clock-started` audited as
  `anchoredTo: duly-made` and no `paymentDate` on the `action-applied` entry.
  A type that takes a payment date and is sent none still gets
  `400 payment-date-required`, and a malformed or out-of-range one the
  validator's code as before. The payment date is checked once the work item
  is loaded, so whatever date is sent, an unknown id is `404` and a type that
  has not opted in is `400 wrong-work-item-type`.
  An approval's `effectiveDate` must fall between 1 January and 31 December
  (inclusive) of the work item's `payload.accreditationYear` (RA-795; it may be
  before the submission date): `400` with `errorCode`
  `effective-date-before-year-start` or `effective-date-after-year-end`
  (`StandardEffectiveDate.CheckWithinAccreditationYear`, reusable by any
  action that sets a valid-from date). An unreadable year is a generic `500`.
  RA-800: `POST /work-items/{id}/change-valid-from` with `{ effectiveDate, reason }`
  corrects that date while the case is `approved-pending-contact`
  (`StandardChangeValidFromService`, opt-in per type via `TakesEffectiveDate`; a
  type without it gets `400 wrong-work-item-type`). One `ReplaceAsync` rewrites
  `payload.effectiveDate` and appends a `valid-from-changed` audit entry, named
  `"{EffectiveDateLabel} changed"` (RA-812: "Valid from date changed" for
  add-ORS, "Valid to date changed" for the ORS withdrawal)
  (`previousEffectiveDate`, `effectiveDate`, `reason`, user, state); `StateId`,
  `SlaClock` and the operator are untouched (confirm contact pushes the stored
  date). The confirm-contact write commits only while the item still holds the
  date its push carried (`409` otherwise), and the operator journey refuses
  (`409`) a repeated `approved` naming a different date from the one it granted.
  So after a push it applied but this service did not commit, confirmation
  fails until the date is corrected back to that one. Same-date saves are
  accepted; any other state is `409`, no identity
  `401`, a concurrency conflict is retried (3 attempts) then `409`. 400 codes
  (`field`): `effective-date-required` / `-invalid` / `-before-year-start` /
  `-after-year-end` (`effectiveDate`), `effective-date-reason-required` /
  `effective-date-reason-too-long` (`reason`, max 200 words).
  Withdraw stays re-accreditation-only (query is add-ORS too since RA-698, see
  [Add-ORS query and response](#add-ors-query-and-response-ra-698)). Since v2
  (RA-495 review) add-ORS's `withdraw*` transitions are `CallerInvocable: false`, so
  `POST /work-items/{id}/actions/withdraw*` returns `400` for an add-ORS item
  and `availableActions` no longer lists them. Before that the generic route
  could withdraw one, and the status push hook (which never pushes a move onto
  `withdrawn`) left the site locked in the operator journey.
  `AddOverseasSiteWithdrawNotCallerInvocableSnapshotMigration` (registered by
  `AddOverseasSiteModule`) brings v1 items' frozen snapshots onto v2: it sets
  `CallerInvocable: false` on every `withdraw*` declaration and the template
  version to `v2`, writes only `TemplateSnapshot` and `TemplateVersion`, and
  skips an item with no caller-invocable `withdraw*` declaration. Management-fe
  registers its add-ORS detail template for both versions.

### Tonnage band upgrade (RA-497, RA-499, RA-838)

`WorkItems/TonnageBandUpgrade/`: an operator's request to move an Approved
accreditation to a higher tonnage band during the year. Type id
`upgrade-tonnage-band` (management-fe's `tonnage-band-upgrade` filter maps to
it), display name "Upgrade tonnage", category `in-year-change`, code `TON`
(`IYC-TON-{yyyy}-{seq:D4}`, a series of its own), template `v2` (RA-884: v1
plus the Standard workflow's duly make whilst queried and query close for a
determination, unreachable as it is never queried; its snapshot migration
brings v1 items onto them), workflow
`standard-upgrade-tonnage-band` (`StandardWorkflow.WithdrawNotCallerInvocable`).

**Submission contract.** The operator backend posts one request as
`POST /work-items` with `typeId: "upgrade-tonnage-band"`. The type is not split
per site, so the payload has no `sites[]` and one request is one work item.

| Field | Required | Notes |
| --- | --- | --- |
| `operatorRequestId` | yes | Replay key: a re-send is an idempotent replay (`X-Idempotent-Replay: true`, the same work item, no number used). The (`operatorRequestId`, `site.siteId`) unique index holds it with `site.siteId` null. |
| `operatorOrganisationId`, `organisationName`, `material` | yes | Non-blank strings, as the ORS types. |
| `paymentReference` | yes | The operator's bank payment reference; kept on the work item (it is charged). |
| `accreditationYear` | yes | A 4-digit whole number; the year of both references. |
| `chargePence` | yes | Top level (there is no site): a whole number, 0 or more. Band fee difference plus the admin fee. Duly making takes a payment date when it is above 0, and `POST /work-items/{id}/card-payment` accepts a payment of exactly this amount. |
| `tonnageBand` | yes | `{ "fromBand", "toBand" }`, each a PlannedTonnageBand name: `UpTo500`, `UpTo5000`, `UpTo10000`, `Over10000`. `toBand` must be higher than `fromBand`. |
| `nation` | yes | Non-blank string. Routing and the list's nation filter, as the ORS types. |
| `accreditationReference` | yes | Non-blank string. The accreditation number: the case header and the `accreditationNumber` filter. |
| `accreditationApplicationId` | yes | Non-blank string. The Accreditation summary tab reads it from the top level, as there is no site. |
| `registrationId`, `registrationReference`, `wasteProcessingType`, `operatorOrgNumber`, `submittedBy` | no (send them) | As `BuildChangeRequestPayload` sends them for ORS: the card, header, filters and audit read them. |

A payload that fails these checks is `400` ProblemDetails (title `Invalid
request`, `detail` naming the field, for example `payload.tonnageBand.toBand
must be higher than fromBand.`) before anything is allocated or written. A
`tonnageBand` problem also carries `errorCode: invalid-tonnage-band`; a
missing or malformed standard field has no `errorCode`, as for the ORS types.
The check is the type's own `IWorkItemType.ValidateSubmissionPayload`, which
`WorkItemService.SubmitAsync` runs after the replay check: the framework's
`SubmissionPayload.Validate` needs `sites[]`, so it runs only for split types.
The hook applies to the non-split submit path only: a split type that overrides
it is never checked by it.
A type that declares no check (re-accreditation) is unchanged.

**Response.** `201 Created` with `Location: /work-items/{id}` and the work
item (`WorkItemResponse`), not the split `{ submissionReference, workItems }`
shape: read `id`, `payload.submissionReference` (`SUB-{yyyy}-{seq:D4}`) and
`payload.applicationReference` (`IYC-TON-{yyyy}-{seq:D4}`). The stored
payload is the request as sent plus `submissionReference`, `submissionSize: 1`,
`applicationReference` and `paymentReference`.

**Lifecycle** (`TonnageBandUpgradeLifecycleStrategy`): the Standard lifecycle
through the shared routes, pushing to the change-request status route. The
charge is the top-level `chargePence`, so duly making asks for a payment date
(or takes a recorded card payment's) as add-ORS does, and the SLA is the usual
12 weeks. As the ORS update, the caseworker enters no valid-from date
(`TakesEffectiveDate` false, `change-valid-from` is `400 wrong-work-item-type`):
the confirm-contact push to Approved carries `effectiveDate`, the UK date of
the approval's determination, and a push to Rejected carries none. The operator
backend applies the band when it receives the Approved push (Granted). It
cannot be queried (`POST /work-items/{id}/query` is `400`: it is not an
`OverseasSiteQueryTypes` type). `GET /work-items/{id}/related-work-items` lists
the item itself, with `siteName`, `orsId` and `selected` null and its own
`chargePence`.

### Add-ORS query and response (RA-698)

A regulator can query an add-ORS item, and the operator answers it. The item is
one ORS, so the query is implicitly a combined ORS and BES query: there are no
section keys. The shared state machine already declares the transitions
(`query-during-*`, `resume-during-*`, `continue-review-during-*`, all
`CallerInvocable: false`); add-ORS **v3** wires them to bespoke endpoints, now
shared in `WorkItems/Workflows/OverseasSiteQuery/` (RA-667: a new ORS,
`add-new-overseas-site`, is queried and answered the same way), and bumps
`TemplateVersion` to `v3`. A module opts its type in with
`AddOverseasSiteQuery(typeId)` and maps its own resume route with
`MapOverseasSiteResumeFromQuery`; the type-less routes are mapped once, with
the framework.
RA-856: an ORS update (`update-overseas-site`, approved or registered) is
queried the same way, opted in with `storesResponseSeparately: true`: its
response is **not** written over the submitted values. `payload.site.proposed`
and `interimSiteChanges` stay as sent, the changes are worked out against the
proposed values laid over the ORS's own, and they are recorded only on
`payload.latestQueryResponse` (new BES files are still added to
`site.besEvidence`). The update type is `v2`, and
`UpdateOverseasSiteQuerySnapshotMigration` (the same
`OverseasSiteQuerySnapshotMigrationBase` as add-ORS's) brings v1 snapshots onto it.
`AddOverseasSiteQuerySnapshotMigration` (registered after the v2 migration)
brings v1/v2 snapshots onto v3: it makes those declarations (and `withdraw*`)
non-invocable, adds any a snapshot lacks, and sets the version; it writes only
`TemplateSnapshot` and `TemplateVersion`. The transition is resolved
server-side (never named by the caller) as for re-accreditation, by
`StandardQueryActions`.

| Route | Caller | What it does |
|---|---|---|
| `POST /work-items/{id}/query` | regulator (management-fe) | Body `{ reason }` only (required, at most 200 words; `sections` is refused with `400`). Self-assigns the querier, stamps `payload.currentQuery`, applies `query-during-*` from `submitted`/`duly-made`/`assessment-in-progress`/`assessment-started`/`awaiting-decision` to `queried`, and records an `application-queried` audit entry (`actionId`, `reason`). `409` when already `queried` or decided; `400` for another type. |
| `POST /work-items/add-overseas-site/{id}/resume-from-query` | operator backend | Body `{ responderContactDetails:{fullName,email,role}, submittedAt, site:{changed ORS values}, interimSites:[{siteId,siteNumber,changes}], besEvidenceFiles:[{fileId,filename,contentType,s3Key,s3Bucket,besEvidenceValidFromDate,besEvidenceExpiryDate}], addedInterimSites:[{changeId,details:{country,siteName,addressLine1,addressLine2,townOrCity,stateOrRegion,postcode,contactName,contactEmail,contactPhone,operationCodes}}], removedInterimSites:[{siteId or siteNumber or changeId}] }` (RA-856 AC02B: the last two are the operator's cumulative interim-site additions and removals for the round, both optional; an addition needs its `changeId`, full details and at least one operation code, a removal needs one identifier, else `400`). See below. |
| `POST /work-items/update-overseas-site/{id}/resume-from-query` | operator backend | RA-856: the same body and rules as the add-overseas-site route, for an ORS update (approved or registered), except that `site` may also carry the RA-935 answers `baselCodes`, `operationCodes` and `conditionsOfExport` (see "Resume from query (MBE-4)" below). The response is recorded only on `payload.latestQueryResponse`, not written over the submitted values (see above). |
| `POST /work-items/{id}/continue-review` | regulator | Moves an `updated` item back to where it was queried from (resolved from its `resume-during-*` audit entry). Idempotent (`X-Idempotent-Replay`); `409` from any other state. |

**Query push (MBE-3).** `AddOverseasSiteQueryPushHook` pushes the note to the
operator backend through `IOperatorBackendPushAdapter.PushChangeRequestQueryRaisedAsync`:
`POST api/v1/accreditation-changes/case-management/{workItemId}/query` with
`{ note, raisedAt }`, the same client id, signing, retries and correlation id
as the status push. The outcome is audited as `query-push-sent`,
`query-push-skipped` (push disabled) or `query-push-failed`; a failed push
never undoes the query. A query is excluded from the status push, so it is sent
once, with its note.

**Resume from query (MBE-4).** The item must be `queried` (an item already
resumed is a replay: any other state is `409`). A replay whose values and BES
files are all already on the site is an idempotent no-op (the operator backend's
retry, which carries a fresh `submittedAt`); one that differs, because the
operator resubmitted after the backend refused to mark the item Updated when a
second tab had added an answer or BES file, is applied to `payload.site` the
same way (changed values, new BES files appended by `fileId`, `scanStatus:
"Clean"`), re-stamped on `payload.latestQueryResponse` (original `from` values
of the round kept) and audited as a `query-responded` entry named "Query
response updated" (no `actionId`), with no transition and no re-assignment. A replay may
also carry the optional `removedBesFileIds` (string array; absent or empty is
today's behaviour): the `fileId`s of BES files the backend sent in an earlier
response of this round and has since had deleted by a second tab. Each is removed
from `payload.site.besEvidence.files` and from the stamped
`latestQueryResponse.besEvidenceFiles`, but only if the latest response of this
query round stamped it (so a file that predates the query is never removed) and the
site still holds it; an unknown id is ignored, so replaying the same removal is a
no-op, and a removal counts as a difference (audited as "Query response updated",
`removedFileReferences` `bes-evidence:{fileId}`). It has no effect on an item
still `queried`. The response must
change something (a changed value, a new BES file or a removed one) and is validated: ORS fields are limited to `siteName`,
`addressLine1`, `addressLine2`, `townOrCity`, `stateOrRegion`,
`postcode`, `contactName`, `contactEmail`, `contactPhone` and
`rejectedLoadsArrangements`; interim site changes to the same without
`rejectedLoadsArrangements`. Any other key (country, coordinates, `orsId`, and
operation codes except on the ORS update route, RA-935) is a `400`, so a locked
field cannot be overwritten. RA-935: the ORS update route
(`update-overseas-site`) also accepts `baselCodes` (one to
three codes, comma-joined in order, held in `code1`..`code3`, a slot left over
cleared), `operationCodes` (comma-joined, held as a list) and
`conditionsOfExport` (`"true"`/`"false"`, held as a boolean), which an approved
ORS's update may add while the ORS holds none (the operator backend decides);
any other value of them is a `400`. Each is recorded in `siteChanges` against
the value as the update leaves the ORS (Basel codes joined from the slots, `null`
when none). Values
are applied to `payload.site` and to the `payload.site.interimSites` entry
matched on `siteNumber` (else `siteId`) or, for an interim site the request
adds (RA-667: no number until it is granted), to the `proposed` details of the
`payload.site.interimSiteChanges` `add` entry matched on `changeId`. An
existing interim site the request changes is answered as the request leaves
it, so its values go onto the `proposed` details of that `change` entry
(matched on `interimSiteId`); one the request removes can't be answered, so a
change to it is unmatched. The response is stamped on
`payload.latestQueryResponse` (including the new BES files, which are also
appended to `payload.site.besEvidence.files`, de-duplicated by `fileId` and
stamped `scanStatus: "Clean"` because the operator backend forwards only
scanned files), and the item
moves by the `resume-during-*` for the query it answers (to `updated`;
`resume-during-duly-made` lands in `assessment-in-progress`, also shown as
"Updated"), after which the querier is re-assigned. A `query-responded` audit
entry records the responder, `siteChanges` and `interimSiteChanges` as JSON
(old and new values per field), `fileReferences`
(`bes-evidence:{fileId}:{filename}`) and `unmatchedInterimSites` (interim
changes that matched no interim site: audited, not applied). The status push
for this move is suppressed (`IStandardLifecycleStrategy.PushesQueryResponseStatus`
is `false` for add-ORS), because the operator journey sent the response and
already holds that status; the later `continue-review` move is pushed as usual.

## Conventions

- A module **must not** depend on another module. If two modules need shared
  behaviour, lift it into the framework (or a clearly shared utility under
  `EprRegisterEnrolManagementBe/Utils`).
- Module DI registrations should use **module-scoped interfaces**
  (`IMyTypePersistence`, not `IPersistence`) to avoid colliding with other
  modules.
- A module's type-specific HTTP routes should namespace themselves under
  `/work-items/<type-id>` so they do not clash with another module's routes.
  Routes keyed by work item id alone (the framework lifecycle routes, and
  the shared ORS `/work-items/{id}/query` and `/continue-review`) are allowed where
  the type is resolved from the item and the service refuses other types.
- Treat `IWorkItemType` as data: no I/O, no DI dependencies. Behaviour
  belongs in service objects registered via `RegisterServices`.
  The exception is a pure validation hook over the payload it is given
  (`RequiredSiteSubmissionFields(site)`, `ValidateSubmissionPayload(payload)`):
  no I/O, no state, no services, so it stays on the type with the rest of
  its configuration.
- Form submissions (state transitions, type-specific payload edits)
  **must** flow through service objects. The framework's `IWorkItemService`
  covers transitions, assignment and notes; module-scoped services should
  follow the same pattern (intent-named methods, return result objects
  rather than raw exceptions).
- A bespoke module endpoint that performs a state change **outside** a
  registered `WorkItemTransition` does not inherit the engine's guards. Such
  a service **must** resolve the same template the engine would, via
  `WorkItemEngineRules.ResolveTemplate`, so an in-flight item is judged by
  the rules it was submitted under. Put every check before any side effect,
  and return the shared failure code rather than a bespoke one — the
  frontend maps a single message per failure reason.
- **A multi-step change belongs behind one call.** Where reaching a
  meaningful outcome takes more than one transition, the module service
  applies them all server-side and the caller makes one request. Declare the
  intermediate transitions `CallerInvocable: false` so that is the only
  route, and accept every intermediate state as a valid entry state so a
  failure part-way through is finished by replaying the same request rather
  than needing a rescue path. RA-410's
  `POST /work-items/re-accreditation/{id}/decision` is the reference case: it
  carries an application from `assessment-in-progress` (or, since the RA-527
  follow-up, a started case still in `assessment-started`) through
  `awaiting-decision` to its determination in one call (RA-527: it now lands
  in the non-terminal `approved-pending-contact` or `rejected-pending-contact`
  and pushes nothing), because two calls left a window in which an
  application stranded in `awaiting-decision` had no call to action to
  discharge it. Step 1 of an approval stamps only the accreditation number;
  the same outcome replays (200, no change) on its pending state and on its
  own final state, as on `main`, and the other outcome is a 409. RA-527's
  `POST /work-items/re-accreditation/{id}/confirm-contact` (step 2) then
  applies the outcome, doing what the old single-step approve or refuse did.
  Every check that could refuse the write (including payload readability)
  runs first; then it pushes `approved` or `rejected` to the operator journey
  (on failure nothing is applied; only `status-push-failed` is recorded),
  then one write moves the item to its terminal state with "Applicant
  contacted" audited. An approval also stops the SLA clock, stamps the
  accreditation start date and year, queues publishing and sends the Decision
  email. A refusal leaves the SLA clock running, as `main` did, and sends no
  email (RA-211).

## Template versioning (RA-94)

Work items live for a long time. Their state machine and detail
templates evolve. Once a work item has been progressed by an assessor under
v1 of a type, the audit history must continue to make sense even after the
team ships v2. The framework solves this by **freezing the template at
submission**.

### Wiring

`IWorkItemTemplate` is the slice of `IWorkItemType` the engine actually
needs at runtime: `States`, `Transitions`, `GetTasksForState(stateId)` and
a `TemplateVersion` string. `IWorkItemType` extends `IWorkItemTemplate`.

`WorkItemTemplateSnapshot` is a sealed, frozen `IWorkItemTemplate` produced
from a live `IWorkItemType` via `WorkItemTemplateSnapshot.Capture(type)`.
`Capture` walks every state, evaluates `GetTasksForState` and stores the
result in an in-memory dictionary so the snapshot does not call back into
the live type after capture.

### Storage

`WorkItem` carries two new fields:

- `TemplateSnapshot` — the captured `IWorkItemTemplate` for the version of
  the type that submitted the work item.
- `TemplateVersion` — a copy of the snapshot's version string for cheap
  filtering and surfaceing on the wire.

Both are populated by `POST /work-items` before the envelope is persisted.

### Engine resolution

`WorkItemService.ResolveTemplate(workItem)` returns the work item's
`TemplateSnapshot` if present, otherwise it falls back to the live
`IWorkItemType` from the registry (so legacy items submitted before this
change continue to work). Every engine operation — action validation,
projection of available actions — runs
against the resolved template, never the live type. As a result, shipping
v2 of a type cannot retroactively change the rules under which an in-flight
v1 work item was being progressed.

### Wire format

`WorkItemResponse` includes `templateVersion`. Clients use it (together
with `typeId`) to pick the correct detail template for the work item.

## Waypoint origin state (RA-410)

The engine normally treats a work item's `StateId` as the whole answer to
*where is this item in its lifecycle?* For most types it is. It comes apart
for a **waypoint state** — a state an item passes through on its way back to
somewhere else, where the question a caller actually needs answered is *back
to where?*

Re-accreditation's `updated` state is the motivating case: an application
queried mid-review lands there once the operator responds. Which stage it
returns to is derivable only from the item's own audit history, so no client
can compute it — and the case management frontend needs it to decide which
call to action to offer. Offering "Duly make" for an application queried out
of `submitted` is right; offering it for one queried out of assessment would
invite a caseworker to send the application backwards.

`IWorkItemOriginStateResolver` is the seam. A module registers one as a
singleton; the engine consults every registered resolver and takes the first
that returns a non-null state id, falling back to `workItem.StateId` when they
all abstain. The result is surfaced as `originStateId` on `WorkItemResponse`
and on each item of the list response — always populated, and equal to
`stateId` for any item not in a waypoint.

This is a **read projection only**. It governs nothing about where the item
actually *is*: available actions, terminality and transition from-state
matching all keep using `workItem.StateId`. Redirecting those would let a
caller invoke an action from a state the item is not in.

Rules for implementations:

- **Return null to abstain**, including for every work item whose `TypeId`
  is not your own. An abstaining resolver is invisible.
- **Be pure.** This runs on every read projection; no I/O.
- **Resolve against the supplied template**, not the live type, so an
  in-flight item is judged by the rules it was submitted under.
- Core must never learn the module's state names. A resolver that throws,
  abstains, or names a state the template does not declare is ignored and
  the engine falls back to `workItem.StateId`.

## Assignment (RA-95)

Work items can be assigned to a user. RA-323 unified caseworker
permissions — every authenticated caseworker can assign or re-assign any
work item to any user, and can unassign; there is no role tier that
restricts assignment to self-assign-only any more. This is enforced (or
rather, not restricted) by `WorkItemService.AssignAsync` / `UnassignAsync`,
which no longer check role membership at all — see ADR-0005: authorization
(including any future assignment-permission tiering) is the frontend BFF's
responsibility, not this backend's.

### Identity from the BFF

The client id auth handler (`ClientIdAuthenticationHandler`)
optionally reads two headers forwarded by the BFF and turns them into
`ClaimsPrincipal` claims:

| Header | Claim |
| --- | --- |
| `x-cdp-user-id` | `user:id` (used by `ResolveActorUserId`) |
| `x-cdp-user-name` | `user:name` |

These are used for audit attribution only (`WorkItem.AuditLog.CreatedBy` /
`CreatedByName` and similar). `x-cdp-user-name` is capped at
`Auth:MaxUserNameLength` (default 2304) characters as sent, because the Admin
UI percent-encodes it: a 256-character Entra display name can encode to 2304. Role membership is not part of the trust
contract — see ADR-0005.

### Storage

`WorkItem` gains four nullable fields:

- `AssignedToId` / `AssignedToName` — the current assignee (snapshot of the
  display name so the UI does not have to look the user up again).
- `AssignedAt` — UTC timestamp of the most recent assignment change.
- `AssignedBy` — id of the user who performed the assignment (for audit).

The Mongo collection has an `assigneeAndSubmitted` index for the common
"my work" / "unassigned" list queries.

### List filters

`GET /work-items` accepts these assignment query parameters:

| Param | Effect |
| --- | --- |
| `assigneeId=<userId>` | only items currently assigned to that user |
| `unassigned=true` | only items with no current assignee |
| `assigned=true` / `assigned=false` | RA-751: items with any assignee / with none |

If `assigneeId` and `unassigned=true` are both supplied, the result is the
union: items assigned to that user OR unassigned. `assigned` must be exactly
`true` or `false` and cannot be combined with either of the other two; the
endpoint answers `400` (ValidationProblem, title `Invalid query`, errors keyed
`assigned`) otherwise. `archived` is validated the same way.

### Read-only callers (RA-751, RA-752)

The Admin UI (`epr-register-enrol-admin`) is a read-only caller. It may call
these and nothing else:

| Route | Opened by | Admin UI use | What it gets |
| --- | --- | --- | --- |
| `GET /work-items` | RA-751 | Case management search | Projected items (below) |
| `GET /work-items/re-accreditation/states` | RA-751 | State names and push kinds for search | Same as every caller |
| `GET /work-items/{id}` | RA-752 | Work item page: Document tab and Regulator view | The full `WorkItemResponse`, same as every caller |
| `GET /work-items/re-accreditation/{id}/prior-year` | RA-752 | Work item page: Regulator view's prior-year section | Same as every caller |

From `GET /work-items` it gets a projected item, `{ id, typeId, stateId,
lastModifiedAt, assignedToId, assignedToName, payload: { applicationReference,
operatorOrganisationId, organisationName, site?: { selected } } }`: no
submitter, no contact details, no other payload. `site` (RA-947) is present
only when the item's payload has a site with a boolean `selected` flag (the
ORS in-year change types), so the Admin UI can label an ORS approved or
registered; it carries nothing else of the site. Other callers get the
full item. A projected payload field stored as a non-string value comes
back `null` for that item, logged at Error with the work item id and field
name, and the rest of the page still returns.

`GET /work-items/{id}` is not projected: RA-752 AC08 has the Document tab show
the work item as JSON with its payload, notes and audit log (`status-push-*`
entries included), and AC10 has the Admin UI mask names and email addresses
when it shows them. The response carries no `templateSnapshot`, `version` or
raw `slaClock`.

Both RA-752 routes answer every caller the same way, with ProblemDetails
carrying an `errorCode` so a caller never has to read a bare `404` as "no
such thing" when it may be a route or proxy miss:

| Route | Case | Status | `errorCode` |
| --- | --- | --- | --- |
| `GET /work-items/{id}` | No work item with that id | `404` | `work-item-not-found` |
| `.../prior-year` | No work item with that id | `404` | `work-item-not-found` |
| `.../prior-year` | No prior year: no ReEx identifiers, identifiers but no year, or ReEx holds no matching accreditation | `404` | `prior-year-not-found` |
| `.../prior-year` | ReEx could not answer | `502` | `reex-unavailable` |
| `.../prior-year` | Not a re-accreditation item, or an unparseable payload | `400` | none |

The operator backend sends `accreditationYear` on every submission, so an item
with no year was created through management-fe's create form, which collects
the ReEx identifiers (RA-448) but no year: it has no prior year, logged at
Information, and ReEx is not called. An item with only `accreditationYear`
(stored before `previousAccreditationYear` existed) is looked up for
`accreditationYear - 1` with a Warning each time, until stored items are
backfilled with `previousAccreditationYear`.

"ReEx could not answer" is a request failure, a timeout (the ReEx client gives
up after 4s, inside management-fe's 5s), a 401/403 or other non-404 status, an
unreadable body, or a `404` without ReEx's own "organisation not found" error
(for example a wrong `ReExApi:BaseUrl` path). The ReEx client logs the cause
at Error; the endpoint adds one Information line with the work item id.

Every other route it calls is refused with `403` and logged at Error,
including `GET /work-items/re-accreditation/{id}/recommendation`, which
neither the Admin UI nor management-fe's work item page reads. A method the
route doesn't map (`PUT`/`DELETE` on `/work-items/{id}`, `POST` on
`.../prior-year`, or `HEAD`) is `405` from routing, with no refusal log. An id
that is not a GUID matches no route, so it is `404`, not `403`.
An endpoint opens itself to read-only callers with
`RequireAuthorization(CallerAccessPolicies.ReadOnlyCallerAllowed)`; a plain
`RequireAuthorization()` keeps them out. See
[ADR-0010](adr/0010-read-only-admin-ui-caller.md).

An endpoint only the operator backend may call uses
`RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly)` (RA-600,
ADR-0006). It passes a caller whose `clientId` is the operator backend's
(`Auth:BackendClientId`, default `epr-register-enrol-backend`) or, where test
organisations are enabled (never prod), the mgmt-tests suite's, which stands in
for the backend (ADR-0009). Every other caller, management-fe included, is
`403`: a read-only caller is logged at Error as above, any other at Warning.
There are three such routes. `PUT /work-items/ors-ids` (RA-867) corrects the ORS
IDs work items hold, as the last step of a Reg-Accred ORS ID alignment, made
while the backend's own transaction is still open. Each listed work item names
its sites as `{siteId, fromOrsId, toOrsId}`: a re-accreditation item's sites are
in `payload.overseasSites.sites`, matched by `siteId` as a string; an in-year
site item's one site is in `payload.site`, matched by its ORS ID alone (the
backend may since have changed the id it holds for it). A site not on a work
item has nothing to change. Every work item is read and checked first; if any is
missing or has a site holding neither its from nor its to ID, the answer is `409`
`ors-id-correction-refused`, nothing is written, and `workItems` gives each one's
outcome (`not-found`, `conflict`, or `not-applied` for the rest). `toOrsId` is any
non-blank value up to 50 characters, so a correction can be put back. Otherwise
each work item is written in one update guarded on its version and on each
position still holding the site and ID read there (`CorrectPayloadPathsAsync`) with one `ors-ids-corrected` audit entry (details
`reason`, `source`, `siteCount`, `sites.N.siteId|siteName|country|from|to`), in
any state and without changing it. A site already on its to ID is left alone, so
a resend is `200` with every item `unchanged`. A concurrent write is retried
three times; only such a race can part-apply a batch, and the `409` then marks
the items that were `updated` so the backend can reverse them. A request may carry
a `requestId`, recorded in the audit entry, and a put-back sets `reversalOf` to the
`requestId` it undoes: the audit entry is then named "ORS ID correction put back"
with a `reversalOf` detail, and every work item the put-back finds already correct
is marked (`ReversedOrsIdRequests`, in a version-guarded write), so a slow original
that lands afterwards re-reads the item and applies nothing. An in-year item the
request names through more than one site holding its ID is a `conflict`. The route
needs a user (`401` `user-required`).

`PUT /work-items/interim-site-numbers` (RA-872) renumbers the interim sites work
items hold after the backend's domain model migration renumbered them (`SN-0101`
becomes `003`). Unlike the ORS ID correction it is sent outside the backend's
transaction, retried until each work item settles, so each work item stands alone:
one that is missing or cannot be renumbered is reported and the others are still
written. Each listed work item names its interim sites as `{siteId,
fromSiteNumber, toSiteNumber}`, found by `siteId` (compared as a string) wherever
the item holds them: the `interimSites` list and the `interimSite` mirror, under
`payload.site` (in-year) or each of `payload.overseasSites.sites` (re-accreditation).
An interim site id is only unique within one application, so it is only looked for
on the work items named. Outcomes: `updated`; `unchanged` (every site already on
its new number, so a resend changes nothing); `skipped-closed` (the item is in a
terminal state and `InterimSiteRenumbering:IncludeClosed` is off; default on);
`not-found`; and `conflict` (a site holds neither number, or the item kept changing
over three version-guarded attempts). For those two nothing is written on that
item, and the answer is `409` `interim-site-renumbering-not-settled` with each
item's outcome; otherwise `200`. A requested site the item does not hold at all is
left alone, the held ones are still written, and its id is listed in the outcome's
`notHeldSiteIds` for the backend to log: work items are snapshots and the backend
sends an ORS's current interim sites to every item that covered it, so a site added
or removed since, or on an ORS the item never selected, is expected.
Each item that changes is written in one update guarded on its version and on each
position still holding the id and number read there (`CorrectPayloadPathsAsync`),
with one `interim-site-numbers-renumbered` audit entry ("Interim site numbers
renumbered"; details `reason`, `source`, `requestId`, `siteCount`,
`sites.N.siteId|siteName|from|to`), without changing its state. The route needs a
user (`401` `user-required`); the backend sends "Domain model migration".

`POST /work-items/re-accreditation/off-service-imports` (RA-930) records a 2027
accreditation that was reviewed and approved off service, which the backend's
RA-930 migration imports from Re/Ex. It goes through `IWorkItemService.ImportAsync`,
which creates the work item as `SubmitAsync` does (the replay check on
`operatorApplicationId`, the application and submission references, the
`work-item-submitted` birth entry) but in the state it was decided in, here
`approved`, with an `imported-off-service` entry ("Imported: approved off service";
details `reason`, `source`, `accreditationId`, `accreditationStartDate`,
`accreditationYear`) after the birth entry, and runs no post-action hook: the
operator is not emailed, nothing is pushed back to the backend, no accreditation
number is minted and no nation is routed, because the decision was made and told to
the operator elsewhere. The payload is the backend's submission payload, stamped
with `accreditationId`, `accreditationStartDate`, `accreditationYear` (the start
date's year), `paymentReference` `OFF-SERVICE-IMPORT` (no fee was taken through the
service) and `nation` by its canonical name. Because no routing hook runs, the
nation must be given and known (`400` `nation-invalid`). A resend for the same
`operatorApplicationId` hands back the first work item (`200` `already-imported`)
and writes nothing. The route needs a user (`401` `user-required`).
`docs/diagnostics/ra930-off-service-imports.js` lists the imported work items and
flags any that is not approved, lacks its number or start date, was emailed, or
shares its number with another import.

The third is `POST /work-items/{id}/card-payment`, which records a
confirmed GOV.UK Pay card payment on a charged work item. If the item is not
yet duly made and has no payment date, its payment date becomes the UK day it
was paid; otherwise the payment is recorded and the date left alone. A repeat
of the same payment is `200` and changes nothing. An incomplete body is `400`
`card-payment-incomplete`; an amount that isn't the work item's charge is `400`
`card-payment-amount-mismatch`; a work item type that takes no charge is `400`;
an unknown id is `404`; a different card payment on an item already paid by
card, or repeated concurrent writes, is `409`.

`GET /work-items` also takes `q` for the Admin UI: at most 100 characters
after trimming, sent once; otherwise `400` (errors keyed `q`).
`accreditationNumber`, `registrationNumber` and `operatorOrganisationId`
(RA-755) are each sent at most once, are not blank, are at most 50
characters after trimming and, once trimmed, have no control characters
(so a trailing line feed is trimmed away, one inside the value is refused);
otherwise `400` (errors keyed by the parameter). A blank value is refused
rather than ignored, because dropping the filter would answer with every
work item. Values are not format-checked, so an id of an older shape still
matches. `sort` and `dir`
must each be sent at most once. These client mistakes are logged at Warning.

`GET /work-items/re-accreditation/states` returns
`{ typeId, templateVersion, states: [ { id, displayName, isTerminal, operatorJourneyPush } ] }`
in workflow order. `operatorJourneyPush` is `status` (a move onto the state is
pushed to the operator backend's status endpoint as `toStateId`), `query`
(sent by the query push), `none` (never pushed) or `partial` (some routes in
push and some do not: `awaiting-decision`, where `submit-for-decision` is not
pushed but `continue-review-during-decision` is). Each is derived per action
from the transitions into the state: `query` from the actions
`ReAccreditationQueryPushHook` pushes on, `status` from
`StandardStatusPushHook.IsActionStatusPushed`. The operator
backend maps each state id to the Legacy `ApplicationStatus` it should hold
(`CaseManagementStatusMapping.StatusPush`, served at
`GET /admin/case-management-status-mapping`). The Admin UI labels and filters
every in-year change type's items with these states too, because each uses
the Standard workflow's states; `InYearChangeStatesTests` pins that they match.

### Endpoints

Read-only callers (the Admin UI, ADR-0010) are refused with `403` on every
endpoint below; "any authenticated user" means any caller that is not
read-only.

```
POST /work-items/{id}/assign
  Body: { "assigneeId": "<userId>", "assigneeName": "<display name>" }
  Authorization: any authenticated user except a read-only caller (403,
                 ADR-0010); backend enforces the self-assign-only rule
                 for non-`assign` callers.

POST /work-items/{id}/unassign
  Body: (none)
  Authorization: caller must hold the `assign` role.
```

Both endpoints are idempotent: assigning an item to its current assignee
or unassigning an already-unassigned item returns the existing state with
no audit churn.

## Notes (RA-96)

Every work item carries an append-only list of free-text **notes** —
short narratives an assessor records to explain context or decisions.
Notes are framework-level so every type behaves identically; modules do
not opt in.

### Storage

`WorkItem.Notes` is a `List<WorkItemNote>` persisted inline on the work
item document. A `WorkItemNote` carries:

| Field | Purpose |
| --- | --- |
| `Id` | Server-generated GUID. |
| `Text` | Note body. Trimmed at write; rendered verbatim by clients (templates must escape). |
| `CreatedAt` | UTC timestamp set by `WorkItemService` from the injected `TimeProvider`. |
| `CreatedBy` | Snapshot of the actor's user id (`user:id` claim, falling back to the client id). |
| `CreatedByName` | Snapshot of the actor's display name (`user:name` claim) at write time, so the audit narrative survives directory changes. |

Notes are stored in insertion order. The wire projection in
`WorkItemResponse.Notes` is sorted **newest-first** so a UI can render
without re-sorting.

### Endpoint

```
POST /work-items/{id}/notes
  Body: { "text": "<note body>" }
  Authorization: any authenticated user except a read-only caller (403,
                 ADR-0010); notes are an audit narrative, with no role
                 gate beyond that.

  Validation:
   - `text` required, non-blank, ≤ WorkItemService.MaxNoteLength (4000)
     characters. Server trims leading/trailing whitespace before storing.

  Returns: the updated WorkItemResponse (with the new note included
  newest-first under `notes`).
```

### Conventions

- **Append-only.** The framework deliberately does not expose edit or
  delete endpoints — notes are part of the audit trail.
- **No module-specific note types.** If a module needs structured per-note
  metadata, lift the requirement into the framework rather than modelling
  it on the payload.
- The note's author identity is **always** snapshotted on write. Do not
  rely on `CreatedBy` being a live foreign key into a user directory.

## Audit log (RA-97)

### Single source of truth

`WorkItem.AuditLog` (the per-document, append-only list described below) is
the **single authoritative audit trail** for every work item. There is no
parallel database or external audit store. The console-only
`AuditLogger`/`logger.Audit(...)` helper that previously emitted a second,
in-memory-only stream of audit events has been retired — it left no durable
record (lost on log rotation) and produced two divergent histories for the
same mutation. Service operational logs at `LogInformation` describe what
the engine did for support purposes, but the auditable record lives on the
work item itself.

### Mechanism

Every state-changing engine call (`SubmitAsync`, `CompleteTaskAsync`,
`ApplyActionAsync`, `AssignAsync`, `UnassignAsync`, `AddNoteAsync`)
automatically appends a `WorkItemAuditEntry` to `WorkItem.AuditLog` on
success. The framework owns this — modules do not opt in and cannot opt
out, so every type inherits an identical audit trail. The submission entry
is the work item's birth event: it is appended to the in-memory document
before the single `CreateAsync` call so the new document and its first
audit entry land in storage together.

### Storage

`WorkItem.AuditLog` is a `List<WorkItemAuditEntry>` persisted inline on
the work item document. An entry carries:

| Field | Purpose |
| --- | --- |
| `Id` | Server-generated GUID. |
| `Action` | Stable machine id of the action: `work-item-submitted`, `action-applied`, `assigned`, `unassigned`, `note-added`. Modules append their own alongside these (e.g. `accreditation-issued`, `sla-clock-stopped`). |
| `ActionDisplayName` | Human-readable description (e.g. `Action applied`). |
| `Details` | `Dictionary<string, string?>` of contextual fields per action: `typeId`/`stateId`/`templateVersion` (submission); `actionId`/`actionDisplayName`/`fromStateId`/`toStateId`; `assigneeId`/`assigneeName`/`previousAssigneeId`/`previousAssigneeName`; `previousAssigneeId`/`previousAssigneeName`; `noteId`. |
| `CreatedAt` | UTC timestamp from the injected `TimeProvider`. |
| `CreatedBy` | Snapshot of the actor's user id (`user:id` claim, required — mutations without it are rejected with 401). |
| `CreatedByName` | Snapshot of the actor's display name (`user:name`) at write time. |

### Wire format

`WorkItemResponse.AuditLog` is sorted **reverse-chronologically (newest-first,
RA-568)** so a UI renders the most recent activity at the top of the
timeline without re-sorting.

### Conventions

- **Append-only.** No edit / delete / clear endpoints — the log is the
  audit trail.
- **Failures never write.** Idempotent no-ops (e.g. re-assigning to the
  same user, unassigning an already-unassigned item, re-recording a decision
  that has already been made) and validation / authorization rejections do
  **not** append an entry. This keeps the timeline meaningful.
  One deliberate exception (RA-800): saving the same valid-from date appends
  `valid-from-changed`, with equal previous and new dates, because the
  regulator's reason is part of the audit trail.
- **No module-specific entry shape.** If a module needs richer details,
  extend the framework's `Details` keys rather than introducing a parallel
  audit channel.
- **Snapshot identity at write time.** `CreatedBy` / `CreatedByName` are
  not live foreign keys — the audit narrative survives directory changes.

## In-year change emails (RA-658)

`InYearChangeNotificationHook` (`WorkItems/InYearChanges`) sends the GOV.UK
Notify emails of an in-year ORS change (add, new, update and withdraw ORS) and
records each through `WorkItemNotificationSender`, which the re-accreditation
hook also uses. It is registered by each of the four ORS modules
(`AddInYearChangeNotifications`, once however many ask) and only while
`Notify:Enabled` is on. The hook acts on the four ORS type ids only. The tonnage
band upgrade (RA-840) has its own `TonnageBandUpgradeNotificationHook`, with its
own seven template keys and triggers, below.

| Event | Template key | To |
|---|---|---|
| Submitted | `InYearSubmitted` | the submitter (`submittedBy.email`) |
| Submitted | `InYearRegulatorSubmission` | the nation's regulator mailbox |
| `query-during-*` | `InYearQueried` | the submitter |
| `resume-during-*` | `InYearQueryResponse` | the regulator mailbox |
| `duly-make`, `duly-make-during-query` | `InYearDulyMade` | the submitter |
| `sla-extend` | `InYearSlaExtended` | the submitter |
| `confirm-contact-approved`, add, new or update ORS | `InYearApproved` | the submitter |
| `confirm-contact-approved`, withdraw ORS | `InYearWithdrawn` (instead of the approval) | the submitter |
| `confirm-contact-rejected` | `InYearRefused` | the submitter |
| assigned, reassigned, unassigned | `InYearOfficerAssignment` | the regulator mailbox |

- The decision emails go with confirm contact, not the determination before it.
- A submission of several sites is several work items. Its two submission
  emails are sent once, for the first item by application reference, list every
  site (`site_details`) and are recorded on every item of the submission.
- Valid from and valid to: an approved add, new or update ORS shows its
  effective date as valid from and 31 December of its accreditation year as
  valid to; a withdrawal shows its effective date (the last day the ORS is
  accredited) as valid to. Only the email says so: nothing stores that end date.
- The templates are the ones in the Notify folders "Operator- ORS" and
  "Regulator-ORS", keyed in `Notify:Templates` with a switch each in
  `Notify:TriggersEnabled`. They ship switched **off**: turn each on per
  environment once `NotifyLiveTemplateContractTests` passes against the live
  template, because Notify rejects a send with a missing or a surplus
  placeholder. `NotifyTemplateContract` holds the placeholder names the hook
  sends.
- `portal_link` is `OPERATOR_SERVICE_BASE_URL`; `work_item_link` is built from
  `CASE_MANAGEMENT_BASE_URL`.
- **Tonnage band upgrade emails (RA-840).** `TonnageBandUpgradeNotificationHook`
  (`WorkItems/TonnageBandUpgrade`) sends the templates in the Notify folders
  "Operator- Tonnage" and "Regulator- Tonnage". It is registered by the tonnage
  module through `AddInYearChangeNotifications`, and acts on the tonnage type id
  only. Both hooks build the notification through `InYearWorkItemNotifications`.

  | Event | Template key | To |
  |---|---|---|
  | Submitted | `TonnageSubmitted` | the submitter |
  | Submitted | `TonnageRegulatorSubmission` | the nation's regulator mailbox |
  | `duly-make`, `duly-make-during-query` | `TonnageDulyMade` | the submitter |
  | `sla-extend` | `TonnageSlaExtended` | the submitter |
  | `confirm-contact-approved` | `TonnageApproved` | the submitter |
  | `confirm-contact-rejected` | `TonnageRefused` | the submitter |
  | assigned, reassigned, unassigned | `TonnageOfficerAssignment` | the regulator mailbox |

  Each has its own switch in `Notify:TriggersEnabled`, shipped off. The assignment
  email says `assigned to <name>`, `reassigned to <name>` or `unassigned`, and
  names the officer who made the change. The approval email carries no date.
- **Approval date (RA-840 AC08).** When confirm contact approves a tonnage band
  upgrade, the `applicant-contacted` audit entry also records `approvalDate`
  (`yyyy-MM-dd`, the system date). management-fe shows it as "Approval date". A
  strategy opts in with `RecordsApprovalDate`; every other type records none.
- Every notification entry carries `templateKey`, `templateId`, `reference`,
  `recipientRole` (`operator` or `regulator`), `lifecycleEvent` and `status`
  (`accepted`, `failed` or `skipped`). A sent one adds `recipient`,
  `providerMessageId`, `emailSubject` and `emailBody` (Notify's rendering of the
  email); a failed one adds `errorMessage` or `reason`.

## Seeding

Modules may ship demo data by registering an `IWorkItemSeeder`.
`WorkItemSeederHostedService` runs every registered seeder once at startup,
gated on `WorkItems:SeedOnStartup` (default `false`, so tests never touch
Mongo during host startup).

### Insert-only, by deterministic id

Each seeded item gets a deterministic `Id` from
`WorkItemSeed.DeterministicId(typeId, seedKey)`, and is written through
`IWorkItemPersistence.CreateIfAbsentAsync`. That makes seeding idempotent and
safe against a multi-instance rollout: the first writer wins and every loser
is swallowed as a duplicate-key no-op.

**It inserts; it never updates.** This is the property to internalise, because
it has one consequence that reliably costs someone an afternoon:

> Changing the *contents* of an existing seed item is invisible to any
> database that has already seeded it — local volumes, shared dev, and any
> e2e stack with a persistent volume. Only a brand-new `seedKey` reaches
> them.

The failure mode is nasty because it doesn't look like a seed problem. The
backend is correct, the frontend is correct, and the e2e suite fails
asserting against fixture values that only exist in the new seed — so the
evidence points at whichever repo the assertion lives in. RA-292 lost a run
to exactly this.

So, when changing seed data:

- **Adding a new fixture?** Use a new `seedKey`. It lands everywhere on the
  next boot regardless of what's already stored.
- **Changing an existing fixture's contents?** Everyone with a warm volume
  keeps the old one. Either use a new `seedKey` instead (preferred — it makes
  the change reach real environments), or write an `IWorkItemMigration` if
  the existing documents genuinely need rewriting.
- **Running e2e locally against a seed change?** `docker compose down -v`
  first. Without the `-v` the volume survives and you test the old fixture.

This is deliberate, not a defect: seeds that silently mutated under a running
environment would be far worse than seeds that only ever appear. The
`ReAccreditationSeeder` RA-292 fixture is the worked example — it got its own
`seedKey` rather than enriching `full-payload-verification` precisely so it
would reach already-seeded environments. RA-434's `additional-information-exporter`
fixture is the same pattern applied a second time: it needed its own new
`seedKey` because it exercises a shape (`wasteProcessingType: "exporter"`
with no `siteAddress`) that no existing fixture covers.

### In-year change demo data and seeded references (RA-863)

Each ORS module (add, new, update and withdraw overseas site) registers an
`InYearChangeSeeder` for its own type, and each yields its share of
`InYearChangeSeedData` (`WorkItems/InYearChanges/InYearChangeSeeder.cs`).
That data is nine 2026 submissions from five exporters across all four
nations. Each one is split the way `WorkItemService.SubmitPerSiteAsync` splits
a real one: one `submitted` work item per site, sharing the request's fields,
`submissionReference` and `submissionSize`, each with its own
`applicationReference`. Every type and variant is covered: add (registered,
charged), new ORS (registered and free, or approved and charged), update
(approved or registered) and withdraw (approved). Some submissions hold one
type and others mix types. Two re-accreditation fixtures (`acme-recycling`,
`northern-plastics`) also carry a one-item submission reference.

Seeded references never collide with generated ones because they come from
reserved blocks (`WorkItemSeed.SubmissionReference` /
`InYearChangeReference`). Submission references start at
`SUB-{yyyy}-9001` and in-year change references at `IYC-ORS-{yyyy}-9001`
(`90001` before RA-497 made the sequence 4 digits; seed items already stored
keep theirs, because seeding only inserts missing ids). The generators count up
from 1 per year, so a database reaches these blocks only after 9,000
submissions, or 9,000 in-year changes of one code, in one year. No
counter has to move. A database that already holds real submissions also
takes the new seed items on its next boot without any reference being
shared, so these items need no volume reset. Seeded `operatorRequestId`s
start with `seed-`, so a real request can never replay onto one.

The tonnage band upgrade module (RA-497) registers its own
`TonnageBandUpgradeSeeder`: three 2026 requests (England, Wales, Scotland;
reprocessors and an exporter), each one `submitted` work item with no site, as
`WorkItemService.SubmitAsync` stores one. Its submission references start
`SubmissionOrdinalOffset` (100) places into the seed block (`SUB-{yyyy}-9101`),
clear of the ORS seed's, and its references start at `IYC-TON-{yyyy}-9001`.

### End-to-end test fixtures (RA-000): reset, not insert

A second, separate hook covers fixtures the mgmt-tests journey suite needs but
cannot create through the API. Modules register an
`ITestOrganisationFixtureSeeder`, which returns whole BSON documents with
fixed `_id`s on `e2e-` test organisations. `TestOrganisationFixtureHostedService`
writes them through `IWorkItemFixtureStore.ResetAsync`, which is implemented by
`WorkItemPersistence` (so the collection still has one writer) and is deliberately
not on `IWorkItemPersistence`. It **replaces** each fixture on every boot, so a
fixture is always pristine and content changes always reach every database.
Raw BSON lets a fixture carry elements `WorkItem` no longer declares, such as
a legacy template snapshot.

`WorkItemModuleExtensions.AddWorkItemSeeders` registers it alongside the demo
seeder (Development + `WorkItems:SeedOnStartup`, the compose stack) and, on
its own, wherever `TestOrganisations__Enabled` is on (CDP test). The demo set
never runs outside Development, and prod can reach neither: startup refuses
`TestOrganisations__Enabled` there. The re-accreditation fixtures are in
`ReAccreditationTestOrganisationFixtures`.

## Example: re-accreditation module (RA-98)

Reference implementation that demonstrates the framework's "one folder + one
registration line" promise. All files live under
`EprRegisterEnrolManagementBe/WorkItems/ReAccreditation/`:

| File | Role |
| --- | --- |
| `ReAccreditationType.cs` | Re-accreditation's case type configuration (RA-739): label "Re-accreditation", no category, not split per site (its single work item still gets a submission reference), and the Standard workflow (`WorkItems/Workflows/StandardWorkflow.cs`, shared so other types can reference it). That workflow declares the states (`submitted`, `duly-made`, `assessment-started` (RA-527 follow-up: started, still displayed "Duly made"), `assessment-in-progress`, `awaiting-decision`, `queried`, `updated`, `approved-pending-contact` / `rejected-pending-contact` (RA-527: determined, applicant not yet contacted), terminal `approved` / `rejected` / `withdrawn`) and the transitions between them. `duly-make`, `submit-for-decision`, `make-determination-approved` / `-rejected`, `confirm-contact-approved` / `-rejected`, `query-during-*` (RA-000), `resume-during-*`, `continue-review-during-*` and the moving `sla-extend` (below) are declared `CallerInvocable: false` — each is reachable only through the module service that resolves it server-side. Template version v19 (RA-000): the five `query-during-*` declarations (`-duly-making` from `submitted`, `-duly-made` from `duly-made`, `-assessment` from `assessment-in-progress` and `assessment-started`, `-decision` from `awaiting-decision`) are not caller-invocable, so only `ReAccreditationQueryService` (`POST /work-items/re-accreditation/{id}/query`) applies them, with its self-assign, `currentQuery` stamp and `application-queried` audit entry; the generic action endpoint returns `400` for them and they are not in `availableActions`. Since v18 (RA-527 follow-up): `start-assessment` targets `duly-made` → `assessment-started`, the only transition into that state, so starting a case keeps it "Duly made" on both sides. Its four exits reuse existing action ids with a second from-state: `submit-for-decision` → `awaiting-decision` (a second declaration, reached only through `/decision`), `query-during-assessment` → `queried`, `withdraw-during-assessment` → `withdrawn`, and `sla-extend` → `assessment-in-progress` — a real move, unlike the `assessment-in-progress` and `queried` self-loops, which `SlaService` applies in the same write as the deadline change (resolving the template via `WorkItemEngineRules.ResolveTemplate`), so the case becomes "Updated". Only the deadline change (`POST /work-items/{id}/sla/extend`) applies that move: `POST /work-items/{id}/sla/override` (no Case Management UI or caller since RA-572) only rewrites the clock, never changes state and never pushes, so an override on a started case leaves it "Duly made". Deliberately left so while override is retired; if it is ever reinstated, it should apply the same move. |
| `ReAccreditationLifecycleStrategy.cs` | Re-accreditation's opt-in to the Standard-workflow lifecycle, registered once with `AddStandardLifecycle`; its status push hook (`StandardStatusPushHook`) pushes each applied transition's target state to the operator journey, except a *move* (self-loops are never excluded) onto `queried`, `withdrawn`, either pending-contact state or (RA-527 follow-up) `assessment-started`, plus the decision actions whose push is owned by the confirm-contact service and (RA-884) `close-query-for-determination`, which the log-decision service pushes. A start therefore pushes nothing and writes no `status-push-*` entry, so the operator stays DulyMade; a deadline change from `assessment-started` pushes `assessment-in-progress` (Updated). |
| `ReAccreditationAssessmentStartedSnapshotMigration.cs` | v18 snapshot migration, registered straight before the v19 one. Adds `assessment-started` (after `duly-made`) to every re-accreditation case's frozen snapshot, retargets `start-assessment` and adds the four exits. Writes only `TemplateSnapshot` and `TemplateVersion` — it never moves a case, so a case already in `assessment-in-progress` stays "Updated" — and skips an item whose snapshot already matches. |
| `ReAccreditationQueryDeterminationSnapshotMigration.cs` | v20 snapshot migration (RA-884), registered last of the snapshot migrations so it sets the final version. Adds `duly-make-during-query` and `close-query-for-determination` (both `CallerInvocable: false`) to each case's frozen snapshot (`StandardQueryDeterminationSnapshotMigrationBase`, shared with add-ORS v4, ORS update v3, new ORS v2, ORS withdrawal v2 and tonnage band upgrade v2). |
| `ReAccreditationQueryNotCallerInvocableSnapshotMigration.cs` | v19 snapshot migration (RA-000). Sets `CallerInvocable: false` on every `query-during-*` declaration in each case's frozen snapshot, so the generic action endpoint (which checks the item's own snapshot) rejects them for cases submitted before v19 too. Writes only `TemplateSnapshot` and `TemplateVersion` and skips an item with no caller-invocable `query-during-*` declaration. The v18 migration treats the v19 form of its `query-during-assessment` declaration as already present, so the two never undo each other. |
| `ReAccreditationFreshQuery.cs` | RA-000: checks `payload.currentQuery` is complete and was stamped inside the time window of the `query-during-*` transition a post-action hook is handling: `raisedAt`, non-empty `sections` and a non-null `reason` are present, and `raisedAt` lies between the item's previous `action-applied` entry (or `SubmittedAt`) and this transition's own. `currentQuery` is never cleared, so a stale stamp is always older than the `resume-during-*` that took the item out of `queried`. A window is not proof the stamp came from the request being handled, and it has two known gaps: (a) overlapping queries on one item — the stamp is an unversioned payload write that does not check state and the transition is applied after it, so both requests' stamps can land in the window and the winning transition pushes and emails whichever was written last (this race predates RA-000); (b) clock skew — the lower bound is a `CreatedAt` another pod may have written, so if that pod's clock runs ahead a genuine query fails the check and the item ends `queried` with nothing pushed or emailed, recorded only by the Error log and `query-push-failed` / `notification-failed`. `ReAccreditationQueryPushHook` and the Queried email in `ReAccreditationNotificationHook` both use it: without a fresh query (or with an unreadable payload) they send nothing, log at Error and record `query-push-failed` / `notification-failed` with a `reason`. |
| `Models/ReAccreditationPayload.cs` | Module's interpretation of the free-form `WorkItem.Payload` (organisation name, registration number, materials handled, previous accreditation year, compliance issues reported). |
| `IReAccreditationDecisionService.cs` / `ReAccreditationDecisionService.cs` | Module-scoped service object showing where type-specific business logic lives. Pure recommendation function (`approve` / `reject` / `more-info-needed`) over the payload. |
| `Endpoints/ReAccreditationStatesEndpoint.cs` | RA-751: `GET /work-items/re-accreditation/states` — the template's states with their display names, terminal flags and operator-journey push kind. Open to read-only callers. |
| `Endpoints/ReAccreditationEndpoints.cs` | Maps `GET /work-items/re-accreditation/states` (above); `GET /work-items/re-accreditation/{id}/prior-year`, live prior-year data from ReEx (status codes above; open to read-only callers since RA-752); and `GET /work-items/re-accreditation/{id}/recommendation`, which fetches the work item, deserialises the payload via `WorkItemPayloadConverter`, calls the decision service and returns `{ recommendation, rationale }`. |
| `IReAccreditationChangePaymentDateService.cs` / `ReAccreditationChangePaymentDateService.cs` / `ReAccreditationChangePaymentDateValidator.cs` | RA-576: `POST /work-items/re-accreditation/{id}/change-payment-date` with body `{ paymentDate, reason }` corrects the payment date entered at duly making. One `ReplaceAsync` edits `payload.paymentDate` and appends an `action-applied` audit entry (`actionId=change-payment-date`, `previousPaymentDate`, `paymentDate`, `reason`). `StateId` and `SlaClock` are not changed and no hooks run, so status and "Due on" stay as they were. Allowed in any non-terminal state (repeat edits included); terminal items and items with no payment date get 409. 400 codes: the duly-making `payment-date-*` codes (`field: paymentDate`) plus `payment-date-reason-required` / `payment-date-reason-too-long` (`field: reason`, max 200 words). |
| `IReAccreditationResumeService.cs` / `ReAccreditationResumeService.cs` / `ReAccreditationResumeValidator.cs` | `POST /work-items/re-accreditation/{id}/resume-from-query`, called by the operator backend when the applicant responds to a query: applies the matching `resume-during-*` transition and appends a `query-responded` audit entry. RA-766 (permanent): the body may carry `chargeAmountPence` (400 if negative). When it is sent and differs from the stored value, it is saved to the top-level `payload.chargeAmountPence`, so the duly-making page shows the charge as recalculated after the query, and the `query-responded` entry records `previousChargeAmountPence` and `chargeAmountPence`. |
| `ReAccreditationModule.cs` | Glue: exposes the type, registers the decision service in DI, mounts the endpoints. |

Wired into the application by a single line in `Program.cs.ConfigureWorkItems`:

```csharp
services.AddWorkItemModule<ReAccreditationModule>();
```

The workflow diagram these states and transitions follow is referenced in
RA-85. The module inherits the
framework's audit log automatically — see `ReAccreditationLifecycleTests` for
a happy-path walk from `submitted` → `approved` that asserts every step is
captured.
