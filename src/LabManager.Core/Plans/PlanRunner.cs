using System.Diagnostics;
using LabManager.Core.Capabilities;

namespace LabManager.Core.Plans;

/// <summary>
/// Applies a plan step by step and stops at the first failure.
///
/// It keeps no journal. Before a step it asks the executor what the live state is, and skips the step when
/// the change is already there; after a step it asks again, and calls the step applied only when the live
/// state agrees. So running the same plan again after a crash or a cancel does what is missing and no more.
/// </summary>
public sealed class PlanRunner(IAccessPolicy access)
{
    /// <summary>
    /// Runs the plan. Problems before the first step (access, blockers, confirmation, secrets) throw; from then
    /// on the outcome, including failure and cancellation, is in the result.
    /// </summary>
    public async Task<PlanResult> RunAsync(
        ChangePlan plan,
        PlanApproval approval,
        IPlanExecutor executor,
        IReadOnlyDictionary<string, string>? secrets = null,
        Action<PlanEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        PlanGuard.EnsureCanApply(plan, approval, access, secrets);

        var redactor = new SecretRedactor(secrets?.Values);
        var results = new List<StepResult>(plan.Steps.Count);
        var count = plan.Steps.Count;
        var current = 0;

        void Emit(PlanEvent e) => onEvent?.Invoke(e);

        var context = new PlanContext(plan, secrets,
            (message, fraction) =>
            {
                if (current == 0) Emit(new PlanEvent.Log(PlanLogLevel.Info, redactor.Redact(message)));
                else Emit(new PlanEvent.StepProgress(
                    plan.Steps[current - 1], current, count, redactor.Redact(message), fraction));
            },
            (level, message) => Emit(new PlanEvent.Log(level, redactor.Redact(message))));

        var outcome = PlanOutcome.Succeeded;
        string? error = null;
        var needsNewPlan = false;

        void Fail(Exception ex)
        {
            outcome = PlanOutcome.Failed;
            error = redactor.Redact(ex.Message);
            needsNewPlan = ex is PlanOutOfDateException;
        }

        if (plan.HasChanges)
        {
            try
            {
                await executor.PrepareAsync(context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                outcome = PlanOutcome.Cancelled;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        foreach (var step in plan.Steps)
        {
            current++;

            if (outcome == PlanOutcome.Succeeded && cancellationToken.IsCancellationRequested)
                outcome = PlanOutcome.Cancelled;

            if (outcome != PlanOutcome.Succeeded)
            {
                results.Add(new StepResult { StepId = step.Id, Status = StepStatus.NotRun });
                continue;
            }

            StepResult result;

            if (step.Action == ChangeAction.NoChange)
            {
                result = new StepResult { StepId = step.Id, Status = StepStatus.NoChange };
            }
            else
            {
                Emit(new PlanEvent.StepStarted(step, current, count));
                var started = Stopwatch.GetTimestamp();

                try
                {
                    result = await RunStepAsync(step, executor, context, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    outcome = PlanOutcome.Cancelled;
                    result = new StepResult
                    {
                        StepId = step.Id,
                        Status = StepStatus.Cancelled,
                        Message = "Cancelled while this step was running. It may be partly done.",
                    };
                }
                catch (Exception ex)
                {
                    Fail(ex);
                    result = new StepResult { StepId = step.Id, Status = StepStatus.Failed, Message = error! };
                }

                result = result with
                {
                    Message = redactor.Redact(result.Message),
                    Duration = Stopwatch.GetElapsedTime(started),
                };
            }

            results.Add(result);
            Emit(new PlanEvent.StepFinished(step, current, count, result));
        }

        return new PlanResult
        {
            PlanId = plan.Id,
            Outcome = outcome,
            Steps = results,
            Error = error,
            NeedsNewPlan = needsNewPlan,
        };
    }

    private static async Task<StepResult> RunStepAsync(
        ChangeStep step, IPlanExecutor executor, PlanContext context, CancellationToken cancellationToken)
    {
        var before = await executor.CheckAsync(step, context, cancellationToken);

        if (before.State == StepCheckState.Applied)
            return new StepResult
            {
                StepId = step.Id,
                Status = StepStatus.AlreadyApplied,
                Message = before.Detail,
                ResourceId = before.ResourceId,
            };

        await executor.ApplyAsync(step, before, context, cancellationToken);

        var after = await executor.CheckAsync(step, context, cancellationToken);

        if (after.State != StepCheckState.Applied)
            throw new InvalidOperationException(
                "The change was made, but the live state does not show it." +
                (after.Detail.Length > 0 ? $" {after.Detail}" : ""));

        return new StepResult
        {
            StepId = step.Id,
            Status = StepStatus.Applied,
            Message = after.Detail,
            ResourceId = after.ResourceId,
        };
    }
}
