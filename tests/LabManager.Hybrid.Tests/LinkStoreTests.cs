using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Tests;

public class LinkStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("labmanager-links-").FullName;
    private readonly HashSet<string> _untrusted = [];

    private SecureLinkStore Store => new(_folder,
        path => { if (_untrusted.Contains(Path.GetFileName(path))) throw new InvalidOperationException("It is not owned by Administrators."); },
        path => new FileStream(path, FileMode.CreateNew));

    [Fact]
    public void ALink_ComesBackAsItWasSaved()
    {
        var record = Record("lab1 to hub");

        Store.Save(record);
        Store.Save(record with { ChangedAt = record.ChangedAt.AddHours(1) });

        var stored = Store.Load();
        var loaded = Assert.Single(stored.Records);
        Assert.Empty(stored.Problems);
        Assert.Equal(record.ChangedAt.AddHours(1), loaded.ChangedAt);
        Assert.Equal(record.Link.HyperV.Networks, loaded.Link.HyperV.Networks);
        Assert.Equal(record.Link.HyperV.Gateway, loaded.Link.HyperV.Gateway);
        Assert.Equal(record.Link.Encryption, loaded.Link.Encryption);
        Assert.Equal(record.Owned, loaded.Owned);
        Assert.True(loaded.Owns(OwnedKind.AzureResource, Hub.Gateway.ToUpperInvariant()));

        Store.Delete(record.Link.Id);
        Assert.Empty(Store.Load().Records);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void ARecordThatCannotBeTrustedOrRead_IsReported_AndTheOthersStillCount()
    {
        LinkRecord good = Record("good"), planted = Record("planted");
        Store.Save(good);
        Store.Save(planted);
        _untrusted.Add($"link-{planted.Link.Id:N}.json");
        File.WriteAllText(Path.Combine(_folder, "link-damaged.json"), "{ \"version\": 1, \"record\": {");
        File.WriteAllText(Path.Combine(_folder, "link-newer.json"), "{ \"version\": 2, \"record\": {} }");

        var stored = Store.Load();

        Assert.Equal("good", Assert.Single(stored.Records).Link.Name);
        Assert.Equal(3, stored.Problems.Count);
        Assert.Contains(stored.Problems, p => p.Contains("newer version of Lab Manager"));
    }

    [Fact]
    public void AStateFolderThatCannotBeTrusted_IsNotReadAtAll()
    {
        Store.Save(Record("lab1 to hub"));
        _untrusted.Add(Path.GetFileName(_folder));

        Assert.Empty(Store.Load().Records);
        Assert.Single(Store.Load().Problems);
        Assert.Throws<InvalidOperationException>(() => Store.Save(Record("another")));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static LinkRecord Record(string name) => new()
    {
        Link = new LinkDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            Labs = ["lab1"],
            HyperV = new HyperVEnd
            {
                Gateway = ScriptSandbox.Machine,
                InterfaceName = "Azure-hub",
                PublicEndpoint = new PublicEndpoint { Address = Ipv4Address.Parse("198.51.100.7"), Source = PublicAddressSource.Machine },
                Networks = [Ipv4Prefix.Parse("192.168.100.0/24")],
            },
            Azure = new AzureEnd
            {
                VirtualNetworkId = Hub.Network, Location = "westeurope", GatewayId = Hub.Gateway, GatewaySize = "Basic",
                PublicIpId = Hub.PublicIp, LocalGatewayId = Hub.LocalGateway, ConnectionId = Hub.Connection,
            },
            Encryption = EncryptionSettings.Strong,
        },
        Owned = [new(OwnedKind.AzureResource, Hub.Gateway), new(OwnedKind.MachineRoute, "10.0.0.0/16", ScriptSandbox.Machine, "192.168.100.4")],
        CreatedAt = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero),
        ChangedAt = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero),
    };
}
