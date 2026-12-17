using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Endpoints;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// Self-contained re-accreditation module (RA-98). Wires the type's services
/// and endpoints into the host application; the only change required to
/// "turn the module on" is a single
/// <c>services.AddWorkItemModule&lt;ReAccreditationModule&gt;()</c> in
/// <c>Program.cs</c>.
/// </summary>
internal sealed class ReAccreditationModule : IWorkItemModule
{
    private static readonly ReAccreditationType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<INationResolver, NationResolver>();
        services.AddSingleton<IRegulatorMailboxResolver, RegulatorMailboxResolver>();
        services.AddSingleton<IReAccreditationDecisionService, ReAccreditationDecisionService>();
        services.AddSingleton<IWorkItemSeeder, ReAccreditationSeeder>();
        services.AddSingleton<ITestOrganisationFixtureSeeder, ReAccreditationTestOrganisationFixtures>();
        services.AddSingleton<IWorkItemPostActionHook, ReAccreditationNationRoutingHook>();
        // The operator-backend pushes run before the email hook, which waits on
        // GOV.UK Notify (up to a 15s timeout per attempt, retried). Hooks run in
        // registration order inside the caller's request, so an email that is
        // slow or failing must not hold up the push that keeps the operator's
        // record of the application in step with this one.
        //
        // RA-311/MBE-1: pushes the query note + sections to the operator
        // backend whenever a query is raised.
        services.AddSingleton<IWorkItemPostActionHook, ReAccreditationQueryPushHook>();
        // RA-368: pushes every other state transition to the operator backend.
        // RA-316: no longer needs the extra self-registration it once had —
        // duly making reaches it through the ordinary IWorkItemPostActionHook
        // fan-out like every other caller, rather than injecting the concrete
        // type to call it directly.
        // RA-495: re-accreditation opts in to the shared Standard-workflow
        // lifecycle (/work-items/{id}/duly-make|decision|confirm-contact)
        // here, so the one strategy instance is registered once and its status
        // push hook keeps this place in the hook order, before the email hook.
        services.AddStandardLifecycle<ReAccreditationLifecycleStrategy>();
        // RA-422: outbound Case Management service email + every notification-* audit entry flow
        // through this one hook, so gating its registration on the central
        // Notify:Enabled flag is the single chokepoint for both concerns. When
        // notifications are disabled the hook is never registered, so no email
        // is sent AND no notification-sent/skipped/failed audit entries are
        // written. See NotifyFeature / ConfigureNotifications in Program.cs.
        if (NotifyFeature.NotificationsEnabled(configuration))
        {
            services.AddSingleton<IWorkItemPostActionHook, ReAccreditationNotificationHook>();
        }
        // RA-410: while an item sits in the 'updated' waypoint, report the
        // state the query was raised from — the state it will return to —
        // rather than the waypoint itself. The frontend needs it to decide
        // which call to action to offer and cannot derive it, because it comes
        // from the item's audit history. Purely a projection-time field — no
        // stored field, no template bump, no migration.
        services.AddSingleton<IWorkItemOriginStateResolver, ReAccreditationOriginStateResolver>();
        // RA-523: retargets resume-during-duly-made in every frozen snapshot
        // from 'updated' to 'assessment-in-progress' (v13 -> v14), so an
        // application queried after being duly made arrives decision-ready on
        // resume instead of returning to 'duly-made'. Pure retarget of one
        // transition's ToStateId; never changes a live StateId.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationResumeDulyMadeAssessmentSnapshotMigration
        >();
        services.AddSingleton<IWorkItemMigration, ReAccreditationDulyMadeSnapshotMigration>();
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationDulyMadeSlaClockBackfillMigration
        >();
        services.AddSingleton<IWorkItemMigration, ReAccreditationMaterialBackfillMigration>();
        // RA-412 (self-review): backfills wasteProcessingType/
        // companyRegisterAddressPostcode on the two overseas-sites seed
        // fixtures for any environment that seeded before those fields were
        // added — CreateIfAbsentAsync never updates an already-seeded id.
        // No ordering dependency on any other migration.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationExporterFixtureBackfillMigration
        >();
        // RA-456 (self-review): backfills the seventh "other" business plan
        // category onto the full-payload-verification seed fixture for any
        // environment that seeded before that field was added —
        // CreateIfAbsentAsync never updates an already-seeded id. No
        // ordering dependency on any other migration.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationBusinessPlanOtherCategoryBackfillMigration
        >();
        // RA-480: backfills submitterContactDetails onto the
        // additional-information-exporter seed fixture for any environment
        // that seeded before that field was added — CreateIfAbsentAsync
        // never updates an already-seeded id. No ordering dependency on any
        // other migration.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationSubmitterContactDetailsBackfillMigration
        >();
        // RA-603: copies each overseas site's singular interimSite into the
        // new interimSites list, so a work item submitted before RA-603
        // renders the same as one submitted after and the regulator's view
        // does not have to understand both shapes indefinitely. Leaves the
        // singular field in place as the mirror. Idempotent, and never
        // rebuilds a list that is already populated. No ordering dependency
        // on any other migration.
        services.AddSingleton<IWorkItemMigration, ReAccreditationInterimSitesBackfillMigration>();
        // RA-603: renumbers the ors-interim-authority seed fixture's interim
        // sites INT-00N -> 00N on environments seeded before the seeder
        // changed. Scoped to that one fixture id and rewrites the mirror and
        // the list alike, so no ordering dependency on the backfill above.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationInterimSiteNumberFixtureMigration
        >();
        // RA-311/MBE-1: adds the resume-during-* transitions to every
        // existing work item's frozen template snapshot (v6 → v7).
        services.AddSingleton<IWorkItemMigration, ReAccreditationResumeSnapshotMigration>();
        // RA-337: adds the 'updated' state + continue-review-during-*
        // transitions to every existing work item's frozen template
        // snapshot (v7 → v8). Must run after ReAccreditationResumeSnapshotMigration
        // so a v5/v6 item picks up the v7 resume-during-* transitions first.
        services.AddSingleton<IWorkItemMigration, ReAccreditationUpdatedStateSnapshotMigration>();
        // RA-252: adds the withdraw-during-query transition to every
        // existing work item's frozen template snapshot (v8 → v9). No
        // ordering dependency on the migrations above — it only appends a
        // single self-contained transition.
        services.AddSingleton<IWorkItemMigration, ReAccreditationWithdrawQuerySnapshotMigration>();
        // RA-252: adds the withdraw-during-updated transition to every
        // existing work item's frozen template snapshot (v9 → v10). Runs
        // after ReAccreditationWithdrawQuerySnapshotMigration so a v8 (or
        // earlier) item picks up the v9 withdraw-during-query transition
        // first.
        services.AddSingleton<
            IWorkItemMigration,
            ReAccreditationWithdrawUpdatedSnapshotMigration
        >();
        // RA-316: reinstates the duly-make
        // transition on every existing snapshot (v10 → v11). Runs
        // last of the snapshot migrations so an older item has picked up every
        // intervening transition first. Critically, it also partially reverses
        // ReAccreditationDulyMadeSnapshotMigration above — which is why that
        // migration is now version-gated to pre-v5 items, so the two cannot
        // undo each other on every boot.
        services.AddSingleton<IWorkItemMigration, ReAccreditationDulyMakeSnapshotMigration>();
        // RA-410: marks submit-for-decision and reject server-resolved on every
        // existing snapshot (v11 → v12) so an in-flight application stops
        // advertising the old two-step decision path. Runs after the v10 → v11
        // migration above so an older item reaches v11 first.
        services.AddSingleton<IWorkItemMigration, ReAccreditationDecisionSnapshotMigration>();
        // RA-351: adds the queried sla-extend self-loop to every existing
        // work item's frozen template snapshot (v12 → v13). No ordering
        // dependency on the migrations above — it only appends a single
        // self-contained transition, keyed off an sla-extend transition
        // whose from-state is 'queried' (a v12 snapshot already carries the
        // assessment-in-progress sla-extend self-loop).
        services.AddSingleton<IWorkItemMigration, ReAccreditationSlaExtendQuerySnapshotMigration>();
        // RA-595 ("add" step): adds start-assessment ("Assessment started") to
        // every existing work item's frozen snapshot (→ v15). Registered after
        // every older snapshot migration. Writes only the stored rules and
        // template version; it leaves payment-received for the next migration.
        services.AddSingleton<IWorkItemMigration, ReAccreditationStartAssessmentSnapshotMigration>();
        // RA-595 ("remove" step): removes payment-received from every existing
        // work item's frozen snapshot (→ v16). Writes only the stored rules
        // and template version.
        services.AddSingleton<IWorkItemMigration, ReAccreditationRemovePaymentReceivedSnapshotMigration>();
        // RA-527: adds the two pending-contact states, both outcomes' step 1
        // (make-determination-*) and step 2 (confirm-contact-*) transitions, and
        // removes the single-step reject (→ v17). Writes only the stored rules
        // and template version.
        services.AddSingleton<IWorkItemMigration, ReAccreditationPendingContactSnapshotMigration>();
        // RA-527 follow-up: adds the assessment-started ("Duly made") state,
        // retargets start-assessment to it and adds its four exits (→ v18).
        // Writes only the stored rules and template version; it never moves
        // a case.
        services.AddSingleton<IWorkItemMigration, ReAccreditationAssessmentStartedSnapshotMigration>();
        // RA-000: makes the query-during-* transitions not caller-invocable,
        // so only the query service applies them (→ v19). Registered after the
        // v18 migration, which adds a caller-invocable query-during-assessment
        // from assessment-started, so its v19 form wins. Writes only the
        // stored rules and template version.
        services.AddSingleton<IWorkItemMigration, ReAccreditationQueryNotCallerInvocableSnapshotMigration>();
        // RA-884: declares the duly make whilst queried and the query close
        // for a determination (→ v20). The last snapshot migration, so it sets
        // the final version. Writes only the stored rules and template version.
        services.AddSingleton<IWorkItemMigration, ReAccreditationQueryDeterminationSnapshotMigration>();
        // RA-794: corrects overseas sites whose frozen isNewSite is a
        // provably-defaulted true. Unlike every migration above it does
        // nothing until deliberately enabled AND a spot-check is recorded AND
        // the operator side's refused sites are carried across, and writes
        // only in apply mode — see the type docs for why the gating is this heavy
        // (a bad correction hides a genuinely new site from the regulator,
        // which is worse than the defect it fixes). Safe to register
        // unconditionally: with no configuration it returns immediately.
        services.AddSingleton<IWorkItemMigration, ReAccreditationIsNewSiteCorrectionMigration>();
        // RA-526: corrects payload.nation on work items routed by the pre-RA-526 hook, which
        // always silently defaulted to England on real submissions. Unlike the RA-794
        // migration above, the correction source is authoritative (a fresh ReEx lookup, not a
        // heuristic), so there is no spot-check gate and no enable flag either - it runs
        // unconditionally, relying on its own idempotency to make a repeat run a no-op, same
        // as every other backfill migration in this file. It applies directly rather than
        // offering a dry run - see the migration's own doc comment for why.
        services.AddSingleton<IWorkItemMigration, ReAccreditationNationCorrectionMigration>();
        // RA-551: corrects payload.nation back to a string wherever it was silently
        // rewritten to its BSON ordinal int (Nation was missing
        // [BsonRepresentation(BsonType.String)]) - a distinct bug from RA-526 above
        // (that one fixes a WRONG nation value; this one fixes a wrong BSON
        // REPRESENTATION of a value that was already correct). No ordering
        // dependency on the RA-526 migration: they identify candidates by different,
        // non-overlapping criteria (audit marker vs. stored BSON type) and each
        // leaves its own distinct audit entry. Runs unconditionally, relying on its
        // own idempotency, same as every other backfill migration in this file.
        services.AddSingleton<IWorkItemMigration, ReAccreditationNationRepresentationMigration>();
        // RA-785: config-driven correction of one wrongly issued accreditation
        // number (Migrations:AccreditationNumberCorrection). Off by default,
        // spot-check required, dry run unless Mode is Apply, so it is safe to
        // register unconditionally. Writes only payload.accreditationId plus an
        // audit entry; no state change.
        services.AddSingleton<IWorkItemMigration, ReAccreditationAccreditationNumberCorrectionMigration>();
        // RA-764: one-off rename of organisation 500069's 2027 cases. Off by
        // default, spot-check required, dry run unless Apply is set. A hosted LIFECYCLE service rather than an IWorkItemMigration so
        // it runs in StartedAsync, after TestOrganisationFixtureHostedService
        // has reset the e2e fixtures; see the class remarks. No audit entry.
        services.AddHostedService<ReAccreditationOrganisationNameCorrectionMigration>();

        // RA-883: one-off correction of organisation 500038's registered address on its cases. Off by
        // default; Enabled alone is a dry run (logs, writes nothing) - see the class comment.
        services.AddHostedService<ReAccreditationOrganisationAddressCorrectionMigration>();
        // RA-132: module-scoped approval service that owns the bespoke
        // approval workflow (id issuance, SLA clock stop, queued publishing).
        // RA-410 / RA-527 / RA-316: re-accreditation's own /decision,
        // /confirm-contact and /duly-make routes.
        AddReAccreditationLifecycleServices(services);
        // RA-448 phase 2: the locally-fabricated accreditation id generator
        // (AccreditationIdGenerator/AccreditationIdLookup) and its
        // ULID-format backfill migration are gone. ReAccreditationApprovalService
        // now resolves a real, backend-issued accreditation number via this
        // adapter instead — registered unconditionally (not gated behind
        // OperatorBackendApi:Enabled like IOperatorBackendPushAdapter's
        // no-op/real switch): unlike that fire-and-forget push, there is no
        // safe no-op for this call, since approval genuinely depends on the
        // number it returns. When the integration is unconfigured, the
        // adapter's own Url check returns a Failure result instead.
        services.AddSingleton<IAccreditationNumberAdapter, HttpAccreditationNumberAdapter>();
        // RA-469 AC16: same unconditional-registration reasoning as
        // IAccreditationNumberAdapter above — a regulator's recycling-
        // operations edit has no safe no-op to fall back to, so the
        // adapter enforces its own Enabled/Url checks rather than being
        // swapped for a no-op implementation when unconfigured.
        services.AddSingleton<
            IOverseasSiteRecyclingOperationsAdapter,
            HttpOverseasSiteRecyclingOperationsAdapter
        >();
        services.AddSingleton<IReAccreditationApprovalService, ReAccreditationApprovalService>();
        // RA-769: the stored start date of an issued accreditation, for the In-Year Change accreditation summary.
        services.AddSingleton<IReAccreditationStartDateResolver, ReAccreditationStartDateResolver>();
        // RA-527: both steps of a refusal (the counterpart of the approval
        // service): step 1 for the log-decision service, step 2 for the
        // confirm-contact service.
        services.AddSingleton<IReAccreditationRefusalService, ReAccreditationRefusalService>();
        // RA-576: corrects the payment date recorded at duly making without
        // touching state or the SLA clock.
        services.AddSingleton<
            IReAccreditationChangePaymentDateService,
            ReAccreditationChangePaymentDateService
        >();
        // RA-291: bespoke query workflow (state-derived query-during-* action
        // + query-detail audit entry).
        services.AddSingleton<IReAccreditationQueryService, ReAccreditationQueryService>();
        // RA-311/MBE-1: bespoke resume workflow (state-derived
        // resume-during-* action + query-responded audit entry).
        services.AddSingleton<IReAccreditationResumeService, ReAccreditationResumeService>();
        // RA-252: bespoke withdraw workflow (state-derived
        // withdraw/withdraw-during-* action + withdrawal-reason note).
        services.AddSingleton<IReAccreditationWithdrawService, ReAccreditationWithdrawService>();
        // RA-337: bespoke continue-review workflow (audit-derived
        // continue-review-during-* action) that carries a work item on from
        // 'updated' once a caseworker has reviewed a query resubmission.
        // RA-523: for the duly-made origin this is now dead for new items —
        // resume-during-duly-made lands straight in assessment-in-progress — but
        // it is retained for the other origins and for legacy items already in
        // 'updated'.
        services.AddSingleton<
            IReAccreditationContinueReviewService,
            ReAccreditationContinueReviewService
        >();
        // RA-294/RA-297: thin notification service that appends a
        // 'site-added' audit entry whenever the operator backend reports a
        // new ORS/interim site added to the application. No state
        // transition — this is purely an audit-trail side effect.
        services.AddSingleton<IReAccreditationSiteAddedService, ReAccreditationSiteAddedService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapReAccreditationEndpoints();
    }

    /// <summary>
    /// RA-495 review: re-accreditation's own lifecycle routes are the shared
    /// Standard-workflow services limited to re-accreditation alone, so any
    /// other type is refused there as a type mismatch naming
    /// re-accreditation, exactly as before. They are keyed by the type id
    /// (<see cref="ReAccreditationType.Id"/>) so they cannot collide with the
    /// unkeyed all-types services behind the shared routes, and they share
    /// the one registered <see cref="ReAccreditationLifecycleStrategy"/>.
    /// </summary>
    private static void AddReAccreditationLifecycleServices(IServiceCollection services)
    {
        // RA-316: the submitted → duly-made transition and the side effect the
        // generic engine cannot perform — anchoring the 12-week SLA clock to
        // the regulator-entered payment date.
        services.AddKeyedSingleton<IStandardDulyMakingService>(
            ReAccreditationType.Id,
            (sp, _) => new StandardDulyMakingService(
                sp.GetRequiredService<IWorkItemPersistence>(),
                sp.GetRequiredService<IWorkItemRegistry>(),
                sp.GetServices<IWorkItemPostActionHook>(),
                sp.GetRequiredService<TimeProvider>(),
                Logger<StandardDulyMakingService>(sp),
                new StandardLifecycleStrategies<IStandardDulyMakingRules>([Strategy(sp)])
            )
        );
        // RA-410: the single-call decision hop (step 1 of a determination).
        services.AddKeyedSingleton<IStandardLogDecisionService>(
            ReAccreditationType.Id,
            (sp, _) => new StandardLogDecisionService(
                sp.GetRequiredService<IWorkItemPersistence>(),
                sp.GetRequiredService<IWorkItemService>(),
                sp.GetRequiredService<IWorkItemRegistry>(),
                StandardLifecycleStrategies.Of(Strategy(sp)),
                sp.GetRequiredService<StandardDecisionPush>(),
                Logger<StandardLogDecisionService>(sp)
            )
        );
        // RA-854: correcting the valid-from date before confirm contact.
        services.AddKeyedSingleton<IStandardChangeValidFromService>(
            ReAccreditationType.Id,
            (sp, _) => new StandardChangeValidFromService(
                sp.GetRequiredService<IWorkItemPersistence>(),
                StandardLifecycleStrategies.Of(Strategy(sp)),
                sp.GetRequiredService<TimeProvider>(),
                Logger<StandardChangeValidFromService>(sp)
            )
        );
        // RA-527: step 2 ("confirm applicant contact"): pre-commit
        // operator-journey push, then the approval or refusal service's single
        // write.
        services.AddKeyedSingleton<IStandardConfirmContactService>(
            ReAccreditationType.Id,
            (sp, _) => new StandardConfirmContactService(
                sp.GetRequiredService<IWorkItemPersistence>(),
                sp.GetRequiredService<IWorkItemRegistry>(),
                StandardLifecycleStrategies.Of(Strategy(sp)),
                sp.GetRequiredService<StandardDecisionPush>(),
                Logger<StandardConfirmContactService>(sp),
                sp.GetRequiredService<TimeProvider>()
            )
        );
    }

    private static ReAccreditationLifecycleStrategy Strategy(IServiceProvider sp) =>
        sp.GetRequiredService<ReAccreditationLifecycleStrategy>();

    private static ILogger Logger<T>(IServiceProvider sp) =>
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<T>();
}
