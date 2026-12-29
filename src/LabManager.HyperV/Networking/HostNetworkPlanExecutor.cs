using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.HyperV.Networking;

/// <summary>Applies the plans of <see cref="HostNetworkPlan"/>.</summary>
public sealed class HostNetworkPlanExecutor(NetworkStepServices services) : IPlanExecutor
{
    private NetworkStepExecutor? _steps;

    private NetworkStepExecutor Steps => _steps ?? throw new InvalidOperationException("The plan was not prepared.");

    public Task PrepareAsync(PlanContext context, CancellationToken cancellationToken)
    {
        _steps = new NetworkStepExecutor(context.GetPayload<HostNetworkPayload>().Changes, services);
        return _steps.PrepareAsync(cancellationToken);
    }

    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken) =>
        Steps.CheckAsync(step, cancellationToken);

    public Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken) =>
        Steps.ApplyAsync(step, context, cancellationToken);
}
