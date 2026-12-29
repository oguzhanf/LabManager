using System.Reflection;
using LabManager.Core.Capabilities;
using LabManager.HyperV.Guest;

namespace LabManager.HyperV.Tests;

/// <summary>The same level for every area, except for the ones named.</summary>
internal sealed class FixedAccess(AccessLevel level, params (CapabilityArea Area, AccessLevel Level)[] except) : IAccessPolicy
{
    public AccessLevel GetLevel(CapabilityArea area) =>
        except.Where(e => e.Area == area).Select(e => (AccessLevel?)e.Level).FirstOrDefault() ?? level;

    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
}

/// <summary>
/// The access levels as the services enforce them, whatever page or tool calls. A refused operation must not
/// start anything.
/// </summary>
public class AccessEnforcementTests
{
    private const string SomeId = "02308452-92FB-432B-A339-39845DE5123C";

    private sealed class RecordingRunner : IHyperVProcessRunner
    {
        public List<string> Started { get; } = [];

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            Started.Add(invocation.Operation);
            return Task.FromResult(new HyperVProcessOutput(0, "@@LM@@{\"ok\":true,\"data\":null}", "", false));
        }
    }

    /// <summary>Calls every operation the class has, so one that is added later is covered as well.</summary>
    private static async Task<(List<string> Started, List<HyperVOperationResult> Refused)> CallAllAsync(IAccessPolicy access)
    {
        var runner = new RecordingRunner();
        var operations = new HyperVOperations(access, runner);
        var refused = new List<HyperVOperationResult>();

        foreach (var method in typeof(HyperVOperations).GetMethods().Where(m => m.ReturnType == typeof(Task<HyperVOperationResult>)))
        {
            var result = await (Task<HyperVOperationResult>)method.Invoke(operations, method.GetParameters().Select(Argument).ToArray())!;
            if (!result.Success) refused.Add(result);
        }

        return (runner.Started.Distinct().Order().ToList(), refused);
    }

    private static object? Argument(ParameterInfo parameter) => parameter.Name switch
    {
        "vmId" or "switchId" or "checkpointId" => SomeId,
        "path" => @"D:\disk.vhdx",
        "switchType" => "Internal",
        "controllerType" => "SCSI",
        "startAction" => "Nothing",
        "stopAction" => "Save",
        "allowedVlanIds" => "10-20",
        "macAddress" => "00155D0A0B01",
        "keys" => new[] { "CD" },
        "startupBytes" or "minimumBytes" or "maximumBytes" or "sizeBytes" => 1L << 30,
        _ when parameter.HasDefaultValue => parameter.DefaultValue,
        _ when parameter.ParameterType == typeof(string) => "name",
        _ when parameter.ParameterType == typeof(bool) => true,
        _ => 1,
    };

    private static readonly string[] ReadOnlyOperations =
        ["GetRemovalPlan", "GetVmDetails", "InspectVhd", "ListCheckpoints", "ListHostAdapters", "ListIntegrationServices", "ListVhds"];

    [Fact]
    public async Task AtView_OnlyTheReadingOperationsStartAnything()
    {
        var (started, refused) = await CallAllAsync(new FixedAccess(AccessLevel.View));

        Assert.Equal(ReadOnlyOperations, started);
        Assert.NotEmpty(refused);
        Assert.All(refused, r => Assert.Contains("Capabilities page", r.Error));
    }

    [Fact]
    public async Task AtOff_NothingStarts_AndAtManageEverythingDoes()
    {
        Assert.Empty((await CallAllAsync(new FixedAccess(AccessLevel.Off))).Started);
        Assert.Empty((await CallAllAsync(new FixedAccess(AccessLevel.Manage))).Refused);
    }

    [Fact]
    public async Task Switches_FollowTheNetworkLevel_NotTheOneOfMachines()
    {
        var (started, _) = await CallAllAsync(new FixedAccess(AccessLevel.Off, (CapabilityArea.Network, AccessLevel.Manage)));

        Assert.Equal(["CreateSwitch", "ListHostAdapters", "ModifySwitch", "RemoveSwitch"], started);
    }

    [Fact]
    public async Task AtView_NothingEntersAGuest()
    {
        var store = Path.Combine(Path.GetTempPath(), $"labman-credentials-{Guid.NewGuid():N}");
        var guests = new GuestAccessService(
            new GuestCredentialStore(store), _ => throw new InvalidOperationException("asked"), new FixedAccess(AccessLevel.View));

        var refusals = new[]
        {
            (await guests.RunAsync("vm1", "whoami")).Error!.Message,
            (await guests.PushFileAsync("vm1", @"C:\a", @"C:\b")).Error!.Message,
            (await guests.EnableSshAsync(["vm1"])).Single().Error!.Message,
            (await guests.OpenSshTerminalAsync("vm1"))!,
            await guests.ForgetPinAsync("vm1"),
        };

        Assert.All(refusals, r => Assert.Contains("needs Manage access to Guest access", r));
        await Assert.ThrowsAsync<AccessDeniedException>(async () =>
            await new GuestAccessService(new GuestCredentialStore(store), _ => null, new FixedAccess(AccessLevel.Off)).CheckAsync("vm1"));
    }
}
