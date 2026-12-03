using System.Diagnostics;

namespace LabManager.Automation.Tests;

public class SecureLogFileTests : IDisposable
{
    private readonly string _base =
        Path.Combine(Path.GetTempPath(), "labman-log-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.Exists(_base) ? Directory.GetDirectories(_base) : [])
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(dir);
            Directory.Delete(_base, recursive: true);
        }
        catch (Exception) { }
    }

    [ElevatedFact]
    public void WriteNew_CreatesAUniquelyNamedFileEachTime_AndNeverAppends()
    {
        var dir = Path.Combine(_base, "Cleanup");
        var now = new DateTime(2026, 12, 2, 10, 30, 0);

        var a = SecureLogFile.WriteNew(dir, "first", now);
        var b = SecureLogFile.WriteNew(dir, "second", now);

        Assert.NotEqual(a, b);
        Assert.Matches(@"20261202-103000-[0-9a-f]{32}\.log$", a);
        Assert.Equal("first", File.ReadAllText(a));
        Assert.Equal("second", File.ReadAllText(b));
        Assert.Equal(SecureStateRoot.AdministratorsSid, SecureStateRoot.OwnerSid(new FileInfo(a)));
    }

    [Fact]
    public void WriteNew_RefusesAFolderThatIsALink_AndWritesNothingThroughIt()
    {
        var target = Directory.CreateDirectory(Path.Combine(_base, "elsewhere")).FullName;
        var link = Path.Combine(_base, "Cleanup");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
               { CreateNoWindow = true, UseShellExecute = false })!)
            p.WaitForExit();

        Assert.Throws<InvalidOperationException>(() => SecureLogFile.WriteNew(link, "x", DateTime.Now));
        Assert.Empty(Directory.GetFiles(target));
    }
}
