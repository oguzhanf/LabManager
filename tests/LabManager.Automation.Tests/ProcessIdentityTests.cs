using System.Diagnostics;

namespace LabManager.Automation.Tests;

public class ProcessIdentityTests
{
    [Fact]
    public void TheCurrentProcess_IsRecognisedByPidAndStartTime()
    {
        using var self = Process.GetCurrentProcess();

        Assert.True(ProcessIdentity.IsSame(self.Id, ProcessIdentity.CurrentStart()));
    }

    [Fact]
    public void ThePidAlone_IsNotEnough_WhenTheStartTimeDiffers()
    {
        using var self = Process.GetCurrentProcess();

        Assert.False(ProcessIdentity.IsSame(self.Id, ProcessIdentity.CurrentStart().AddHours(-3)));
    }

    [Fact]
    public void TheProcessName_MustMatchWhenGiven()
    {
        using var self = Process.GetCurrentProcess();
        var start = ProcessIdentity.CurrentStart();

        Assert.True(ProcessIdentity.IsSame(self.Id, start, self.ProcessName));
        Assert.False(ProcessIdentity.IsSame(self.Id, start, "powershell-not-this-one"));
    }

    [Fact]
    public void ANonexistentPid_IsNotSame() =>
        Assert.False(ProcessIdentity.IsSame(int.MaxValue - 7, DateTimeOffset.UtcNow));

    [Fact]
    public void ANoRecordedStart_IsNeverTrusted()
    {
        using var self = Process.GetCurrentProcess();

        Assert.False(ProcessIdentity.IsSame(self.Id, null));
    }

    [Fact]
    public void StartTimes_MatchWithinToleranceOnly()
    {
        var t = DateTimeOffset.UtcNow;

        Assert.True(ProcessIdentity.StartMatches(t, t.AddSeconds(1.5)));
        Assert.False(ProcessIdentity.StartMatches(t, t.AddSeconds(5)));
    }

    [Fact]
    public void AStaleLockWithAReusedPid_IsNotAliveWorker()
    {
        // Our own pid is alive, but this process is not powershell and did not
        // start when the "worker" claims: exactly what a reused pid looks like.
        using var self = Process.GetCurrentProcess();
        var host = new WorkerHost(Path.Combine(Path.GetTempPath(), "labman-lock-" + Guid.NewGuid().ToString("N")));

        var stale = new WorkerLock
        {
            Pid = self.Id, PipeName = "x", StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            ProcessStart = DateTimeOffset.UtcNow.AddDays(-1),
        };
        var legacy = new WorkerLock { Pid = self.Id, PipeName = "x", StartedAt = DateTimeOffset.UtcNow.AddDays(-1) };

        Assert.False(host.IsWorkerAlive(stale));
        Assert.False(host.IsWorkerAlive(legacy));
    }

    [Fact]
    public async Task AWorkerOfAnotherVersion_IsStopped_AndOneOfThisVersionIsUsed()
    {
        var state = Directory.CreateTempSubdirectory("labman-lock-").FullName;
        using var process = Process.Start(new ProcessStartInfo(WorkerHost.WindowsPowerShellPath)
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120" }, UseShellExecute = false, CreateNoWindow = true,
        })!;
        try
        {
            var host = new WorkerHost(state);
            void Lock(string pipeName) => File.WriteAllText(host.LockFilePath,
                $$"""{"pid":{{process.Id}},"pipeName":"{{pipeName}}","processStart":"{{process.StartTime.ToUniversalTime():o}}"}""");

            Lock(WorkerHost.PipePrefix + "1");
            Assert.Equal(process.Id, host.EnsureWorker().Pid);

            Lock("LabManager.Worker.1");
            Assert.ThrowsAny<Exception>(host.EnsureWorker); // it then starts one, and refuses to use this folder
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            Directory.Delete(state, recursive: true);
        }
    }
}
