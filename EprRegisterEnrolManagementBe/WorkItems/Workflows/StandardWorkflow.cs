using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows;

/// <summary>
/// RA-739: the Standard workflow — duly making, assessment, query and
/// response, the two-step determination and withdrawal. It was
/// re-accreditation's state machine (RA-98 onwards) and is defined once here
/// so any case type that follows the same lifecycle references it through
/// <see cref="IWorkItemType.Workflow"/> rather than redeclaring it.
/// Re-accreditation follows it; add-ORS (RA-739) will too.
///
/// The state ids are the wire contract management-fe and mgmt-tests key off,
/// and every work item freezes these states and transitions into its
/// <see cref="WorkItemTemplateSnapshot"/> at submission. A change here
/// changes every type that references it, so it needs a new
/// <c>TemplateVersion</c> and snapshot migration on each of those types (see
/// <c>ReAccreditationType.TemplateVersion</c> for the version history).
/// The bespoke-service references in the comments below (duly making,
/// decision, confirm contact, resume, continue review) describe
/// re-accreditation's module endpoints, which are what reach the
/// <c>CallerInvocable: false</c> transitions today.
/// </summary>
public static class StandardWorkflow
{
    /// <summary>Stable identifier of the Standard workflow.</summary>
    public const string Id = "standard";

    private const string ContinueReviewActionLabel = "Continue review";
    private const string QueryActionLabel = "Query";
    private const string ResumeActionLabel = "Resume";
    private const string StartAssessmentActionLabel = "Assessment started";
    private const string WithdrawActionLabel = "Withdraw";

    /// <summary>RA-527: the step 1 approval state (approved, applicant not yet contacted).</summary>
    public const string ApprovedPendingContactStateId = "approved-pending-contact";

    /// <summary>RA-527: the step 1 approval transition, awaiting-decision → approved-pending-contact.</summary>
    public const string MakeDeterminationApprovedActionId = "make-determination-approved";

    /// <summary>RA-527: display name of <see cref="MakeDeterminationApprovedActionId"/>.</summary>
    public const string MakeDeterminationApprovedDisplayName = "Make determination: Approved";

    /// <summary>
    /// RA-527: the step 2 approval transition ("confirm applicant contact"),
    /// approved-pending-contact → approved.
    /// </summary>
    public const string ConfirmContactApprovedActionId = "confirm-contact-approved";

    /// <summary>RA-527: the terminal "Granted" state an approval reaches at step 2.</summary>
    public const string ApprovedStateId = "approved";

    /// <summary>RA-527: display name of the step 2 ("confirm applicant contact") transition.</summary>
    public const string ConfirmContactDisplayName = "Confirm applicant contact";

    /// <summary>RA-527: the step 1 refusal state (refused, applicant not yet contacted).</summary>
    public const string RejectedPendingContactStateId = "rejected-pending-contact";

    /// <summary>RA-527: the step 1 refusal transition, awaiting-decision → rejected-pending-contact.</summary>
    public const string MakeDeterminationRejectedActionId = "make-determination-rejected";

    /// <summary>RA-527: display name of <see cref="MakeDeterminationRejectedActionId"/>.</summary>
    public const string MakeDeterminationRejectedDisplayName = "Make determination: Refused";

    /// <summary>
    /// RA-527: the step 2 refusal transition ("confirm applicant contact"),
    /// rejected-pending-contact → rejected.
    /// </summary>
    public const string ConfirmContactRejectedActionId = "confirm-contact-rejected";

    /// <summary>RA-527: the terminal "Refused" state a refusal reaches at step 2.</summary>
    public const string RejectedStateId = "rejected";

    /// <summary>
    /// RA-527 follow-up: the state a Duly made case moves to when a regulator
    /// starts work on it ("Assessment started"). It reads "Duly made", exactly
    /// like 'duly-made', and is never pushed to the operator journey.
    /// </summary>
    public const string AssessmentStartedStateId = "assessment-started";

    /// <summary>The terminal "Withdrawn" state.</summary>
    public const string WithdrawnStateId = "withdrawn";

    /// <summary>The state a determination is recorded from ("Awaiting decision").</summary>
    public const string AwaitingDecisionStateId = "awaiting-decision";

    /// <summary>
    /// RA-884: duly making a queried item whose query was raised before it was
    /// duly made. A self-loop on <c>queried</c>: the query stays open, and the
    /// item's query origin becomes duly made (<c>StandardQueriedOrigin</c>).
    /// </summary>
    public const string DulyMakeWhilstQueriedActionId = "duly-make-during-query";

    /// <summary>
    /// RA-884: a determination's close of an open query, recorded in the
    /// determination's own write: <c>queried</c> → <c>awaiting-decision</c>.
    /// </summary>
    public const string CloseQueryForDeterminationActionId = "close-query-for-determination";

    /// <summary>RA-884: display name of <see cref="CloseQueryForDeterminationActionId"/>, as the history shows it.</summary>
    public const string CloseQueryForDeterminationDisplayName = "Query closed by determination";

    /// <summary>
    /// Whether the case is closed (Granted, Refused or Withdrawn), for the lifecycle services that
    /// refuse to act on one. Enumerated rather than read off the template: an item must be refused
    /// even when its frozen snapshot is too old to carry terminal metadata.
    /// </summary>
    public static bool IsFinalState(string? stateId) =>
        string.Equals(stateId, ApprovedStateId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(stateId, RejectedStateId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(stateId, WithdrawnStateId, StringComparison.OrdinalIgnoreCase);

    // RA-324 (AC06): state DisplayNames align with the prototype "Applications"
    // design. Only the labels change here — the state ids are the wire contract
    // the management-fe and mgmt-tests key off and MUST stay exactly as they
    // are. Per literal AC06 this deliberately makes 'assessment-in-progress'
    // and the existing 'updated' state both display "Updated"; that clash is
    // accepted, not reconciled.
    private static readonly WorkItemState s_submitted = new("submitted", "Not started");
    private static readonly WorkItemState s_dulyMade = new("duly-made", "Duly made");

    // RA-527 follow-up: a Duly made case a regulator has started work on. It
    // reads "Duly made", exactly like 'duly-made', because starting a case is
    // not a response to anything: "Updated" is kept for a query response or a
    // deadline change. It is internal to the Case Management service —
    // StandardStatusPushHook never pushes a move onto it, so the
    // operator stays DulyMade. Declared straight after 'duly-made' because the
    // status sort rank is the declaration order (WorkItemSort.StatusRank).
    private static readonly WorkItemState s_assessmentStarted = new(
        AssessmentStartedStateId,
        "Duly made"
    );
    private static readonly WorkItemState s_assessmentInProgress = new(
        "assessment-in-progress",
        "Updated"
    );
    private static readonly WorkItemState s_awaitingDecision = new(
        AwaitingDecisionStateId,
        "Awaiting decision"
    );

    // RA-211: not terminal — a queried application is paused pending regulator
    // clarification, not a closed outcome like approved/rejected/withdrawn.
    // RA-311/MBE-1: the resume-during-* transitions below are the way out,
    // one per originating state.
    private static readonly WorkItemState s_queried = new("queried", "Queried");

    // RA-337: not terminal — a resubmitted-but-not-yet-reviewed application.
    // resume-during-* lands here (instead of jumping straight back to the
    // originating state) so the Case Management service has a distinct status to show a caseworker
    // that a query response has arrived. continue-review-during-* is the way
    // out, one per originating state, resolved server-side by
    // ReAccreditationContinueReviewService from the resume-during-* action
    // that put the item here.
    private static readonly WorkItemState s_updated = new("updated", "Updated");

    // RA-527: step 1 of the two-step determination. The regulator has
    // approved and the accreditation number is minted, but the applicant has
    // not yet been contacted, so the outcome is not applied: nothing is pushed
    // to the operator journey, the SLA clock keeps running and no email is
    // sent. Not terminal. Step 2 ("confirm applicant contact") moves it on to
    // 'approved'.
    private static readonly WorkItemState s_approvedPendingContact = new(
        ApprovedPendingContactStateId,
        "Approved"
    );
    private static readonly WorkItemState s_approved = new(
        ApprovedStateId,
        "Granted",
        IsTerminal: true
    );

    // RA-527: step 1 of the two-step determination for a refusal. The
    // regulator has refused, but the applicant has not yet been contacted, so
    // the outcome is not applied: nothing is pushed to the operator journey
    // and the SLA clock keeps running (no email is sent for a refusal at all,
    // RA-211). Not terminal. Step 2 ("confirm applicant contact") moves it on
    // to 'rejected'. It reads "Refused", the same as the final 'rejected'
    // state (an earlier, unreleased build of v17 had a different label, which
    // ReAccreditationPendingContactSnapshotMigration corrects).
    private static readonly WorkItemState s_rejectedPendingContact = new(
        RejectedPendingContactStateId,
        "Refused"
    );
    private static readonly WorkItemState s_rejected = new(
        RejectedStateId,
        "Refused",
        IsTerminal: true
    );
    private static readonly WorkItemState s_withdrawn = new(
        WithdrawnStateId,
        "Withdrawn",
        IsTerminal: true
    );

    private static readonly IReadOnlyCollection<WorkItemState> s_states =
    [
        s_submitted,
        s_dulyMade,
        s_assessmentStarted,
        s_assessmentInProgress,
        s_awaitingDecision,
        s_queried,
        s_updated,
        s_approvedPendingContact,
        s_approved,
        s_rejectedPendingContact,
        s_rejected,
        s_withdrawn,
    ];

    private static readonly IReadOnlyCollection<WorkItemTransition> s_transitions =
    [
        // RA-316: duly making. Handled exclusively by
        // StandardDulyMakingService via
        // POST /work-items/re-accreditation/{id}/duly-make.
        //
        // CallerInvocable is false for the same reason approve is not
        // registered at all: the bespoke endpoint carries side effects the
        // generic engine cannot perform — it anchors the 12-week SLA clock to
        // the regulator-entered payment date (RA-316 AC06), not to now. A
        // caller reaching this through /work-items/{id}/actions/duly-make would
        // move the item to duly-made with no payment date and therefore no
        // clock, silently defeating the SLA.
        new WorkItemTransition(
            "duly-make",
            "Duly make",
            s_submitted.Id,
            s_dulyMade.Id,
            CallerInvocable: false
        ),
        // RA-884 (re-accreditation v20): duly making whilst a query raised
        // before duly making is open. A self-loop, so the query stays open;
        // StandardDulyMakingService records the payment date and starts the
        // SLA clock exactly as for 'duly-make', and the query's origin becomes
        // duly made, so the operator's response resumes via
        // resume-during-duly-made and a determination may be made whilst it is
        // still open. CallerInvocable is false for the same reason as
        // 'duly-make': the clock needs the bespoke endpoint.
        new WorkItemTransition(
            DulyMakeWhilstQueriedActionId,
            "Duly make",
            s_queried.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        // RA-595: moves a duly-made case into assessment. Goes through the
        // generic action path, so the action-applied audit entry applies;
        // ReAccreditationNotificationHook has no template for it, so no email
        // is sent. Replaced payment-received (removed at v16).
        // RA-527 follow-up (v18): lands on 'assessment-started' ("Duly made"),
        // not 'assessment-in-progress' ("Updated"), and is not pushed to the
        // operator journey (StandardStatusPushHook excludes any move
        // onto 'assessment-started'), so the operator stays DulyMade.
        new WorkItemTransition(
            "start-assessment",
            StartAssessmentActionLabel,
            s_dulyMade.Id,
            s_assessmentStarted.Id
        ),
        // SLA extension is a self-loop on assessment-in-progress so an
        // assessor can record an extension at any time during assessment.
        new WorkItemTransition(
            "sla-extend",
            "Extend SLA",
            s_assessmentInProgress.Id,
            s_assessmentInProgress.Id
        ),
        // RA-351: SLA extension is also a self-loop on 'queried'. A queried
        // application is paused pending clarification but its SLA clock may
        // still be at risk, so the regulator must be able to Extend/Override
        // the SLA here just as during assessment. Same action id
        // ('sla-extend'), same DisplayName — the engine keys transitions per
        // from-state, so two 'sla-extend' entries coexist and Project() emits
        // whichever matches the item's state. The FE derives both the Extend
        // and Override SLA links from this single projected action. Only
        // 'queried' is added: the story is scoped to that state and, unlike
        // withdraw, there is no paired 'updated' requirement.
        new WorkItemTransition(
            "sla-extend",
            "Extend SLA",
            s_queried.Id,
            s_queried.Id
        ),
        // RA-527 follow-up (v18): a deadline change on a started case
        // ('assessment-started', "Duly made") is a real MOVE to
        // 'assessment-in-progress' ("Updated"), not a self-loop, so both the
        // regulator and the operator see that something changed. Same action
        // id as the self-loops above. SlaService.ExtendAsync applies it in the
        // same write as the deadline change, and StandardStatusPushHook
        // then pushes 'assessment-in-progress' (Updated) to the operator.
        // CallerInvocable is false so the generic action route cannot move a
        // started case to Updated without a deadline change.
        new WorkItemTransition(
            "sla-extend",
            "Extend SLA",
            s_assessmentStarted.Id,
            s_assessmentInProgress.Id,
            CallerInvocable: false
        ),
        // RA-410: 'awaiting-decision' survives as an internal hop, but no
        // caseworker clicks through it any more. Recording a decision is a
        // single call to POST /work-items/re-accreditation/{id}/decision,
        // which applies this transition and then the outcome server-side, so
        // a failure between the two cannot strand an application in
        // 'awaiting-decision' with no way forward.
        //
        // CallerInvocable is false to make that the only route. Left
        // invocable, the generic action endpoint would keep offering a
        // "Submit for decision" button whose only effect is to park an
        // application in the intermediate state this story exists to hide.
        new WorkItemTransition(
            "submit-for-decision",
            "Submit for decision",
            s_assessmentInProgress.Id,
            s_awaitingDecision.Id,
            CallerInvocable: false
        ),
        // RA-527 follow-up (v18): the same hop from a started case, reusing the
        // action id (the engine keys transitions per from-state, as sla-extend
        // does). Still CallerInvocable: false — only
        // POST /work-items/re-accreditation/{id}/decision reaches it.
        new WorkItemTransition(
            "submit-for-decision",
            "Submit for decision",
            s_assessmentStarted.Id,
            s_awaitingDecision.Id,
            CallerInvocable: false
        ),
        // RA-884 (re-accreditation v20): a determination's close of an open
        // query, when the query's origin is duly made or later: the operator
        // can no longer respond. Declared for the record and the rules check;
        // the engine never applies it. The type's step 1 write records it
        // together with the determination, in one write
        // (StandardQueriedOrigin.CloseForDetermination), and
        // StandardLogDecisionService then pushes the close to the operator
        // journey. CallerInvocable is false so the generic action route
        // cannot close the query with no determination and no push.
        new WorkItemTransition(
            CloseQueryForDeterminationActionId,
            CloseQueryForDeterminationDisplayName,
            s_queried.Id,
            s_awaitingDecision.Id,
            CallerInvocable: false
        ),
        // RA-132: approve is handled exclusively by ReAccreditationApprovalService,
        // reached only via POST /work-items/re-accreditation/{id}/decision
        // (RA-527 removed the old bespoke /approve route). The transition is NOT
        // registered here so the generic engine rejects any attempt to call
        // /work-items/{id}/actions/approve, preventing a caller from bypassing the
        // bespoke side-effects (accreditation id issuance, SLA clock stop, queued
        // publishing job).
        //
        // RA-527: the single-step 'reject' transition (RA-410, awaiting-decision
        // -> rejected) is gone for the same reason: a refusal is now the two
        // steps below (make-determination-rejected, then
        // confirm-contact-rejected). The target state stays 'rejected' and
        // stored audit entries that name 'reject' are untouched.
        //
        // RA-527: step 1 of an approval. Applied by
        // ReAccreditationApprovalService.RecordApprovedDeterminationAsync,
        // reached only via POST /work-items/re-accreditation/{id}/decision,
        // which mints the accreditation number and stamps it on the payload in
        // the same write. CallerInvocable is false for the same reason as
        // reject above: the generic action route would move the item without
        // a number. Nothing is pushed to the operator journey for it (see
        // StandardStatusPushHook) and no email is sent.
        new WorkItemTransition(
            MakeDeterminationApprovedActionId,
            MakeDeterminationApprovedDisplayName,
            s_awaitingDecision.Id,
            s_approvedPendingContact.Id,
            CallerInvocable: false
        ),
        // RA-527: step 2 of an approval ("confirm applicant contact"). Applied
        // by ReAccreditationApprovalService.ApproveAsync, reached only via
        // POST /work-items/re-accreditation/{id}/confirm-contact, which pushes
        // the outcome to the operator journey BEFORE this write, then stops
        // the SLA clock, queues publishing and sends the Decision email.
        // CallerInvocable is false so the generic action route cannot apply
        // the outcome without any of that.
        new WorkItemTransition(
            ConfirmContactApprovedActionId,
            ConfirmContactDisplayName,
            s_approvedPendingContact.Id,
            s_approved.Id,
            CallerInvocable: false
        ),
        // RA-527: step 1 of a refusal. Applied by
        // ReAccreditationRefusalService.RecordRefusedDeterminationAsync,
        // reached only via POST /work-items/re-accreditation/{id}/decision. No
        // number is minted. CallerInvocable is false so the generic action
        // route cannot record a determination without its audit entry.
        // Nothing is pushed to the operator journey for it (see
        // StandardStatusPushHook) and no email is sent.
        new WorkItemTransition(
            MakeDeterminationRejectedActionId,
            MakeDeterminationRejectedDisplayName,
            s_awaitingDecision.Id,
            s_rejectedPendingContact.Id,
            CallerInvocable: false
        ),
        // RA-527: step 2 of a refusal ("confirm applicant contact"). Applied
        // by ReAccreditationRefusalService.RefuseAsync, reached only via
        // POST /work-items/re-accreditation/{id}/confirm-contact, which pushes
        // the outcome to the operator journey BEFORE this write, which stops
        // the SLA clock. No email (RA-211: regulators send refusal notices
        // themselves) and nothing to publish. CallerInvocable is false so the
        // generic action route cannot apply the outcome without the push.
        new WorkItemTransition(
            ConfirmContactRejectedActionId,
            ConfirmContactDisplayName,
            s_rejectedPendingContact.Id,
            s_rejected.Id,
            CallerInvocable: false
        ),
        // RA-211 / RA-291: a case worker can query an application from any
        // pre-decision state when they need clarification before proceeding.
        // There is deliberately no transition
        // out of 'queried' back to 'queried': an application awaiting a
        // response cannot be queried again.
        //
        // RA-000 (v19): CallerInvocable is false on all five. A query is more
        // than the state change: ReAccreditationQueryService self-assigns the
        // querier, stamps payload.currentQuery (which the query push to the
        // operator backend and the Queried email read) and records the
        // application-queried audit entry. Applied through the generic action
        // endpoint, none of that happened and the push and email went out with
        // no query or the previous one.
        new WorkItemTransition(
            "query-during-duly-making",
            QueryActionLabel,
            s_submitted.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "query-during-duly-made",
            QueryActionLabel,
            s_dulyMade.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "query-during-assessment",
            QueryActionLabel,
            s_assessmentInProgress.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        // RA-527 follow-up (v18): a started case ('assessment-started', "Duly
        // made") is queried through the same action id. The resume and
        // Continue review services work back from this id, so a response
        // lands on 'updated' (resume-during-assessment) and Continue review on
        // 'assessment-in-progress' (continue-review-during-assessment), exactly
        // as for a case under assessment. Neither ever returns the case to
        // 'assessment-started'.
        new WorkItemTransition(
            "query-during-assessment",
            QueryActionLabel,
            s_assessmentStarted.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "query-during-decision",
            QueryActionLabel,
            s_awaitingDecision.Id,
            s_queried.Id,
            CallerInvocable: false
        ),
        // RA-311/MBE-1: the inverse of the four query-during-* transitions
        // above, one per originating state, so a resubmitted application
        // moves out of 'queried'. Which one applies is resolved server-side
        // (ReAccreditationResumeService) from the work item's own
        // 'application-queried' audit history, never chosen by the caller.
        // RA-337: these land on 'updated' rather than jumping straight back
        // to the originating state — see continue-review-during-* below.
        //
        // Security review (RA-311/MBE-1): CallerInvocable is false on all
        // four. Unlike query-during-* (non-invocable for a different reason,
        // RA-000 above), these four transitions all share the
        // same FromStateId ('queried'), so the engine's normal from-state
        // guard cannot tell them apart — a caller who could invoke them
        // directly via the generic action endpoint could pick any of the
        // four target states regardless of which state the item was
        // actually queried from, bypassing ReAccreditationResumeService's
        // audit-history resolution and the validation/audit trail it
        // performs, and skipping intermediate states/tasks entirely.
        new WorkItemTransition(
            "resume-during-duly-making",
            ResumeActionLabel,
            s_queried.Id,
            s_updated.Id,
            CallerInvocable: false
        ),
        // RA-523: this ONE resume transition lands the item straight in
        // assessment-in-progress, not the shared 'updated' waypoint the other
        // three use. An application queried after it was duly made has
        // already had its payment recorded and its SLA clock anchored at duly
        // making, so once the operator responds there is nothing left to do
        // before assessment: it is decision-ready. Landing it here (which
        // displays as "Updated", RA-324 AC06, and from which /decision is
        // reachable) means no forward button and no return trip to
        // 'duly-made' — the behaviour Tom rejected. The querier is
        // re-assigned by ReAccreditationResumeService.RestoreQuerierAssignment
        // after this transition, exactly as for the other three origins.
        //
        // The other three resume-during-* still land on 'updated': a
        // submitted-origin item must still be duly made, and
        // assessment/decision-origin items must still be reviewed via
        // continue-review. Only the duly-made origin is decision-ready on
        // resume, so only this one is retargeted.
        new WorkItemTransition(
            "resume-during-duly-made",
            ResumeActionLabel,
            s_queried.Id,
            s_assessmentInProgress.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "resume-during-assessment",
            ResumeActionLabel,
            s_queried.Id,
            s_updated.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "resume-during-decision",
            ResumeActionLabel,
            s_queried.Id,
            s_updated.Id,
            CallerInvocable: false
        ),
        // RA-337: the inverse of the four resume-during-* transitions above,
        // one per originating state, so a work item a caseworker has
        // finished reviewing in 'updated' moves on to wherever it was
        // queried from. Which one applies is resolved server-side
        // (ReAccreditationContinueReviewService) from the work item's own
        // resume-during-* audit entry, never chosen by the caller.
        //
        // Security review (RA-311/MBE-1): CallerInvocable is false for the
        // same reason as resume-during-* above — all four share FromStateId
        // 'updated', so a directly-invoked caller choice would bypass
        // ReAccreditationContinueReviewService's audit-history resolution
        // and could send the item to the wrong (attacker-chosen) stage.
        new WorkItemTransition(
            "continue-review-during-duly-making",
            ContinueReviewActionLabel,
            s_updated.Id,
            s_submitted.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "continue-review-during-duly-made",
            ContinueReviewActionLabel,
            s_updated.Id,
            s_dulyMade.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "continue-review-during-assessment",
            ContinueReviewActionLabel,
            s_updated.Id,
            s_assessmentInProgress.Id,
            CallerInvocable: false
        ),
        new WorkItemTransition(
            "continue-review-during-decision",
            ContinueReviewActionLabel,
            s_updated.Id,
            s_awaitingDecision.Id,
            CallerInvocable: false
        ),
        // Withdrawal is always available before a decision is recorded, so an
        // organisation can withdraw at any point during review.
        new WorkItemTransition(
            "withdraw",
            WithdrawActionLabel,
            s_submitted.Id,
            s_withdrawn.Id
        ),
        new WorkItemTransition(
            "withdraw-during-duly-made",
            WithdrawActionLabel,
            s_dulyMade.Id,
            s_withdrawn.Id
        ),
        new WorkItemTransition(
            "withdraw-during-assessment",
            WithdrawActionLabel,
            s_assessmentInProgress.Id,
            s_withdrawn.Id
        ),
        // RA-527 follow-up (v18): a started case ('assessment-started', "Duly
        // made") is withdrawn through the same action id. The Withdrawn email
        // and the status push hook's withdraw exclusion are keyed by action id
        // (or by the 'withdrawn' to-state), so neither needs to change.
        new WorkItemTransition(
            "withdraw-during-assessment",
            WithdrawActionLabel,
            s_assessmentStarted.Id,
            s_withdrawn.Id
        ),
        new WorkItemTransition(
            "withdraw-during-decision",
            WithdrawActionLabel,
            s_awaitingDecision.Id,
            s_withdrawn.Id
        ),
        // RA-252: an operator can withdraw an application awaiting a query
        // response too — unlike resume-during-*/continue-review-during-*
        // there is only one possible target state (withdrawn) from
        // 'queried', so this is CallerInvocable (default) with no ambiguity
        // for the engine's from-state guard to resolve.
        new WorkItemTransition(
            "withdraw-during-query",
            WithdrawActionLabel,
            s_queried.Id,
            s_withdrawn.Id
        ),
        // RA-252: an operator can also withdraw an application sitting in
        // 'updated' — a query response has arrived but a caseworker has not
        // yet reviewed it via continue-review-during-*. As with
        // withdraw-during-query, there is only one possible target state
        // (withdrawn) from 'updated', so this is CallerInvocable (default)
        // with no ambiguity for the engine's from-state guard to resolve.
        new WorkItemTransition(
            "withdraw-during-updated",
            WithdrawActionLabel,
            s_updated.Id,
            s_withdrawn.Id
        ),
    ];

    /// <summary>
    /// The one shared instance. Declared last so the states and transitions it
    /// wraps are initialised first.
    /// </summary>
    public static readonly WorkItemWorkflow Definition = new(
        Id,
        s_submitted,
        s_states,
        s_transitions
    );

    /// <summary>
    /// The Standard workflow under its own <paramref name="workflowId"/>, with
    /// every <c>withdraw*</c> declaration made <c>CallerInvocable: false</c>.
    /// For a type with no withdraw service (add-ORS, RA-495 review; the ORS
    /// update, RA-682): the status push hook never pushes a move onto
    /// <c>withdrawn</c>, so the operator journey would never hear of it.
    /// States, targets and every other transition are the Standard
    /// workflow's, so the shared lifecycle services and the push hook's
    /// exclusions work unchanged. <see cref="Definition"/> itself is left
    /// alone because re-accreditation withdraws through it.
    /// </summary>
    internal static WorkItemWorkflow WithdrawNotCallerInvocable(string workflowId) =>
        Definition with
        {
            Id = workflowId,
            Transitions = Definition
                .Transitions.Select(t => IsWithdraw(t) ? t with { CallerInvocable = false } : t)
                .ToList(),
        };

    // A withdraw is any move onto the Withdrawn state, not an action-id
    // prefix: the push hook never pushes a move onto withdrawn.
    private static bool IsWithdraw(WorkItemTransition transition) =>
        transition.ToStateId == WithdrawnStateId;
}
