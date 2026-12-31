using System.Text;

namespace LabManager.Automation.Tests;

public sealed class SecureUserFilesTests : IDisposable
{
    private const string User = "S-1-5-21-1-2-3-1001";

    private readonly string _base = Directory.CreateTempSubdirectory("labman-user-").FullName;
    private readonly string _state;
    private readonly string _profile;

    public SecureUserFilesTests()
    {
        _state = Directory.CreateDirectory(Path.Combine(_base, "state")).FullName;
        _profile = Directory.CreateDirectory(Path.Combine(_base, "profile")).FullName;
        Directory.CreateDirectory(Path.Combine(_profile, "Assistant"));
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private SecureUserFiles Files(string user = User) => new(_state, user, new PlainStateFiles());

    private void WriteInProfile(string name, string content) => File.WriteAllText(Path.Combine(_profile, name), content);

    private static string? TextOf(byte[]? content) => content is null ? null : Encoding.UTF8.GetString(content);

    [Fact]
    public void EachUser_HasFilesOfHisOwn()
    {
        Files().Write(@"Assistant\1.json", "mine"u8.ToArray());

        Assert.Equal("mine", TextOf(Files().Read(@"Assistant\1.json")));
        Assert.Equal(["1.json"], Files().List("Assistant"));
        Assert.Null(Files("S-1-5-21-1-2-3-1002").Read(@"Assistant\1.json"));
        Assert.Empty(Files("S-1-5-21-1-2-3-1002").List("Assistant"));

        Files().Delete(@"Assistant\1.json");
        Files().Delete(@"Assistant\1.json");
        Assert.Null(Files().Read(@"Assistant\1.json"));
    }

    /// <summary>Every program of the user can write the old files at any time.</summary>
    [Fact]
    public void FilesOfAnEarlierVersion_AreTakenOverOnce_AndNeverCountAgain()
    {
        WriteInProfile("settings.json", "of 0.1");
        WriteInProfile(@"Assistant\1.json", "a chat");
        WriteInProfile("server.json", "to ask about");
        WriteInProfile("other.json", "not asked for");

        Assert.Equal(3, Files().TakeOver(_profile, ("settings.json", ""), ("missing.json", ""), (@"Assistant\*.json", ""), ("server.json", "Offered")));
        Assert.Equal("of 0.1", TextOf(Files().Read("settings.json")));
        Assert.Equal(["1.json"], Files().List("Assistant"));
        Assert.Null(Files().Read("server.json"));
        Assert.Equal("to ask about", TextOf(Files().Read(@"Offered\server.json")));
        Assert.Null(Files().Read("other.json"));

        WriteInProfile("settings.json", "of another program");
        Files().Delete("settings.json");

        Assert.Equal(0, Files().TakeOver(_profile, ("settings.json", "")));
        Assert.Null(Files().Read("settings.json"));
    }

    [Fact]
    public void WithoutAnEarlierVersion_WhatIsInTheProfileNeverCounts()
    {
        WriteInProfile("settings.json", "of another program");

        Assert.Equal(0, Files().TakeOver(null, ("settings.json", "")));
        Assert.Equal(0, Files().TakeOver(_profile, ("settings.json", "")));
        Assert.Null(Files().Read("settings.json"));
    }

    [ElevatedFact]
    public void OnlyAdministratorsCanHaveWrittenThem_AndALinkIsNotFollowed()
    {
        var state = Path.Combine(_base, "secured");
        SecureStateRoot.Ensure(state);
        var files = new SecureUserFiles(state, User);

        var secret = Path.Combine(_base, "secret.txt");
        File.WriteAllText(secret, "of somebody else");
        File.CreateSymbolicLink(Path.Combine(_profile, "settings.json"), secret);
        WriteInProfile("key.dat", "of 0.1");

        Assert.Equal(1, files.TakeOver(_profile, ("settings.json", ""), ("key.dat", "")));
        Assert.Null(files.Read("settings.json"));
        SecureStateRoot.AssertTrusted(files.PathOf(""));
        SecureStateRoot.AssertTrusted(files.PathOf("key.dat"));

        var security = new FileInfo(files.PathOf("key.dat")).GetAccessControl();
        security.SetOwner(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
        new FileInfo(files.PathOf("key.dat")).SetAccessControl(security);
        Assert.Throws<InvalidOperationException>(() => files.Read("key.dat"));
    }
}
