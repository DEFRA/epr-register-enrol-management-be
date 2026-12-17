using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// RA-527 default <see cref="IReAccreditationRefusalService"/>: a refusal is
/// two steps, each one write.
///
/// <see cref="RecordRefusedDeterminationAsync"/> (step 1, the determination)
/// moves the item from <c>awaiting-decision</c> to the non-terminal
/// <c>rejected-pending-contact</c> and records the determination. Nothing is
/// applied. RA-884: from <c>queried</c>, the same write first closes the open
/// query (<see cref="StandardQueriedOrigin.CloseForDetermination"/>).
///
/// <see cref="RefuseAsync"/> (step 2, "confirm applicant contact") applies
/// the outcome: it checks the item against
/// <see cref="ReAccreditationConfirmContactGuard"/>, moves the item to
/// <c>rejected</c> and appends the action-applied and
/// <c>applicant-contacted</c> audit entries. Unlike an approval there is no
/// accreditation number, no publishing job and no email (RA-211: regulators
/// send refusal notices themselves). RA-527 task 007: nor is the SLA clock
/// stopped — the old single-step refuse (the generic engine <c>reject</c>)
/// never stopped it, and step 2 does what that single step did.
///
/// After each write the registered <see cref="IWorkItemPostActionHook"/>s run
/// with the step's action id. On a <see cref="WorkItemConcurrencyException"/>
/// either write is retried by reloading the latest document and re-running
/// its guard, up to <see cref="MaxAttempts"/> times, as the approval service
/// does.
/// </summary>
internal sealed class ReAccreditationRefusalService(
    IWorkItemPersistence persistence,
    IWorkItemRegistry registry,
    IEnumerable<IWorkItemPostActionHook> postActionHooks,
    ILogger<ReAccreditationRefusalService> logger,
    TimeProvider? timeProvider = null
) : IReAccreditationRefusalService
{
    private const int MaxAttempts = 3;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IWorkItemPostActionHook[] _postActionHooks = postActionHooks.ToArray();

    public Task<WorkItemActionResult> RecordRefusedDeterminationAsync(
        Guid workItemId,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        return WriteAsync(
            workItemId,
            user,
            new WriteStep(
                ReAccreditationType.MakeDeterminationRejectedActionId,
                ReAccreditationType.MakeDeterminationRejectedDisplayName,
                ReAccreditationType.RejectedPendingContactStateId
            ),
            // RA-884 D1: a queried item's open query is closed in this same write.
            workItem =>
                StandardQueriedOrigin.CloseForDetermination(workItem, registry, user, now.UtcDateTime)
                ?? ValidateStepOneTarget(workItemId, workItem),
            (workItem, now) =>
            {
                var details = new Dictionary<string, string?> { ["outcome"] = ReAccreditationType.RejectedStateId };
                StandardQueriedOrigin.FlagQueryOpen(workItem, details);
                StandardLifecycleAudit.Append(
                    workItem,
                    "determination-made",
                    "Determination made: Refused",
                    user,
                    now.UtcDateTime,
                    details
                );
            },
            now,
            cancellationToken
        );
    }

    public Task<WorkItemActionResult> RefuseAsync(
        Guid workItemId,
        ClaimsPrincipal user,
        DateTimeOffset appliedAt,
        CancellationToken cancellationToken = default
    ) =>
        WriteAsync(
            workItemId,
            user,
            new WriteStep(
                ReAccreditationType.ConfirmContactRejectedActionId,
                ReAccreditationType.ConfirmContactDisplayName,
                ReAccreditationType.RejectedStateId
            ),
            workItem =>
                ReAccreditationConfirmContactGuard.Check(
                    workItemId,
                    workItem,
                    registry,
                    StandardConfirmContactGuard.Refusal,
                    logger
                ),
            (workItem, now) =>
                StandardLifecycleAudit.Append(
                    workItem,
                    "applicant-contacted",
                    "Applicant contacted",
                    user,
                    now.UtcDateTime,
                    new() { ["outcome"] = ReAccreditationType.RejectedStateId }
                ),
            appliedAt,
            cancellationToken
        );

    /// <summary>
    /// One step's write: the transition it applies and its target state.
    /// </summary>
    private sealed record WriteStep(string ActionId, string ActionDisplayName, string ToStateId);

    /// <summary>
    /// One step's write: load, guard, move to
    /// <see cref="WriteStep.ToStateId"/>, append the action-applied entry and
    /// then the step's own entries (<paramref name="appendStepAudit"/>),
    /// replace, and run the hooks — retried on a concurrency conflict. Neither
    /// step touches the payload.
    /// </summary>
    private async Task<WorkItemActionResult> WriteAsync(
        Guid workItemId,
        ClaimsPrincipal user,
        WriteStep step,
        Func<WorkItem?, WorkItemActionResult?> guard,
        Action<WorkItem, DateTimeOffset> appendStepAudit,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(user);

        if (StandardLifecycleAudit.RequireActorIdentity(user) is { } identityFailure)
        {
            return identityFailure;
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var workItem = await persistence.GetByIdAsync(workItemId, cancellationToken);

            // Re-checked on every attempt, against the item as it is now: a
            // concurrent write of the same step that landed first turns this
            // into a replay, and anything else that moved the item refuses it.
            if (guard(workItem) is { } stop)
            {
                return stop;
            }

            var previousState = workItem!.StateId;
            workItem.StateId = step.ToStateId;
            workItem.LastModifiedAt = now.UtcDateTime;

            StandardLifecycleAudit.Append(
                workItem,
                "action-applied",
                "Action applied",
                user,
                now.UtcDateTime,
                new()
                {
                    ["actionId"] = step.ActionId,
                    ["actionDisplayName"] = step.ActionDisplayName,
                    ["fromStateId"] = previousState,
                    ["toStateId"] = workItem.StateId,
                }
            );
            appendStepAudit(workItem, now);

            try
            {
                await persistence.ReplaceAsync(workItem, cancellationToken);
            }
            catch (WorkItemConcurrencyException) when (attempt < MaxAttempts)
            {
                continue;
            }
            catch (WorkItemConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Refusal ({ActionId}) for work item {WorkItemId} abandoned after {Attempts} attempts "
                        + "due to repeated concurrency conflicts.",
                    step.ActionId,
                    workItemId,
                    MaxAttempts
                );
                return WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.ConcurrencyConflict,
                    $"Work item '{workItemId}' was modified concurrently. Reload the work item and retry."
                );
            }

            logger.LogInformation(
                "Re-accreditation work item {WorkItemId} moved to '{StateId}' ({ActionId}) by {UserId}",
                workItem.Id,
                workItem.StateId,
                step.ActionId,
                user.FindFirstValue("user:id")
            );

            await StandardLifecycleAudit.InvokeActionAppliedHooksAsync(
                _postActionHooks,
                workItem,
                step.ActionId,
                previousState,
                user,
                logger
            );
            return WorkItemActionResult.Success(workItem);
        }

        // Unreachable: the final attempt either returns success or the
        // ConcurrencyConflict failure above.
        throw new InvalidOperationException("Refusal retry loop exited unexpectedly.");
    }

    /// <summary>
    /// The guards for <see cref="RecordRefusedDeterminationAsync"/>. Returns a
    /// result to hand straight back (failure, or an idempotent replay for an
    /// item already refused, pending contact or Refused) or null when the item
    /// may move. The step 1 transition is checked against the item's own
    /// frozen snapshot, so a case still on pre-v17 rules is refused until
    /// migrated.
    /// </summary>
    private WorkItemActionResult? ValidateStepOneTarget(Guid workItemId, WorkItem? workItem)
    {
        if (workItem is null)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.WorkItemNotFound,
                $"No work item exists with id '{workItemId}'."
            );
        }

        if (!Is(workItem.TypeId, ReAccreditationType.Id))
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.UnknownAction,
                $"Work item {workItemId} is of type '{workItem.TypeId}', not '{ReAccreditationType.Id}'."
            );
        }

        // RA-527 task 007 (as on main): Refused replays on Refused too, which
        // stays Refused.
        if (
            Is(workItem.StateId, ReAccreditationType.RejectedPendingContactStateId)
            || Is(workItem.StateId, ReAccreditationType.RejectedStateId)
        )
        {
            return WorkItemActionResult.IdempotentReplay(workItem);
        }

        if (
            Is(workItem.StateId, ReAccreditationType.ApprovedStateId)
            || Is(workItem.StateId, ReAccreditationType.WithdrawnStateId)
        )
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.TerminalState,
                $"Work item {workItemId} is in terminal state '{workItem.StateId}'; no actions are allowed."
            );
        }

        var template = WorkItemEngineRules.ResolveTemplate(workItem, registry);
        var declared = template?.Transitions.Any(t =>
            Is(t.ActionId, ReAccreditationType.MakeDeterminationRejectedActionId)
            && Is(t.FromStateId, workItem.StateId)
        );
        if (declared != true)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Action '{ReAccreditationType.MakeDeterminationRejectedActionId}' is not available for "
                    + $"work item {workItemId} in state '{workItem.StateId}' "
                    + $"(template '{workItem.TemplateVersion}')."
            );
        }

        return null;
    }

    private static bool Is(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
