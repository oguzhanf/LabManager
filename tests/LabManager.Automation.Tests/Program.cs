using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;
using LabManager.Core.Security;

namespace LabManager.Automation.Tests;

/// <summary>
/// The job process of the plan job tests. The test runner loads this assembly as a library and never calls
/// this; <see cref="PlanJobTests"/> starts it as a program, the way the app starts its own executable.
/// </summary>
public static class Program
{
    /// <summary>Uses the real Administrators-only files instead of ordinary ones. Needs elevation.</summary>
    public const string SecureSwitch = "--secure";

    /// <summary>Cleans its environment like the app does at its start. Prints the variables that are left, then the current folder.</summary>
    public const string EnvironmentSwitch = "--environment";

    public static Task<int> Main(string[] args)
    {
        if (args is [EnvironmentSwitch])
        {
            ProcessEnvironment.Clean();
            Console.WriteLine(JsonSerializer.Serialize(Environment.GetEnvironmentVariables()));
            Console.WriteLine(Environment.CurrentDirectory);
            return Task.FromResult(0);
        }

        var secure = args is [SecureSwitch, ..];
        var rest = secure ? args[1..] : args;
        if (!PlanJobArguments.TryParse(rest, rest.LastOrDefault() ?? "", out var job)) return Task.FromResult(0);

        var executors = new PlanExecutorRegistry([new(FolderExecutor.Kind, () => new FolderExecutor())]);
        if (secure) return PlanJobRunner.RunAsync(job, executors);

        var files = new PlainStateFiles();
        return PlanJobRunner.RunAsync(
            job, executors, new AccessPolicy(new SecureAccessLevelStore(job.StateDirectory, files)), files);
    }
}

/// <summary>State files without the Administrators-only access list, so job tests run without elevation.</summary>
internal sealed class PlainStateFiles : IStateFiles
{
    public void RequireVetted(string root) { }

    public void AssertTrusted(string path)
    {
        if (!Path.Exists(path)) throw new InvalidOperationException($"'{path}' does not exist.");
    }

    public void PrepareDirectory(string root, string path) => Directory.CreateDirectory(path);

    public FileStream CreateNewFile(string path, FileShare share) =>
        new(path, FileMode.CreateNew, FileAccess.Write, share);
}

/// <summary>What <see cref="FolderExecutor"/> should do, carried in the plan's payload.</summary>
internal sealed record FolderPlan
{
    /// <summary>The "live state": one file per resource that exists.</summary>
    public required string Folder { get; init; }

    /// <summary>The step that waits, honouring cancellation, for as long as the "hang" file exists.</summary>
    public string? HangAt { get; init; }

    /// <summary>The step that never returns and ignores cancellation.</summary>
    public string? IgnoreCancelAt { get; init; }

    public string? FailAt { get; init; }

    public bool LogSecret { get; init; }
}

/// <summary>Creates files. Each creation adds a line, so a file with two lines was created twice.</summary>
internal sealed class FolderExecutor : IPlanExecutor
{
    public const string Kind = "test.folder";
    public const string HangFile = "hang";

    public static string PathOf(FolderPlan plan, string resource) => Path.Combine(plan.Folder, resource + ".txt");

    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken)
    {
        var path = PathOf(context.GetPayload<FolderPlan>(), step.Resource.Name);
        return Task.FromResult(File.Exists(path) ? StepCheck.Applied(resourceId: path) : StepCheck.NotApplied());
    }

    public async Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
    {
        var plan = context.GetPayload<FolderPlan>();

        if (plan.LogSecret) context.Log($"The shared key is {context.GetSecret("key")}, as typed.");
        if (step.Id == plan.FailAt) throw new InvalidOperationException("The quota is used up.");

        if (step.Id == plan.IgnoreCancelAt)
        {
            context.ReportProgress("Stuck");
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        }

        if (step.Id == plan.HangAt)
        {
            context.ReportProgress("Waiting for the resource", 0.5);
            while (File.Exists(Path.Combine(plan.Folder, HangFile))) await Task.Delay(50, cancellationToken);
        }

        await File.AppendAllTextAsync(PathOf(plan, step.Resource.Name), "created\n", cancellationToken);
    }
}
