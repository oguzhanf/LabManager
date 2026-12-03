namespace LabManager.HyperV.Tests;

/// <summary>The JSON shape the scripts emit must deserialize into the DTOs the UI binds to.</summary>
public class VmDetailsTests
{
    private const string Sample = """
        {"ok":true,"data":{
          "Id":"02308452-92fb-432b-a339-39845de5123c","Name":"DC1","State":"Running","Generation":2,
          "ProcessorCount":4,"DynamicMemory":true,"MemoryStartupBytes":2147483648,
          "MemoryMinimumBytes":1073741824,"MemoryMaximumBytes":4294967296,
          "AutomaticStartAction":"StartIfRunning","AutomaticStartDelaySeconds":30,"AutomaticStopAction":"Save",
          "Firmware":{"Generation":2,"SecureBootEnabled":true,"SecureBootTemplate":"MicrosoftWindows",
            "BootOrder":[{"Key":"Drive|Hard Drive on SCSI controller number 0 at location 0","Description":"Drive: Hard Drive"}]},
          "Checkpoints":[{"Id":"a1","Name":"before patch","Created":"2026-12-01T10:00:00.0000000+01:00","ParentId":null,"Type":"Standard"}],
          "Disks":[{"Path":"D:\\vm\\dc1.vhdx","SizeBytes":136365211648,"FileSizeBytes":9000000000,"VhdType":"Dynamic",
            "VhdFormat":"VHDX","ParentPath":null,"ControllerType":"SCSI","ControllerNumber":0,"ControllerLocation":0}],
          "IntegrationServices":[{"Name":"Heartbeat","Enabled":true,"Status":"OK"}]
        }}
        """;

    [Fact]
    public void ScriptOutput_DeserializesIntoVmDetails()
    {
        var result = HyperVOperationResult.FromOutput("GetVmDetails",
            new HyperVProcessOutput(0, "@@LM@@" + string.Concat(Sample.Split('\n').Select(l => l.Trim())) + "\n", "", false));

        var details = result.GetData<VmDetails>()!;

        Assert.True(result.Success);
        Assert.Equal("DC1", details.Name);
        Assert.Equal(2, details.Generation);
        Assert.True(details.DynamicMemory);
        Assert.Equal("StartIfRunning", details.AutomaticStartAction);
        Assert.Single(details.Firmware.BootOrder);
        Assert.Equal("before patch", details.Checkpoints[0].Name);
        Assert.Null(details.Checkpoints[0].ParentId);
        Assert.Equal(136365211648, details.Disks[0].SizeBytes);
        Assert.Equal("SCSI", details.Disks[0].ControllerType);
        Assert.True(details.IntegrationServices[0].Enabled);
    }

    [Fact]
    public void RemovalPlanAndOutcome_Deserialize()
    {
        var plan = HyperVOperationResult.FromOutput("GetRemovalPlan", new HyperVProcessOutput(0,
            "@@LM@@{\"ok\":true,\"data\":{\"Name\":\"X\",\"State\":\"Off\",\"CheckpointCount\":2,\"Disks\":[{\"Path\":\"a.vhdx\",\"SharedWithOtherVm\":true,\"AttachedDirectly\":false}]}}",
            "", false)).GetData<RemovalPlan>()!;

        Assert.Equal(2, plan.CheckpointCount);
        Assert.True(plan.Disks[0].SharedWithOtherVm);

        var outcome = HyperVOperationResult.FromOutput("RemoveVm", new HyperVProcessOutput(0,
            "@@LM@@{\"ok\":true,\"data\":{\"DeletedVhds\":[\"a.vhdx\"],\"SkippedVhds\":[{\"Path\":\"b.vhdx\",\"Reason\":\"Still used by another VM.\"}]}}",
            "", false)).GetData<RemoveVmOutcome>()!;

        Assert.Equal(["a.vhdx"], outcome.DeletedVhds);
        Assert.Equal("Still used by another VM.", outcome.SkippedVhds[0].Reason);
    }
}
