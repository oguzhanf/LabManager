namespace LabManager.Automation.Tests;

public sealed class SecureStateFileTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "labman-statefile-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SecureStateFile File(IStateFiles? files = null) => new("thing.dat", _root, files ?? new PlainStateFiles());

    [Fact]
    public void Content_IsReplacedAsAWhole_AndLeavesNothingElseBehind()
    {
        var file = File();
        Assert.Null(file.Read());

        file.Write([1, 2, 3]);
        file.Write([4]);

        Assert.Equal([4], File().Read());
        Assert.Equal(["thing.dat"], Directory.GetFiles(_root).Select(Path.GetFileName));

        file.Delete();
        Assert.Null(file.Read());
    }

    [Fact]
    public void AFileThatCannotBeTrusted_IsNotRead()
    {
        File().Write([1]);

        Assert.Throws<InvalidOperationException>(() => File(new Distrusting("thing.dat")).Read());
        Assert.Throws<InvalidOperationException>(() => File(new Distrusting(Path.GetFileName(_root))).Read());
    }

    [Fact]
    public async Task TheLock_ExcludesOthersUntilItIsReleased()
    {
        var held = await File().LockAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<TimeoutException>(() => File().LockAsync(TimeSpan.FromMilliseconds(200)));

        var waiting = File().LockAsync(TimeSpan.FromSeconds(20));
        held.Dispose();
        (await waiting).Dispose();
        (await File().LockAsync(TimeSpan.Zero)).Dispose();
    }

    private sealed class Distrusting(string name) : IStateFiles
    {
        public void RequireVetted(string root) { }

        public void AssertTrusted(string path)
        {
            if (Path.GetFileName(path) == name) throw new InvalidOperationException("Someone else owns it.");
        }

        public void PrepareDirectory(string root, string path) => throw new NotSupportedException();

        public FileStream CreateNewFile(string path, FileShare share) => throw new NotSupportedException();
    }
}
