using System.Net;
using LabManager.Core.Capabilities;
using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

/// <summary>Where modules come from: what the user can choose, and what is asked for a newer version.</summary>
public sealed class ModuleSourceTests : IDisposable
{
    private static readonly ModuleSource Contoso = new("Contoso", "https://modules.contoso.com/nuget/powershell");

    private readonly string _list = Path.Combine(Path.GetTempPath(), $"lm-sources-{Guid.NewGuid():N}.xml");

    public void Dispose() => File.Delete(_list);

    [Theory]
    [InlineData("Contoso", "http://modules.contoso.com/nuget")]
    [InlineData("Contoso", @"\\server\modules")]
    [InlineData("Contoso", "https://www.powershellgallery.com@modules.contoso.com/nuget")] // leads to contoso.com
    [InlineData("Contoso", "https://modules.cont\u043Eso.com/nuget")] // one letter is Cyrillic
    [InlineData("Contoso", "https://modules.contoso.com/nuget?to=elsewhere")]
    [InlineData("PSGallery", "https://modules.contoso.com/nuget")]
    [InlineData("*", "https://modules.contoso.com/nuget")]
    public void AnAddressThatMisleads_OrWithoutHttps_IsNoSource(string name, string address) => Assert.Null(ModuleSource.From(name, address));

    [Fact]
    public void TheGallery_IsKnownByItsAddress_WhateverItIsCalled() =>
        Assert.Equal(ModuleSource.Gallery, ModuleSource.From("Mirror", "https://www.PowerShellGallery.com/api/v2/"));

    // ---- The list of PowerShell ----

    /// <summary>The form in which PowerShell keeps its list, with the parts that matter here.</summary>
    private RegisteredSources ReadList(params (string Name, string Address)[] entries)
    {
        var list = string.Concat(entries.Select(e =>
            $"<En><S N=\"Key\">{e.Name}</S><Obj N=\"Value\" RefId=\"1\"><MS><S N=\"Name\">{e.Name}</S><S N=\"SourceLocation\">{e.Address}</S></MS></Obj></En>"));
        File.WriteAllText(_list, $"<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj RefId=\"0\"><DCT>{list}</DCT></Obj></Objs>");
        return RegisteredSources.Read(_list);
    }

    [Fact]
    public void TheListOfPowerShell_OnlySaysWhatToOffer()
    {
        var sources = ReadList(("Contoso", Contoso.Address + "/"), ("Old", "http://old.contoso.com/nuget"), ("Lab_x0020_files", "https://files.contoso.com/nuget"));

        Assert.True(sources.LacksGallery);
        Assert.Equal([Contoso, new ModuleSource("Lab files", "https://files.contoso.com/nuget")], sources.Others);

        // A program has given the gallery another address.
        sources = ReadList(("PSGallery", "https://modules.fabrikam.com/nuget"));
        Assert.False(sources.LacksGallery);
        Assert.Empty(sources.Others);
    }

    [Fact]
    public void WithoutAList_PowerShellUsesTheGallery_ButOneThatCannotBeReadDoesNotSaySo()
    {
        Assert.False(RegisteredSources.Read(_list).LacksGallery);

        foreach (var content in new[] { "<Objs", "<!DOCTYPE Objs [<!ENTITY a \"b\">]><Objs>&a;</Objs>" })
        {
            File.WriteAllText(_list, content);
            Assert.True(RegisteredSources.Read(_list).LacksGallery);
        }
    }

    // ---- The choice ----

    private sealed class Store : IModuleSourceStore
    {
        public ModuleSource? Saved { get; private set; }
        public Exception? LoadError { get; init; }

        public ModuleSource? Load() => LoadError is null ? Saved : throw LoadError;
        public void Save(ModuleSource source) => Saved = source;
    }

    [Fact]
    public void WhereTheGalleryWasRemoved_TheUserIsAskedFirst()
    {
        var store = new Store();
        var sources = new ModuleSources(store, () => new RegisteredSources(true, [Contoso]));

        Assert.NotNull(sources.Current.WhyChoose);
        Assert.Equal([ModuleSource.Gallery, Contoso], sources.Offers);

        // Also the gallery is an answer.
        foreach (var choice in new[] { Contoso, ModuleSource.Gallery })
        {
            sources.Choose(choice, MemoryAccessStore.Policy());
            Assert.Equal(new ModuleSourceState(choice), new ModuleSources(store, () => new RegisteredSources(true, [])).Current);
        }
    }

    [Fact]
    public void AChoiceThatCannotBeRead_DoesNotTurnIntoTheGallery()
    {
        var sources = new ModuleSources(new Store { LoadError = new FormatException("It is damaged.") }, () => new RegisteredSources(false, []));

        Assert.Contains("It is damaged.", sources.Current.WhyChoose);
    }

    [Fact]
    public void ChangingTheSource_NeedsManageOnLabs()
    {
        var store = new Store();
        var sources = new ModuleSources(store, () => new RegisteredSources(false, []));

        Assert.Throws<AccessDeniedException>(() => sources.Choose(Contoso, MemoryAccessStore.Policy((CapabilityArea.Labs, AccessLevel.View))));
        Assert.Null(store.Saved);
    }

    // ---- The newest version ----

    private sealed class Answer(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public Uri? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }

    /// <summary>A client reports a timeout like this.</summary>
    private sealed class NoAnswer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request timed out.");
    }

    private static string Feed(params (string Id, string Version)[] entries) =>
        "<feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\">" +
        string.Concat(entries.Select(e => $"<entry><id>x</id><title>{e.Id}</title><d:Id>{e.Id}</d:Id><d:Version>{e.Version}</d:Version></entry>")) + "</feed>";

    [Fact]
    public async Task TheNewestVersion_IsAReleaseOfThisModule_WhateverElseTheSourceSends()
    {
        var answer = new Answer(HttpStatusCode.OK, Feed(
            ("AutomatedLab.Common", "9.9.9"), ("AutomatedLab", "5.9.0"), ("automatedlab", "5.61.0"), ("AutomatedLab", "5.62.0-preview1")));
        using var feed = new ModuleFeed(answer);

        Assert.Equal("5.61.0", await feed.FindNewestAsync(Contoso, "AutomatedLab"));
        Assert.Equal(Contoso.Address + "/Packages()?$filter=Id%20eq%20%27AutomatedLab%27%20and%20IsLatestVersion", answer.Asked!.AbsoluteUri);
        Assert.Null(await feed.FindNewestAsync(Contoso, "AnotherModule"));
    }

    [Fact]
    public async Task ASourceThatDoesNotAnswer_IsAnError_AndNotACancellation()
    {
        // The update service takes a cancellation for the end of the app, and would never ask again.
        HttpMessageHandler[] handlers = [new Answer(HttpStatusCode.Forbidden, ""), new Answer(HttpStatusCode.OK, "<html>Sign in<br></html>"), new NoAnswer()];

        foreach (var handler in handlers)
        {
            using var feed = new ModuleFeed(handler) { Pause = TimeSpan.Zero };
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => feed.FindNewestAsync(Contoso, "AutomatedLab"));
            Assert.StartsWith(Contoso.Address, error.Message);
        }
    }

    /// <summary>Answers the third time.</summary>
    private sealed class Busy(HttpStatusCode before) : HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(++Asked < 3 ? new HttpResponseMessage(before) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed(("AutomatedLab", "5.61.0"))) });
    }

    [Fact]
    public async Task ABusySource_IsAskedAgain_ButNotOneThatRefuses()
    {
        var (busy, closed) = (new Busy(HttpStatusCode.ServiceUnavailable), new Busy(HttpStatusCode.Unauthorized));
        using var first = new ModuleFeed(busy) { Pause = TimeSpan.Zero };
        using var second = new ModuleFeed(closed) { Pause = TimeSpan.Zero };

        Assert.Equal("5.61.0", await first.FindNewestAsync(Contoso, "AutomatedLab"));
        await Assert.ThrowsAsync<HttpRequestException>(() => second.FindNewestAsync(Contoso, "AutomatedLab"));
        Assert.Equal((3, 1), (busy.Asked, closed.Asked));
    }
}
