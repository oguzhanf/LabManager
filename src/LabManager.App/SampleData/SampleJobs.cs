using System.Text.Json;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.App.Services;

/// <summary>Job logs of a sample-data build, in the format real jobs write.</summary>
internal static class SampleJobs
{
    private static string _folder = "";

    public static void Write(string folder)
    {
        _folder = Directory.CreateDirectory(folder).FullName;

        var now = DateTimeOffset.UtcNow;

        // The running job names this process, so it counts as alive for as long as the app is open.
        RunningVpnPlan(now.AddMinutes(-14));

        Job("StartLab", now.AddHours(-3), new { labName = "lab1" },
            Progress(1, 2, "Starting lab1-DC1", 5), Progress(2, 2, "Starting the other machines", 60),
            Log("Info", "All 4 machines answer.", 170), Result(175));

        Job("InstallLab", now.AddHours(-26), new { labName = "lab2" },
            Progress(1, 8, "Creating network switches", 2), Progress(3, 8, "Creating virtual machines", 240),
            Log("Warning", "lab2-CL1 needs a base image that is not on this host.", 610),
            Error("The ISO for 'Windows 11 Enterprise' was not found, so lab2-CL1 was not created.", 611));

        Job("DeployLab", now.AddDays(-2), new { labName = "lab1" },
            Progress(1, 8, "Creating network switches", 2), Progress(2, 8, "Preparing base images", 20),
            Progress(3, 8, "Creating virtual machines", 900), Progress(5, 8, "Installing the root domain", 1500),
            Progress(8, 8, "Installing the web server", 4200), Result(4620));

        Job("ExportLab", now.AddDays(-5), new { labName = "lab1", destinationPath = @"D:\Exports" },
            Progress(1, 1, "Exporting lab1-SQL1", 3), Cancelled(95));
    }

    private static void RunningVpnPlan(DateTimeOffset started)
    {
        ChangeStep Step(string id, string kind, string name, string title, int minutes, params PropertyChange[] changes) => new()
        {
            Id = id,
            Action = ChangeAction.Create,
            Resource = new PlanResource(kind, name, Location: "rg-lab1, West Europe"),
            Title = title,
            Changes = changes,
            IsDestructive = false,
            IsReversible = true,
            ExpectedDuration = TimeSpan.FromMinutes(minutes),
        };

        var plan = new ChangePlan
        {
            Id = new Guid("5a3c1f5e-0b1d-4f8e-9a53-5f0a3f7b6c11"),
            Kind = "sample",
            Areas = [CapabilityArea.Hybrid, CapabilityArea.Azure, CapabilityArea.Network],
            Scope = "hybrid:lab1",
            Title = "Connect lab1 to Azure",
            Summary = "Creates a site-to-site VPN between the lab1 network and the virtual network vnet-lab1.",
            CreatedAt = started,
            Cost = new CostEstimate
            {
                Currency = "USD",
                Basis = "Sample prices",
                Lines = [new CostLine("VPN gateway (VpnGw1AZ)", 138.70m), new CostLine("Public IP address", 3.65m)],
                NotIncluded = ["Data transfer out of Azure"],
            },
            Steps =
            [
                Step("subnet:gateway", "Subnet", "GatewaySubnet", "Create the gateway subnet", 1, new PropertyChange("Address range", null, "10.20.255.0/27")),
                Step("ip:gateway", "Public IP address", "pip-vpngw-lab1", "Create the public IP address", 1),
                Step("gateway", "VPN gateway", "vpngw-lab1", "Create the VPN gateway", 35, new PropertyChange("SKU", null, "VpnGw1AZ")),
                Step("local", "Local network gateway", "lgw-lab1", "Describe the lab1 network to Azure", 1, new PropertyChange("Address space", null, "192.168.100.0/24")),
                Step("connection", "Connection", "cn-lab1", "Connect the two sides", 2, PropertyChange.Secret("Shared key", existsNow: false)),
            ],
        };

        object Step2(string id, string message, int number, double at, StepStatus status, double? fraction = null) => new
        {
            type = "progress", stage = id, message, stageIndex = number, stageCount = plan.Steps.Count, at,
            data = new { stepId = id, status = status.ToString(), message, fraction },
        };

        WriteLog(new Guid("8f0a7c52-6d57-4c39-b7a2-0d6f2f1f5a01"), started, PlanJobRunner.CommandName, plan.Title,
            Environment.ProcessId, ProcessIdentity.CurrentStart(),
            new { scope = plan.Scope, plan = PlanJson.ToElement(plan) },
        [
            Step2("subnet:gateway", "Create the gateway subnet: done.", 1, 9, StepStatus.Applied),
            Step2("ip:gateway", "Create the public IP address: done.", 2, 21, StepStatus.Applied),
            Log("Info", "Azure accepted the gateway request.", 25),
            Step2("gateway", "Azure is creating the gateway. This usually takes 30 to 45 minutes.", 3, 26, StepStatus.Running, 0.38),
        ]);
    }

    private static object Progress(int number, int count, string message, double at) =>
        new { type = "progress", stage = message, message, stageIndex = number, stageCount = count, at };

    private static object Log(string level, string message, double at) => new { type = "log", level, message, at };

    private static object Result(double at) => new { type = "result", data = (object?)null, at };

    private static object Error(string message, double at) => new { type = "error", message, details = "", at };

    private static object Cancelled(double at) => new { type = "cancelled", message = "Cancelled by the user.", at };

    private static void Job(string command, DateTimeOffset started, object parameters, params object[] records) =>
        WriteLog(Guid.Parse(SampleWorld.GuidFor(command)), started, command, null, 4, started, parameters, records);

    /// <summary>Each record's "at" is seconds after the start.</summary>
    private static void WriteLog(
        Guid id, DateTimeOffset started, string command, string? title, int pid, DateTimeOffset processStart,
        object parameters, IReadOnlyList<object> records)
    {
        var path = Path.Combine(_folder, $"{id:D}.ndjson");
        var last = started;

        using (var writer = new StreamWriter(path))
        {
            writer.WriteLine(JsonSerializer.Serialize(new
            {
                type = "jobStarted", jobId = id, command, title, pid, processStart = processStart.ToString("o"), parameters,
                timestamp = started.ToString("o"),
            }));

            foreach (var record in records)
            {
                var json = JsonSerializer.SerializeToNode(record)!.AsObject();
                last = started.AddSeconds(json["at"]!.GetValue<double>());
                json.Remove("at");
                json["jobId"] = id.ToString("D");
                json["timestamp"] = last.ToString("o");
                writer.WriteLine(json.ToJsonString());
            }
        }

        // The Jobs page sorts by the time of the last write.
        File.SetLastWriteTimeUtc(path, last.UtcDateTime);
    }
}
