using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: records a final determination (step 1 of two) on a
/// Standard-workflow work item in one caller-visible operation.
/// </summary>
internal interface IStandardLogDecisionService
{
    /// <summary>
    /// Move a work item from <c>assessment-started</c> or
    /// <c>assessment-in-progress</c> through <c>awaiting-decision</c> to the
    /// non-terminal pending-contact state for <paramref name="outcome"/>,
    /// applying both hops server-side. Also accepts an item already in
    /// <c>awaiting-decision</c>, so a call that failed between the hops is
    /// finished by replaying it.
    ///
    /// RA-495 AC6: <paramref name="effectiveDate"/> is the date an approval
    /// takes effect from, required (and checked, <see cref="StandardEffectiveDate"/>)
    /// when approving a type that
    /// <see cref="IStandardLifecycleStrategy.TakesEffectiveDate"/>. A refusal of
    /// such a type records the submission date instead; any other call ignores it.
    /// </summary>
    Task<WorkItemActionResult> LogDecisionAsync(
        Guid workItemId,
        StandardDecisionOutcome outcome,
        DateOnly? effectiveDate,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    );

    /// <summary>A determination with no effective date, as a type that takes none records.</summary>
    Task<WorkItemActionResult> LogDecisionAsync(
        Guid workItemId,
        StandardDecisionOutcome outcome,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    ) => LogDecisionAsync(workItemId, outcome, effectiveDate: null, user, cancellationToken);
}

/// <summary>
/// RA-495: make determination shared by every type that opts in to the
/// Standard-workflow lifecycle; re-accreditation's RA-410 / RA-527 service,
/// moved here unchanged except that the type check is now "has the type
/// opted in" and the writes (including re-accreditation's accreditation
/// number minting) are the type's own
/// (<see cref="IStandardLifecycleStrategy.Determinations"/>).
///
/// RA-410: <c>submit-for-decision</c> and both step 1 transitions are
/// <see cref="WorkItemTransition.CallerInvocable"/> <c>false</c>, so this is
/// the only route to them. RA-527: a determination is step 1 of two. Nothing
/// is applied: no operator-journey push, no SLA clock stop and no email;
/// those belong to confirm contact (<see cref="IStandardConfirmContactService"/>),
/// so the operator never learns the outcome before the regulator has
/// contacted them.
///
/// RA-884: a determination may also be made whilst a query is open, once the
/// item is duly made (<see cref="StandardQueriedOrigin"/>), and from the
/// <c>updated</c> waypoint a response leaves it in. Each takes one more hop
/// first, through the engine like <c>submit-for-decision</c>, so every
/// intermediate state is one this service accepts and a failed call is
/// finished by replaying it:
/// <list type="bullet">
///   <item><c>queried</c>: <c>close-query-for-determination</c> to
///   <c>awaiting-decision</c>, which closes the query. The operator journey is
///   told FIRST, through the decision push (<see cref="StandardDecisionPush"/>,
///   the confirm-contact pre-commit gate's pipeline), because it refuses the
///   final outcome at confirm contact while its own query is still open: a
///   best-effort push after the commit could strand step 2. If the push fails
///   nothing is written but the <c>status-push-failed</c> entry (500, retry).
///   The determination then records <c>queryOpen: "true"</c>
///   (<see cref="StandardQueriedOrigin.FlagQueryOpen"/>). No email is sent
///   for the close: no notification hook maps the action.</item>
///   <item><c>updated</c>: the <c>continue-review-during-*</c> hop Continue
///   review would take (<see cref="StandardUpdatedOrigin"/>), when it lands in
///   assessment or <c>awaiting-decision</c>; a query raised before duly making
///   is refused. The query was answered, so this is a normal determination
///   (the reply-race case, RA-884 Q19).</item>
/// </list>
/// </summary>
internal sealed class StandardLogDecisionService(
    IWorkItemPersistence persistence,
    IWorkItemService engine,
    IWorkItemRegistry registry,
    StandardLifecycleStrategies strategies,
    StandardDecisionPush decisionPush,
    ILogger logger,
    TimeProvider? timeProvider = null
) : IStandardLogDecisionService
{
    private const string AssessmentStateId = "assessment-in-progress";
    private const string AwaitingDecisionStateId = "awaiting-decision";
    private const string SubmitForDecisionActionId = "submit-for-decision";

    // A call whose first hop lost a race (the operator answered the query
    // while the close was being pushed) is re-evaluated once, from the state
    // the item is then in.
    private const int MaxPasses = 2;

    private const int MaxHopAttempts = 3;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<WorkItemActionResult> LogDecisionAsync(
        Guid workItemId,
        StandardDecisionOutcome outcome,
        DateOnly? effectiveDate,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(user);

        // Checked here as well as by the engine so the caller gets a 401 for a
        // missing identity before any state is touched, rather than after the
        // first of the two hops has already landed.
        if (StandardLifecycleAudit.RequireActorIdentity(user) is { } identityFailure)
        {
            return identityFailure;
        }

        var pass = await DecideAsync(workItemId, outcome, effectiveDate, user, cancellationToken);
        for (var attempt = 2; pass.LostRace && attempt <= MaxPasses; attempt++)
        {
            pass = await DecideAsync(workItemId, outcome, effectiveDate, user, cancellationToken);
        }

        return pass.Result;
    }

    /// <summary>
    /// One pass's result, and whether its first hop lost a race with another
    /// writer (the item had left the state the pass started from).
    /// </summary>
    private readonly record struct Pass(WorkItemActionResult Result, bool LostRace = false);

    private async Task<Pass> DecideAsync(
        Guid workItemId,
        StandardDecisionOutcome outcome,
        DateOnly? effectiveDate,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var workItem = await persistence.GetByIdAsync(workItemId, cancellationToken);

        if (workItem is null)
        {
            return new Pass(
                WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.WorkItemNotFound,
                    $"No work item exists with id '{workItemId}'."
                )
            );
        }

        if (strategies.Find(workItem.TypeId) is not { } strategy)
        {
            return new Pass(strategies.NotOptedIn(workItemId, workItem.TypeId));
        }

        var isApproval = outcome == StandardDecisionOutcome.Approved;

        // RA-527: a determination is step 1 of two — it lands in the
        // non-terminal pending-contact state for its outcome.
        var targetStateId = isApproval
            ? StandardWorkflow.ApprovedPendingContactStateId
            : StandardWorkflow.RejectedPendingContactStateId;
        var finalStateId = isApproval ? StandardWorkflow.ApprovedStateId : StandardWorkflow.RejectedStateId;

        // Resolved as the engine resolves it (frozen snapshot, else the live
        // registered type). No template at all (an unregistered type with no
        // snapshot) declares nothing, so it is refused the same way, as the
        // sibling Standard* services refuse it.
        var template = WorkItemEngineRules.ResolveTemplate(workItem, registry);

        var entry = CheckEntryState(workItem, template, targetStateId, finalStateId);
        if (entry is null)
        {
            return new Pass(
                WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.InvalidTransition,
                    $"A decision can only be recorded for a work item in '{StandardWorkflow.AssessmentStartedStateId}', "
                        + $"'{AssessmentStateId}' or '{AwaitingDecisionStateId}', or one queried or updated after it "
                        + $"was duly made, but {workItemId} is in '{workItem.StateId}'."
                )
            );
        }

        if (entry.Value.Result is { } entryResult)
        {
            return new Pass(entryResult);
        }

        // RA-495 AC6: checked before anything is written, like the template
        // below. Only a type that takes one records a date: an approval's is
        // the one entered; a refusal's is the submission date.
        var (dateFailure, determinationEffectiveDate) = ResolveEffectiveDate(
            strategy,
            workItem,
            isApproval,
            effectiveDate
        );
        if (dateFailure is not null)
        {
            return new Pass(dateFailure);
        }

        // RA-527: checked here, before any mint and the hop, so an item still
        // on older rules (its snapshot not yet migrated) is refused with
        // nothing written rather than parked in 'awaiting-decision' first.
        // RA-884: likewise the first hop out of 'queried' or 'updated'.
        var stepOneActionId = isApproval
            ? StandardWorkflow.MakeDeterminationApprovedActionId
            : StandardWorkflow.MakeDeterminationRejectedActionId;
        foreach (var required in new[] { stepOneActionId, entry.Value.FirstHop?.ActionId })
        {
            if (required is not null && template?.Transitions.Any(t => Is(t.ActionId, required)) != true)
            {
                return new Pass(
                    WorkItemActionResult.Failure(
                        WorkItemActionFailureCode.InvalidTransition,
                        $"Work item {workItemId} is on template '{workItem.TemplateVersion}', which does not "
                            + $"declare '{required}'."
                    )
                );
            }
        }

        var hops = new Hops(workItem, template, strategy, entry.Value);
        return isApproval
            ? await RecordApprovalAsync(hops, determinationEffectiveDate, user, cancellationToken)
            : await RecordRefusalAsync(hops, determinationEffectiveDate, user, cancellationToken);
    }

    /// <summary>
    /// RA-884: a hop taken before the usual ones: closing an open query
    /// (<see cref="ClosesQuery"/>, pushed to the operator journey first) or
    /// leaving the <c>updated</c> waypoint.
    /// </summary>
    private sealed record FirstHop(string ActionId, bool ClosesQuery);

    /// <summary>
    /// What <see cref="CheckEntryState"/> decided: a result to hand straight
    /// back (an idempotent replay or a refusal), or, when the call may
    /// proceed, the hops still needed: RA-884's first hop, if any, then
    /// whether the <c>submit-for-decision</c> hop is still needed.
    /// </summary>
    private readonly record struct EntryCheck(
        WorkItemActionResult? Result,
        bool NeedsSubmitForDecision,
        FirstHop? FirstHop = null
    );

    /// <summary>The loaded item and everything the hops need from it.</summary>
    private sealed record Hops(
        WorkItem WorkItem,
        IWorkItemTemplate? Template,
        IStandardLifecycleStrategy Strategy,
        EntryCheck Entry
    );

    /// <summary>
    /// The entry-state checks, in order. Returns null for a state a decision
    /// cannot be recorded from (the caller words that refusal).
    ///
    /// A double-click, or a client retrying a response it never received,
    /// must not fail: only a replay of the SAME outcome is a no-op (on its
    /// pending-contact or its final state); an item already decided the other
    /// way is a genuine conflict. The accepted entry states are
    /// 'assessment-started' and 'assessment-in-progress' (both take the
    /// submit-for-decision hop first), 'awaiting-decision' (so an
    /// application stranded mid-hop is finished by the identical call) and,
    /// RA-884, 'queried' and 'updated' once the item is duly made.
    /// </summary>
    private EntryCheck? CheckEntryState(
        WorkItem workItem,
        IWorkItemTemplate? template,
        string targetStateId,
        string finalStateId
    )
    {
        if (Is(workItem.StateId, targetStateId) || Is(workItem.StateId, finalStateId))
        {
            logger.LogInformation(
                "Log-decision for work item {WorkItemId} is a no-op: already in state '{StateId}'.",
                workItem.Id,
                workItem.StateId
            );
            return new EntryCheck(WorkItemActionResult.IdempotentReplay(workItem), false);
        }

        if (StandardWorkflow.IsFinalState(workItem.StateId))
        {
            return new EntryCheck(
                WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.TerminalState,
                    $"Work item {workItem.Id} is in terminal state '{workItem.StateId}'; no decision can be recorded."
                ),
                false
            );
        }

        if (Is(workItem.StateId, StandardQueryActions.QueriedStateId))
        {
            return CheckQueried(workItem);
        }

        if (Is(workItem.StateId, StandardUpdatedOrigin.StateId))
        {
            return CheckUpdated(workItem, template);
        }

        var needsSubmitForDecision =
            Is(workItem.StateId, AssessmentStateId)
            || Is(workItem.StateId, StandardWorkflow.AssessmentStartedStateId);

        return needsSubmitForDecision || Is(workItem.StateId, AwaitingDecisionStateId)
            ? new EntryCheck(null, needsSubmitForDecision)
            : null;
    }

    /// <summary>
    /// RA-884: a queried item may be determined once it is duly made (AC05:
    /// one queried before it was duly made must be duly made first). The
    /// close lands it in 'awaiting-decision', so no submit-for-decision hop.
    /// </summary>
    private static EntryCheck CheckQueried(WorkItem workItem)
    {
        var originStateId = StandardQueriedOrigin.ResolveOriginStateId(workItem);
        return StandardQueriedOrigin.IsPastDulyMaking(originStateId)
            ? new EntryCheck(
                null,
                false,
                new FirstHop(StandardWorkflow.CloseQueryForDeterminationActionId, ClosesQuery: true)
            )
            : new EntryCheck(
                WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.InvalidTransition,
                    $"Work item {workItem.Id} is queried but has not been duly made "
                        + $"(queried from '{originStateId ?? "(unknown)"}'), so no decision can be recorded until it is."
                ),
                false
            );
    }

    /// <summary>
    /// RA-884 Q15/Q19: an item in the 'updated' waypoint (the operator has
    /// answered the query) may be determined when Continue review would carry
    /// it into assessment or 'awaiting-decision'; it takes that hop first.
    /// Null (refused) otherwise, including for a query raised before duly
    /// making, which still needs duly making.
    /// </summary>
    private static EntryCheck? CheckUpdated(WorkItem workItem, IWorkItemTemplate? template)
    {
        var continueActionId = StandardUpdatedOrigin.ResolveContinueActionId(workItem);
        var continueTo = template is null || continueActionId is null
            ? null
            : StandardUpdatedOrigin.ResolveOriginatingStateId(workItem, template);

        if (Is(continueTo, AssessmentStateId) || Is(continueTo, AwaitingDecisionStateId))
        {
            return new EntryCheck(
                null,
                Is(continueTo, AssessmentStateId),
                new FirstHop(continueActionId!, ClosesQuery: false)
            );
        }

        return null;
    }

    /// <summary>
    /// RA-495 AC6: the effective date to record. Only a type that takes one
    /// records a date: an approval's is the one entered (checked here); a
    /// refusal's is the submission date. Returns a failure to hand back, or
    /// the date (null for a type that takes none).
    /// </summary>
    private static (WorkItemActionResult? Failure, DateOnly? EffectiveDate) ResolveEffectiveDate(
        IStandardLifecycleStrategy strategy,
        WorkItem workItem,
        bool isApproval,
        DateOnly? enteredDate
    )
    {
        if (!strategy.TakesEffectiveDate(workItem))
        {
            return (null, null);
        }

        if (!isApproval)
        {
            return (null, StandardEffectiveDate.ForRefusal(workItem));
        }

        return StandardEffectiveDate.Check(workItem, enteredDate, strategy.FallbackAccreditationYear) is { } dateFailure
            ? (dateFailure, null)
            : (null, enteredDate);
    }

    /// <summary>
    /// Step 1 of an approval. The type prepares first (re-accreditation
    /// refuses an item that already carries a number, then mints one), so a
    /// failure there leaves the item untouched; then the hops (RA-884's first
    /// hop, then <c>submit-for-decision</c>) if needed; then the type's write.
    /// </summary>
    private async Task<Pass> RecordApprovalAsync(
        Hops hops,
        DateOnly? effectiveDate,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var workItemId = hops.WorkItem.Id;
        var preparation = await hops.Strategy.Determinations.PrepareApprovalAsync(hops.WorkItem, cancellationToken);
        if (preparation.Refusal is { } refused)
        {
            return new Pass(refused);
        }

        if (await ApplyHopsAsync(hops, user, cancellationToken) is { } failed)
        {
            return failed;
        }

        var result = await preparation.RecordApprovedDeterminationAsync(
            workItemId,
            effectiveDate,
            user,
            cancellationToken
        );

        LogStepOne(result, workItemId, "approved", user);
        return new Pass(result);
    }

    /// <summary>
    /// Step 1 of a refusal: the hops if needed, then the type's write. Nothing
    /// is minted.
    /// </summary>
    private async Task<Pass> RecordRefusalAsync(
        Hops hops,
        DateOnly? effectiveDate,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var workItemId = hops.WorkItem.Id;
        if (await ApplyHopsAsync(hops, user, cancellationToken) is { } failed)
        {
            return failed;
        }

        var result = await hops.Strategy.Determinations.RecordRefusedDeterminationAsync(
            workItemId,
            effectiveDate,
            user,
            cancellationToken
        );

        LogStepOne(result, workItemId, "refused", user);
        return new Pass(result);
    }

    /// <summary>
    /// The hops before the determination's own write: RA-884's first hop (for
    /// a close, pushed to the operator journey first), then
    /// <c>submit-for-decision</c>. Returns the pass to hand back on failure,
    /// or null once the item is in <c>awaiting-decision</c>.
    /// </summary>
    private async Task<Pass?> ApplyHopsAsync(Hops hops, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var workItemId = hops.WorkItem.Id;
        if (hops.Entry.FirstHop is { } firstHop)
        {
            StandardDecisionPush.Delivery? delivery = null;
            if (firstHop.ClosesQuery)
            {
                delivery = await PushQueryCloseAsync(hops, user, cancellationToken);
                if (delivery.Failed)
                {
                    return new Pass(
                        WorkItemActionResult.Failure(
                            WorkItemActionFailureCode.UpstreamNotificationFailed,
                            "The decision could not be recorded because the operator journey could not be told "
                                + "the query is closed. No change was made; try again shortly."
                        )
                    );
                }
            }

            var applied = await ApplyHopAsync(workItemId, firstHop.ActionId, user, cancellationToken);
            if (applied is not null)
            {
                return new Pass(applied, await LostRaceAsync(hops.WorkItem, cancellationToken));
            }

            if (delivery is not null)
            {
                await decisionPush.RecordDeliveredAsync(delivery, user, cancellationToken);
            }
        }

        if (
            hops.Entry.NeedsSubmitForDecision
            && await ApplyHopAsync(workItemId, SubmitForDecisionActionId, user, cancellationToken) is { } failed
        )
        {
            return new Pass(failed);
        }

        return null;
    }

    /// <summary>
    /// RA-884: tells the operator journey the query is closed
    /// (<c>queried</c> → <c>awaiting-decision</c>) before the close is written,
    /// through the decision push and its retry pipeline. A type with no push
    /// target is not pushed.
    /// </summary>
    private Task<StandardDecisionPush.Delivery> PushQueryCloseAsync(
        Hops hops,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    ) =>
        decisionPush.PushAsync(
            hops.WorkItem,
            hops.Template,
            hops.Strategy.OperatorJourneyPush,
            new StandardDecisionPush.PushedMove(
                StandardQueryActions.QueriedStateId,
                AwaitingDecisionStateId,
                StandardWorkflow.CloseQueryForDeterminationActionId
            ),
            new StandardDecisionPush.PushDetails(
                StandardWorkflow.CloseQueryForDeterminationDisplayName,
                _timeProvider.GetUtcNow().UtcDateTime,
                EffectiveDate: null
            ),
            user,
            cancellationToken
        );

    /// <summary>
    /// Whether the item has left the state this pass started from, so a
    /// failed first hop lost a race (the operator answered the query, say)
    /// and the call is worth re-evaluating from where the item now is.
    /// </summary>
    private async Task<bool> LostRaceAsync(WorkItem started, CancellationToken cancellationToken)
    {
        var current = await persistence.GetByIdAsync(started.Id, cancellationToken);
        return current is not null && !Is(current.StateId, started.StateId);
    }

    private void LogStepOne(WorkItemActionResult result, Guid workItemId, string outcome, ClaimsPrincipal user)
    {
        if (result.IsSuccess)
        {
            logger.LogInformation(
                "Work item {WorkItemId} determined as {Outcome} by {UserId}; pending applicant contact.",
                workItemId,
                outcome,
                user.FindFirstValue("user:id")
            );
            return;
        }

        // If the hop ran, the item sits in 'awaiting-decision', which this
        // service accepts as an entry state, so the identical call can simply
        // be retried.
        logger.LogWarning(
            "Log-decision for work item {WorkItemId} failed at the step 1 {Outcome} ({FailureCode}); "
                + "the call may be safely retried.",
            workItemId,
            outcome,
            result.FailureCode
        );
    }

    /// <summary>
    /// Applies one internal hop through the engine (<c>submit-for-decision</c>
    /// or RA-884's first hop). Returns the failure to hand back, or null when
    /// it landed. A version conflict is retried up to <see cref="MaxHopAttempts"/>
    /// times: the engine re-reads the item on each apply, and an out-of-band
    /// audit append (the post-commit status push of a Continue review hop
    /// recording its outcome) can bump the version between two hops.
    /// </summary>
    private async Task<WorkItemActionResult?> ApplyHopAsync(
        Guid workItemId,
        string actionId,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var applied = await engine.ApplyActionAsync(workItemId, actionId, user, cancellationToken);
        for (
            var attempt = 2;
            applied.FailureCode == WorkItemActionFailureCode.ConcurrencyConflict && attempt <= MaxHopAttempts;
            attempt++
        )
        {
            applied = await engine.ApplyActionAsync(workItemId, actionId, user, cancellationToken);
        }

        if (applied.IsSuccess)
        {
            return null;
        }

        logger.LogWarning(
            "Log-decision for work item {WorkItemId} abandoned: could not apply "
                + "'{ActionId}' ({FailureCode}).",
            workItemId,
            actionId,
            applied.FailureCode
        );
        return applied;
    }

    private static bool Is(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
