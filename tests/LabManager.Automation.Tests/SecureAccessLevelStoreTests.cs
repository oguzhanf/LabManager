using LabManager.Core.Capabilities;

namespace LabManager.Automation.Tests;

/// <summary>Access levels on disk, on an ordinary folder. The folder checks themselves are SecureStateRoot's.</summary>
public class SecureAccessLevelStoreTests : IDisposable
{
    private readonly string _state =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "labman-access-tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_state, recursive: true); } catch (Exception) { }
    }

    private AccessPolicy NewPolicy() => new(new SecureAccessLevelStore(_state, new PlainStateFiles()));

    [Fact]
    public void AChosenLevel_IsInForceAgainAfterARestart()
    {
        var policy = NewPolicy();
        policy.SetLevel(CapabilityArea.Azure, AccessLevel.Manage);
        policy.SetLevel(CapabilityArea.Labs, AccessLevel.View);

        var restarted = NewPolicy();

        Assert.Equal(AccessLevel.Manage, restarted.GetLevel(CapabilityArea.Azure));
        Assert.Equal(AccessLevel.View, restarted.GetLevel(CapabilityArea.Labs));
        Assert.Equal([SecureAccessLevelStore.FileName], Directory.GetFiles(_state).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"version\":1,\"levels\":{\"Labs\":\"Mana")]
    [InlineData("{\"version\":2,\"levels\":{}}")]
    [InlineData("{\"version\":1,\"levels\":{\"Labs\":\"Everything\"}}")]
    [InlineData("{\"version\":1,\"levels\":{\"Labs\":2}}")]
    public void AFileThatIsNotUnderstood_LimitsEveryAreaToView(string content)
    {
        File.WriteAllText(Path.Combine(_state, SecureAccessLevelStore.FileName), content);

        var policy = NewPolicy();

        Assert.NotNull(policy.Problem);
        Assert.All(AreaCatalog.All, a => Assert.Equal(AccessLevel.View, policy.GetLevel(a.Area)));
    }

    /// <summary>A folder that only administrators may use, read without elevation: the real check must refuse it.</summary>
    [Fact]
    public void AStateFolderThatIsNotTrusted_LimitsEveryAreaToView()
    {
        var policy = new AccessPolicy(new SecureAccessLevelStore(Path.Combine(_state, "missing")));

        Assert.NotNull(policy.Problem);
        Assert.Equal(AccessLevel.View, policy.GetLevel(CapabilityArea.Labs));
    }
}
