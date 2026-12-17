# EPR Register Enrol Management Backend

A .NET 10 backend API for the EPR Register case management service. Built
from
[cdp-dotnet-backend-template](https://github.com/DEFRA/cdp-dotnet-backend-template).

The backend exposes a JSON HTTP API and persists data in MongoDB. It is
designed to run alongside the
[`epr-register-enrol-management-fe`](../epr-register-enrol-management-fe/)
service.

- [Requirements](#requirements)
- [Local development](#local-development)
- [Running with Docker Compose](#running-with-docker-compose)
- [Endpoints](#endpoints)
- [Authentication](#authentication)
- [Configuration](#configuration)
- [Testing](#testing)
- [Frontend integration](#frontend-integration)
- [SonarCloud](#sonarcloud)
  - [Running the SonarCloud scan locally](#running-the-sonarcloud-scan-locally)
- [Licence](#licence)

## Requirements

- [.NET SDK 10.0](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Docker](https://www.docker.com/) and Docker Compose (for the Docker workflow)
- [MongoDB 7+](https://www.mongodb.com/docs/manual/installation/) running
  locally on `mongodb://127.0.0.1:27017` as a replica set (or use the Docker
  Compose stack, which runs one)

## Local development

Restore and run the API directly with `dotnet`:

```bash
dotnet restore
dotnet run --project EprRegisterEnrolManagementBe --launch-profile EprRegisterEnrolManagementBe
```

The API listens on `http://localhost:8085`. Verify it is up:

```bash
curl http://localhost:8085/health
```

Outside the Production environment (or with `Swagger__Enabled=true`) the
Swagger UI explorer is available at <http://localhost:8085/swagger>.

The explorer ships with a dev-only **"Authenticate as:"** dropdown in the
topbar that mirrors the BFF's stub login fixtures
(`stub-caseworker-1`, `stub-caseworker-2`, `stub-caseworker-3`). Pick a
user and every "Try it out" call will be sent with the three CDP trust
headers (`x-cdp-client-id`, `x-cdp-user-id`, `x-cdp-user-name`)
for that user. The selection persists in the browser's `localStorage`.
Picking "— anonymous —" clears it.

> The cURL preview Swagger UI shows in the response panel is generated
> *before* the request is sent and does **not** include the headers
> attached by the picker. The actual XHR over the wire does — check the
> server response, not the cURL snippet, to confirm authentication.

The MongoDB connection is configured in
[`EprRegisterEnrolManagementBe/appsettings.Development.json`](EprRegisterEnrolManagementBe/appsettings.Development.json)
and can be overridden via the `Mongo__DatabaseUri` and `Mongo__DatabaseName`
environment variables.

Outbound GOV.UK Notify email is disabled by default (RA-422): the master switch
`Notify__Enabled` defaults to `false`, so the notification hook is not registered
and a no-op client is used — nothing is sent and no `notification-*` audit
entries are written. To send real notifications you need **both**
`Notify__Enabled=true` **and** a `NOTIFY_API_KEY` from the
[Notify dashboard](https://www.notifications.service.gov.uk/); with the flag on
but no key the service still starts and uses the no-op client (calls logged, no
HTTP traffic to Notify).

Even with the flag on and a key set, notification calls are logged but **never**
sent to GOV.UK Notify when running locally: the no-op client is registered on a
Development host and whenever `ENVIRONMENT` is `local` or `dev`. It returns
success, so the work item's audit log still records a `notification-sent` entry
and the UI behaves as it does in a sending environment. The non-production
Notify team key can only reach team-registered addresses plus five guests, and
those slots are used up — see
[docs/cdp-deployment.md](./docs/cdp-deployment.md#notify-sending-by-environment).

To smoke-test the real integration locally, set `NOTIFY_API_KEY` to a key from
the [Notify dashboard](https://www.notifications.service.gov.uk/), enable
`Notify__Enabled=true` **and** `NOTIFY_SENDEMAILS=true`, and make sure the
recipient address is registered on the Notify team.

Regulator-facing emails go to the nation's `Notify:RegulatorMailboxes` entry.
`appsettings.json` ships all four nations blank, so with `Notify__Enabled=true`
locally they are skipped with a `missing-regulator-mailbox` audit entry. To
exercise them, set
`Notify__RegulatorMailboxes__<Nation>` (e.g. `Notify__RegulatorMailboxes__England`)
to a Notify-team-registered address. Each deployed environment sets its own
addresses in cdp-app-config; the real regulator inboxes are in prod's config
only (see [docs/cdp-deployment.md](./docs/cdp-deployment.md#required-environment-variables)).

If you do not have MongoDB installed locally, start just the database from
the Compose stack:

```bash
docker compose up -d mongodb
```

The Compose `mongodb` service runs as a **single-node replica set** (`rs0`)
(RA-739), because in-year change submissions are written all-or-nothing in a
multi-document transaction, which MongoDB only supports on a replica set. Its
healthcheck initiates the set on first start and is a no-op afterwards; an
existing `mongodb-data` volume keeps its data. From the host, connect with
`directConnection=true`, because the set advertises its member as
`mongodb:27017`, which only resolves inside the Compose network:

```bash
mongosh "mongodb://127.0.0.1:27017/?directConnection=true"
```

`appsettings.Development.json` already does this. A locally installed
standalone `mongod` still works for everything except transactions. At startup
the service runs a **transaction smoke test** and logs one line:
`Mongo transaction smoke test supported=true`, or an error with
`supported=false` when the server cannot run transactions.

## Running with Docker Compose

The repository ships a Compose stack that builds the API image and starts
its dependencies (MongoDB and a Floci-based AWS emulator):

```bash
docker compose up --build -d
```

Once the stack is healthy the API is reachable on `http://localhost:8085`.
Tear it down with:

```bash
docker compose down -v
```

> **Pulling a branch that changes seed data? Tear the volume down first.**
> Work item seeding is insert-only (`CreateIfAbsentAsync` against a
> deterministic id), so an existing MongoDB volume keeps whatever it seeded
> the first time and edits to a seed item's contents never reach it. The
> resulting e2e failures look like a broken frontend rather than stale
> fixtures. `docker compose down -v` and start clean. See
> [`docs/work-items.md`](docs/work-items.md#seeding) for the full rules.

## Endpoints

| Method | Path                                         | Description                            |
| ------ | -------------------------------------------- | -------------------------------------- |
| GET    | `/health`                                    | Health probe used by CDP               |
| GET    | `/openapi/v1.json`                           | OpenAPI document (anonymous)           |
| GET    | `/swagger`                                   | Swagger UI explorer (non-Production)   |
| POST   | `/work-items`                                | Submit a new work item                 |
| GET    | `/work-items`                                | List/search work items                 |
| GET    | `/work-items/{id}`                           | Get a single work item by id           |
| POST   | `/work-items/{id}/tasks/{taskId}/complete`   | Complete a task on a work item         |
| POST   | `/work-items/{id}/actions/{actionId}`        | Apply an action / state transition     |
| POST   | `/work-items/{id}/assign`                    | Assign a work item to a user           |
| POST   | `/work-items/{id}/unassign`                  | Unassign a work item                   |
| POST   | `/work-items/{id}/notes`                     | Add a note to a work item              |
| GET    | `/work-items/{id}/duly-make`                 | Duly-make details: charge, whether a payment date is taken (`takesPaymentDate`) and related work items (Standard-lifecycle types) |
| POST   | `/work-items/{id}/duly-make`                 | Duly make a work item (Standard-lifecycle types) |
| POST   | `/work-items/{id}/card-payment`              | Record a confirmed GOV.UK Pay card payment on a charged work item. Operator backend only (and mgmt-tests where `TestOrganisations__Enabled=true`); any other caller is `403`. `400` `card-payment-incomplete` (body missing a field) or `card-payment-amount-mismatch` (amount isn't the charge), `404` no such item, `409` a different card payment is already recorded |
| PUT    | `/work-items/ors-ids`                        | Correct the ORS IDs work items hold (RA-867), each work item's sites as `{siteId, fromOrsId, toOrsId}`, with a required `reason` and `source`, adding an `ors-ids-corrected` audit entry. Operator backend only, on behalf of a user (`401` `user-required` without one). Every work item is checked before any is written: `409` `ors-id-correction-refused` with each one's outcome if any is missing or a site on it holds neither ID (a site not on a work item is left alone). A resend is `200` and changes nothing. Optional `requestId`, and `reversalOf` on a put-back: the put-back's audit entry carries it, and a slow original it undoes then applies nothing |
| POST   | `/work-items/{id}/decision`                  | Make the determination; an add-ORS approval also takes `effectiveDate` (`yyyy-MM-dd`) |
| POST   | `/work-items/{id}/confirm-contact`           | Confirm applicant contact, applying the final outcome |

The Standard-lifecycle routes are described in [`docs/work-items.md`](docs/work-items.md).

## Authentication

All non-health endpoints require a client ID supplied in the
`x-cdp-client-id` request header. This is NOT verified by CDP itself —
outside Development, the caller must also sign the request with an
HMAC-SHA256 signature over a canonical payload, using a secret registered
for that client ID (see [BFF signing contract](docs/cdp-deployment.md#bff-signing-contract)
and RA-345/ADR-0006). In Development only, with no client secrets
configured, the handler falls back to trusting the header's presence alone:

```bash
curl -H 'x-cdp-client-id: my-upstream-service' \
  http://localhost:8085/work-items
```

Requests without the header (or, outside Development, without a valid
signature) receive `401 Unauthorized`. The `/health`
endpoint is anonymous and remains reachable without authentication.

For local exploration without crafting cURL commands by hand, use the
Swagger UI explorer at <http://localhost:8085/swagger> with its built-in
stub-user picker — see [Local development](#local-development) above.

## Configuration

Config is loaded via ASP.NET Core's standard providers; nested `Section:Key`
config binds from `SECTION__KEY` env vars, while CDP-secrets-tab items use a
flat `UPPER_SNAKE_CASE` name instead. See
[`docs/cdp-deployment.md`](docs/cdp-deployment.md) for the authoritative
per-environment list — the tables below summarise it.

### Service-to-service auth

| Variable | Secret? | Description |
| --- | --- | --- |
| `AUTH_SHARED_SECRET__BACKEND` | Yes | Verifies inbound signed requests from `epr-register-enrol-backend` — must match backend's `CASE_MANAGEMENT_API_SHARED_SECRET` exactly |
| `AUTH_SHARED_SECRET__MANAGEMENT_FE` | Yes | Verifies inbound signed requests from `epr-register-enrol-management-fe` — must match management-fe's `BACKEND_API_SHARED_SECRET` exactly |
| `OPERATOR_BACKEND_SHARED_SECRET` | Yes | Signs this service's outbound query-note push to `epr-register-enrol-backend` — must match backend's `AUTH_SHARED_SECRET__MANAGEMENT_BE` exactly |
| `Auth__BackendClientId` | No | Expected `x-cdp-client-id` on inbound calls from backend (default `epr-register-enrol-backend`) |
| `Auth__ManagementFeClientId` | No | Expected `x-cdp-client-id` on inbound calls from management-fe (default `frontend`) — must differ from `Auth__BackendClientId` or the service fails to start |
| `TestOrganisations__Enabled` | No | Default `false`. CDP **test** only (RA-000): routes ReEx lookups for `e2e-` test organisations to `StubReExAccreditationClient`, enables the mgmt-tests caller below, and resets the e2e- journey-test fixtures (see `docs/cdp-deployment.md`) on every boot (without the demo seed set). The service refuses to start with it `true` when `ENVIRONMENT=prod` |
| `AUTH_SHARED_SECRET__MGMT_TESTS` | Yes | Verifies inbound signed requests from the `epr-register-enrol-mgmt-tests` journey suite — must match the suite's `MANAGEMENT_BE_SHARED_SECRET`. Registered only when `TestOrganisations__Enabled=true`; never set in prod |
| `Auth__MgmtTestsClientId` | No | Expected `x-cdp-client-id` on inbound calls from the mgmt-tests suite (default `epr-register-enrol-mgmt-tests`) |
| `AUTH_SHARED_SECRET__ADMIN_UI` | Yes | Verifies inbound signed requests from the read-only Admin UI (`epr-register-enrol-admin`, RA-751) — must match that service's `MANAGEMENT_API_SHARED_SECRET`. The Admin UI may only call `GET /work-items` (projected fields only), `GET /work-items/re-accreditation/states` (RA-751), `GET /work-items/{id}` (full item, for the Work item page) and `GET /work-items/re-accreditation/{id}/prior-year` (RA-752); see [ADR-0010](docs/adr/0010-read-only-admin-ui-caller.md). Missing outside Development: `/health/ready` is Degraded (200) and an Error is logged |
| `Auth__AdminUiClientId` | No | Expected `x-cdp-client-id` on inbound calls from the Admin UI (default `epr-register-enrol-admin`). That client id is read-only whether or not its secret is set |
| `OperatorBackendApi__Enabled` | No | Master switch for the outbound query-note push to backend. `false` locally, `true` in dev/test/perf-test/ext-test/prod |
| `OperatorBackendApi__Url` | No | Base URL of `epr-register-enrol-backend` |
| `OperatorBackendApi__ClientId` | No | `clientId` this service asserts on its outbound push (default `epr-register-enrol-management-be`) — must match backend's `CaseManagementAuth:ExpectedClientId` |

The `BACKEND`, `MANAGEMENT_FE` and `OPERATOR_BACKEND` secrets are optional in
Development (the handler falls back to header-trust mode while no caller
secret at all is registered, and the outbound push is disabled by default) but
required in every other environment. `AUTH_SHARED_SECRET__MGMT_TESTS` is
optional everywhere and set only on CDP test.

### External ReEx accreditation API

| Variable | Secret? | Description |
| --- | --- | --- |
| `ReExApi__BaseUrl` | No | Base URL of the external ReEx accreditation API |
| `REEX_API_BASIC_AUTH_USERNAME` | Yes | Basic Auth username — pulls prior-year accreditation/tonnage/business-plan data into re-accreditation work items |
| `REEX_API_BASIC_AUTH_PASSWORD` | Yes | Basic Auth password |

Blank in Development — `StubReExAccreditationClient` runs instead. With
credentials set and `TestOrganisations__Enabled=true` (CDP test), organisation
ids starting `e2e-` are still answered by the stub and everything else by real
ReEx.

### GOV.UK Notify

| Variable | Secret? | Description |
| --- | --- | --- |
| `NOTIFY_API_KEY` | Yes | GOV.UK Notify API key |
| `Notify__Enabled` | No | Master switch for all outbound Notify email + `notification-*` audit entries. `false` in every environment today (RA-422) |
| `Notify__BaseUri` | No | Optional override for the Notify SDK base URI |
| `NOTIFY_SENDEMAILS` | No | Force-overrides the `ENVIRONMENT`-derived decision on whether Notify sends are actually dispatched — used to smoke-test a real send locally |

See [Local development](#local-development) above for the full local
Notify-testing walkthrough.

### Database and misc

| Variable | Secret? | Description |
| --- | --- | --- |
| `Mongo__DatabaseUri` | No | MongoDB connection string (default `mongodb://127.0.0.1:27017/?directConnection=true`; IAM auth in deployed environments). Must reach a replica set for transactions |
| `Mongo__DatabaseName` | No | MongoDB database name (default `epr-register-case-management`) |
| `OPERATOR_SERVICE_BASE_URL` | No | Public frontend URL, used for the "back to your application" link in query-notification emails |
| `Cors__AllowedOrigins` | No | CORS allow-list (array). Empty = deny-all |
| `Accreditation__CurrentYear` | No | Current accreditation year for business logic |
| `ArchiveJob__IntervalHours` / `ArchiveJob__BatchSize` | No | Background archive job tuning |
| `WorkItems__SeedOnStartup` | No | Seeds demo work items on boot, plus the e2e- journey-test fixtures. Honoured in Development only |
| `ENVIRONMENT` | No | Platform environment name (`local`/`dev`/`test`/`perf-test`/`ext-test`/`prod`) |

### Example local/testing values

```bash
AUTH_SHARED_SECRET__BACKEND=local-fake-backend-shared-secret-do-not-use
AUTH_SHARED_SECRET__MANAGEMENT_FE=local-fake-managementfe-shared-secret-do-not-use
OPERATOR_BACKEND_SHARED_SECRET=local-fake-operator-backend-shared-secret-do-not-use
REEX_API_BASIC_AUTH_USERNAME=local-dev-user
REEX_API_BASIC_AUTH_PASSWORD=local-dev-fake-password
NOTIFY_API_KEY=local-dev-not-a-real-notify-key
```

A fresh `dotnet run` needs none of these to boot or pass its own health
check — Development falls back to header-trust auth, a stub ReEx client, a
no-op Notify client, and `OperatorBackendApi__Enabled=false` by default.

## Testing

Tests use [Ephemeral MongoDB](https://github.com/asimmon/ephemeral-mongo)
so they run end-to-end against a real (in-memory) Mongo instance:

```bash
dotnet test
```

The mongosh diagnostic scripts under `docs/diagnostics/` have their own
`node:test` suite (Node 24, no dependencies), run by CI and the pre-commit hook:

```bash
node --test docs/diagnostics/*.test.cjs
```

### Checks that don't check

One failure shape turned up four times in a single story (RA-292 / RA-794),
found by four different people, and it is worth recognising on sight:

> **A check that appears to exercise a path it never touches.**

Each one failed *quietly*, and in the direction the author was hoping for —
which is why none of them surfaced as a red test.

| Instance | What went wrong | Remedy |
| --- | --- | --- |
| **A dry run that mutates isn't dry** | The migration's dry run flipped values in memory before checking its apply flag, so its "what I would change" report described a state it had already partly created | Run the dry run, then **re-read** the document and assert it is unchanged |
| **`NullLogger` doesn't format** | Tests asserted that logging *happened*. `NullLogger` never invokes the formatter, so two malformed message templates (a duplicate placeholder name is a second positional slot) passed every test and would have thrown `FormatException` on a real run — producing no report at all | Assert on **rendered** output through a logger that actually formats |
| **An unvalidated scan doesn't scan** | A scan for the above reported "0 duplicates". A scan reporting zero is indistinguishable from a scan that is broken | Validate the scanner against a **known positive** first, then report what it examined ("105 templates, 190 placeholders, 0 skipped"), not just the zero |
| **A reproduction with a different failure isn't a reproduction** | A local repro of a CI failure died on `TypeError: fetch failed` where CI failed on assertions. Treating it as the same failure would have meant reporting a merged story as broken when it wasn't | Confirm the repro fails the **same way**, not merely that it fails |

The common remedy, and the thing to carry away:

**Make the check prove itself before you trust its result.** A green check that
never ran is worse than a red one — it spends the credibility of a test without
doing the work of one.

### Git hooks

A `pre-commit` hook in [`.githooks/`](.githooks/) runs the same lint and
test checks as CI (`dotnet format style --verify-no-changes` and
`dotnet test`). Enable it once per clone:

```bash
git config core.hooksPath .githooks
```

Bypass in an emergency with `git commit --no-verify`.

## Frontend integration

The companion frontend
([`epr-register-enrol-management-fe`](../epr-register-enrol-management-fe/))
calls this API server-to-server. With both services running locally the
frontend at `http://localhost:3000/backend-status` reports the backend's
`/health` response, providing an end-to-end smoke test.

To run both services together via Docker Compose, see the
[frontend README](../epr-register-enrol-management-fe/README.md#running-the-full-stack).

## Deployment

This service targets the CDP platform. See
[`docs/cdp-deployment.md`](docs/cdp-deployment.md) for the container port,
required environment variables, secrets, AWS resources and Squid proxy
allow-list. Tracing behaviour is documented in
[`docs/cdp-tracing.md`](docs/cdp-tracing.md). Architecture decisions live
under [`docs/adr/`](docs/adr/).

## Startup migrations

One-shot, corrective data migrations run on boot via a small harness
(`StartupMigrationRunner`), invoked from `Program` **before
`app.RunAsync()`** — i.e. before the host serves traffic and before
`WorkItemPersistence` builds its Mongo indexes in its constructor.

This exists because CDP gives no way to run an ad-hoc migration (e.g.
`mongosh`) against a deployed database: any correction that must happen once
per environment has to run inside the app itself. The first user was a
de-duplication of `payload.applicationReference` after RA-219 made that index
unique — an environment already holding duplicate (legacy) references could
not build the index and crash-looped on startup.

Each registered migration:

- runs in its own DI scope;
- is **best-effort** — a failure is logged and startup continues, so a
  transient error can never wedge the host. The invariant the migration
  supports (e.g. the unique index) remains the hard guarantee and surfaces any
  unresolved state loudly;
- should be **idempotent**, so re-running it on every boot is a no-op once it
  has been applied.

The harness is intentionally kept in place even when no migrations are
registered, so adding the next one is a single line in `Program`:

```csharp
static Task RunStartupMigrations(WebApplication app) =>
    StartupMigrationRunner.RunAsync(
        app.Services,
        app.Logger,
        migrations:
        [
            // ("describe-the-correction", MyMigration.RunAsync),
        ]);
```

A migration matches the `StartupMigrationRunner.StartupMigration` delegate
`(IServiceProvider services, ILogger logger, CancellationToken ct)`; resolve
what it needs from the scoped `services` (e.g. `IMongoDbClientFactory`).

**Exception: RA-764's organisation name correction.**
`ReAccreditationOrganisationNameCorrectionMigration` does not use this harness
or `IWorkItemMigration`. It runs in `IHostedLifecycleService.StartedAsync`,
i.e. after every hosted service has started, and so after the host has begun
serving traffic. The reason is ordering: the work-item migration runner starts
before `TestOrganisationFixtureHostedService` resets the journey-test fixtures,
so a rename made there would be undone on the e2e stack on every boot, and the
RA-764 e2e fixtures could never show the renamed state. Running after the host
starts is safe for this one: it is off by default, idempotent, and each write is
a single compare-and-set on the old name, so a request racing it reads either
the old or the new name and a concurrent writer cannot be overwritten. Prod runs
the same code path as e2e; only configuration gates it. It renames
organisation 500069's 2027 cases under **both** its glass-remelt registrations,
`R26NR5000690003GR` (NIEA) and `R26ER5002260055GR` (EA), accepting a 2027
accreditation number derived from each case's own registration
(`A27NR500069####GR` / `A27ER500226####GR`); two e2e fixtures (`…0764`, `…0765`)
cover one registration each. It goes when RA-764 has run (see
`docs/diagnostics/ra764-organisation-name-correction.md`).

**Exception: the accreditation number correction (RA-785).**
`ReAccreditationAccreditationNumberCorrectionMigration` is an `IWorkItemMigration`
that stays: it corrects one wrongly issued accreditation number, given in
config, so a correction needs no release. The operator backend has the same
migration and settings and applies first.

| Setting | Default | Meaning |
|---|---|---|
| `Migrations__AccreditationNumberCorrection__Mode` | `Off` | `Off`, `DryRun` or `Apply`. Anything else logs an error and does nothing |
| `Migrations__AccreditationNumberCorrection__Ticket` | _(blank)_ | A Jira key (`RA-785`) or an incident (`INC1234567`). The audit entry's reason; once the config is valid, starts every log line |
| `Migrations__AccreditationNumberCorrection__OldNumber` | _(blank)_ | The number the work item holds now |
| `Migrations__AccreditationNumberCorrection__NewNumber` | _(blank)_ | The number it should hold: same year, agency, process and material |
| `Migrations__AccreditationNumberCorrection__SpotCheckConfirmedBy` | _(blank)_ | Whoever reviewed the dry run. `Apply` without it runs as a dry run. Not logged |

Per correction: `DryRun` and check the `DRY RUN would correct` line; then, once
the backend has logged `APPLIED`, `Apply` here and check the `APPLIED` line and
the Application history entry; then set `Mode=Off`. Once the config is valid,
every line starts with the ticket. The work-item migration runner logs
`Applying work item migration: {MigrationName}` before it runs.

**Migrations are temporary** (except the correction above). Once a migration
has run in every environment, delete it (and its registration) but leave the
harness in place for the next one. Confirm a `StartupMigrationRunner` migration
ran from the `Running startup migration {Migration}` / `Startup migration
{Migration} complete` log lines, and an `IWorkItemMigration` from the runner's
`Applying work item migration: {MigrationName}` line and the migration's own,
before removing it.

## SonarCloud

### Running the SonarCloud scan locally

`scripts/sonar.sh` runs the same SonarCloud pull-request analysis CI runs, from your machine,
so you can see the quality gate result without waiting for CI. The analysis runs on SonarCloud
itself, so it uses the same quality profiles and quality gate as CI. It scans your working tree,
uncommitted changes included, and prints the gate, the PR's issues, security hotspots, and the
files with uncovered or duplicated new lines.

```bash
scripts/sonar.sh                 # scan as this branch's open PR
scripts/sonar.sh --pr 123        # scan as a specific PR
scripts/sonar.sh --report-only   # print the PR's latest result: no scan, no token
scripts/sonar.sh --check-token   # check your token is set up
```

It runs `dotnet build --no-incremental` and then `dotnet test` under `dotnet-coverage` first, as CI does. Exit code: 0 if the gate passed, 1 if it failed, 2 if the scan could not run
(the message says why).

Before your first scan:

1. **Get a token.** Sign in at <https://sonarcloud.io> with GitHub, then generate a token at
   <https://sonarcloud.io/account/security>. Your account must be a member of the `defra`
   organisation; if `--check-token` says it isn't, ask a DEFRA SonarCloud org admin to add you.
   Don't use CI's token secret.
2. **Save it** to `~/.config/sonarcloud/token`, readable only by you. This reads it without
   echoing it or putting it in your shell history:

   ```bash
   mkdir -p ~/.config/sonarcloud && (umask 077 && read -rsp 'Token: ' t && echo "$t" > ~/.config/sonarcloud/token); echo
   ```

   The file is outside every repo, so it can't be committed, and every repo, worktree and shell
   on the machine finds it — AI agents' shells included. An exported `SONAR_TOKEN` takes
   precedence over the file, for containers and CI-like setups.
3. **Check it:** `scripts/sonar.sh --check-token` should print `token OK`.
4. **Open a PR** for your branch (a draft is fine). SonarCloud judges new code against the PR's
   base branch, so the scan needs one.

It needs `git`, `gh` (signed in), `curl`, `jq` and the .NET 10 SDK. The scanner downloads its own Java
runtime. A local scan replaces the PR's SonarCloud result, and its `SonarCloud Code Analysis`
check on GitHub, until CI scans again. Tokens expire on the date set when you created them;
`--check-token` then says the token is not valid — generate a new one and save it the same way.

The scanner settings (project key, exclusions) are read from `.github/workflows/sonarcloud.yml`, so local scans follow any change made there.

## Licence

THIS INFORMATION IS LICENSED UNDER THE CONDITIONS OF THE OPEN GOVERNMENT
LICENCE found at: <http://www.nationalarchives.gov.uk/doc/open-government-licence/version/3>.
