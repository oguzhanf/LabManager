using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Core.Tests;

public class Ipv4Tests
{
    private static Ipv4Prefix P(string text) => Ipv4Prefix.Parse(text);

    private static Ipv4Prefix[] All(params string[] texts) => texts.Select(P).ToArray();

    // ---- text ----

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/8")]
    [InlineData("192.168.100.0/24")]
    [InlineData("192.168.100.7/32")]
    [InlineData("255.255.255.255/32")]
    public void ANetwork_ReadsBackAsItWasWritten(string text)
    {
        Assert.Equal(text, P(text).ToString());
        Assert.Equal(text, P($"  {text} ").ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("192.168.100.0")]
    [InlineData("192.168.100.0/")]
    [InlineData("192.168.100.0/33")]
    [InlineData("192.168.100.0/-1")]
    [InlineData("192.168.100.0/2 4")]
    [InlineData("192.168.100.0/24/24")]
    [InlineData("192.168.100/24")]
    [InlineData("192.168.100.0.0/24")]
    [InlineData("192.168.256.0/24")]
    [InlineData("192.168.+1.0/24")]
    [InlineData("192.168.0100.0/24")]
    [InlineData("fd00::/24")]
    public void TextThatIsNotANetwork_IsRefused(string? text)
    {
        Assert.False(Ipv4Prefix.TryParse(text, out var prefix, out var problem));
        Assert.Equal(default, prefix);
        Assert.Contains("192.168.100.0/24", problem);
        Assert.Throws<FormatException>(() => Ipv4Prefix.Parse(text));
    }

    [Fact]
    public void ALeadingZero_IsRefused_BecauseSomeToolsReadItAsOctal() =>
        Assert.False(Ipv4Address.TryParse("010.0.0.1", out _));

    [Fact]
    public void AnAddressInsideANetwork_IsNotSilentlyCorrected_AndTheMessageNamesTheNetwork()
    {
        Assert.False(Ipv4Prefix.TryParse("192.168.100.5/24", out _, out var problem));
        Assert.Contains("The network is 192.168.100.0/24.", problem);

        Assert.True(Ipv4Prefix.TryParseHost("192.168.100.5/24", out var address, out var network));
        Assert.Equal("192.168.100.5", address.ToString());
        Assert.Equal(P("192.168.100.0/24"), network);
    }

    [Fact]
    public void InAPlan_NetworksAreText_AndTextThatIsNotOneIsRefused()
    {
        var json = PlanJson.ToElement(new Wanted(P("192.168.100.0/24"), Ipv4Address.Parse("192.168.100.1"), null));

        Assert.Equal("""{"range":"192.168.100.0/24","gateway":"192.168.100.1"}""", json.GetRawText());
        Assert.Equal(new Wanted(P("192.168.100.0/24"), Ipv4Address.Parse("192.168.100.1"), null), PlanJson.FromElement<Wanted>(json));

        Assert.Throws<FormatException>(() => PlanJson.FromElement<Wanted>(PlanJson.ToElement(new { range = "192.168.100.5/24" })));
        Assert.Throws<FormatException>(() => PlanJson.FromElement<Wanted>(PlanJson.ToElement(new { range = 24 })));
    }

    private sealed record Wanted(Ipv4Prefix Range, Ipv4Address Gateway, Ipv4Prefix? Second);

    // ---- one network ----

    [Theory]
    [InlineData("192.168.100.0/24", "192.168.100.1", "192.168.100.254", "192.168.100.255", "255.255.255.0", 256)]
    [InlineData("192.168.100.8/30", "192.168.100.9", "192.168.100.10", "192.168.100.11", "255.255.255.252", 4)]
    [InlineData("192.168.100.8/31", "192.168.100.8", "192.168.100.9", "192.168.100.9", "255.255.255.254", 2)]
    [InlineData("192.168.100.8/32", "192.168.100.8", "192.168.100.8", "192.168.100.8", "255.255.255.255", 1)]
    [InlineData("0.0.0.0/0", "0.0.0.1", "255.255.255.254", "255.255.255.255", "0.0.0.0", 4294967296)]
    public void AddressesOfANetwork(string text, string firstUsable, string lastUsable, string last, string mask, long count)
    {
        var prefix = P(text);

        Assert.Equal(firstUsable, prefix.FirstUsable.ToString());
        Assert.Equal(lastUsable, prefix.LastUsable.ToString());
        Assert.Equal(last, prefix.Last.ToString());
        Assert.Equal(mask, prefix.Mask.ToString());
        Assert.Equal(count, prefix.AddressCount);
        Assert.Equal(prefix.Last, prefix.AddressAt(count - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => prefix.AddressAt(count));
    }

    [Fact]
    public void Covering_IsTheSmallestNetworkThatHoldsAllOfThem()
    {
        Assert.Equal(P("192.168.100.0/23"), Ipv4Prefix.Covering(All("192.168.100.0/24", "192.168.101.0/24")));

        // Neighbours, but on two sides of a boundary: no /23 holds both.
        Assert.Equal(P("192.168.96.0/21"), Ipv4Prefix.Covering(All("192.168.99.0/24", "192.168.100.0/24")));
        Assert.Equal(P("192.168.100.0/24"), Ipv4Prefix.Covering(All("192.168.100.128/25", "192.168.100.0/24")));
        Assert.Equal(P("0.0.0.0/0"), Ipv4Prefix.Covering(All("10.0.0.0/8", "192.168.0.0/16")));
        Assert.Throws<ArgumentException>(() => Ipv4Prefix.Covering([]));
    }

    [Fact]
    public void Split_IsLazy_AndReachesTheLastAddressWithoutOverflow()
    {
        Assert.Equal(All("192.168.100.0/26", "192.168.100.64/26", "192.168.100.128/26", "192.168.100.192/26"),
            P("192.168.100.0/24").Split(26));
        Assert.Equal(All("0.0.0.0/32", "0.0.0.1/32"), P("0.0.0.0/0").Split(32).Take(2));
        Assert.Equal(P("255.255.255.255/32"), P("255.255.255.252/30").Split(32).Last());

        // At the call, not at the first element.
        Assert.Throws<ArgumentOutOfRangeException>(() => { P("192.168.100.0/24").Split(23); });
    }

    // ---- against counting addresses one by one ----

    private static readonly Ipv4Prefix Small = P("192.168.100.32/27");

    private static readonly List<Ipv4Prefix> EverySubnet =
        Enumerable.Range(Small.Length, 33 - Small.Length).SelectMany(Small.Split).ToList();

    private static HashSet<uint> Addresses(IEnumerable<Ipv4Prefix> prefixes) =>
        prefixes.SelectMany(p => Enumerable.Range(0, (int)p.AddressCount).Select(i => p.AddressAt(i).Value)).ToHashSet();

    [Fact]
    public void ContainsAndOverlaps_AgreeWithTheAddresses()
    {
        foreach (var a in EverySubnet)
        foreach (var b in EverySubnet)
        {
            var (inA, inB) = (Addresses([a]), Addresses([b]));

            Assert.Equal(inA.IsSupersetOf(inB), a.Contains(b));
            Assert.Equal(inA.Overlaps(inB), a.Overlaps(b));
            Assert.Equal(inA.Contains(b.Network.Value), a.Contains(b.Network));
        }
    }

    [Fact]
    public void FindFreeAndFreeBlocks_AgreeWithTryingEveryCandidate()
    {
        var random = new Random(20261229);

        for (var run = 0; run < 2000; run++)
        {
            // Nested and repeated ranges on purpose: a host has a network and its addresses in one list.
            var used = Enumerable.Range(0, random.Next(0, 7)).Select(_ => EverySubnet[random.Next(1, EverySubnet.Count)]).ToList();

            for (var length = Small.Length; length <= 32; length++)
            {
                var expected = Small.Split(length).Cast<Ipv4Prefix?>().FirstOrDefault(c => !used.Any(c!.Value.Overlaps));
                Assert.Equal(expected, Ipv4Space.FindFree(length, Small, used));
            }

            var free = Ipv4Space.FreeBlocks(Small, used).ToList();
            var taken = Addresses(used);

            Assert.Equal(Addresses([Small]).Where(a => !taken.Contains(a)), free.SelectMany(b => Addresses([b])));

            // As few as possible: two halves of one network would have been reported as that network.
            Assert.DoesNotContain(free, b => b.Length > 0 && Ipv4Prefix.Containing(b.Network, b.Length - 1).Split(b.Length).All(free.Contains));
        }
    }

    // ---- finding room ----

    [Fact]
    public void FindFree_SearchesTheRangesInTheOrderGiven()
    {
        var ranges = All("192.168.0.0/16", "10.0.0.0/8");

        Assert.Equal(P("192.168.1.0/24"), Ipv4Space.FindFree(24, ranges, All("192.168.0.0/24", "10.0.0.0/24")));
        Assert.Equal(P("10.0.1.0/24"), Ipv4Space.FindFree(24, ranges, All("192.168.0.0/16", "10.0.0.0/24")));
        Assert.Null(Ipv4Space.FindFree(24, ranges, All("0.0.0.0/0")));
    }

    [Fact]
    public void FindFree_WorksAtBothEndsOfTheAddressSpace()
    {
        Assert.Equal(P("0.0.0.0/0"), Ipv4Space.FindFree(0, P("0.0.0.0/0"), []));
        Assert.Equal(P("255.255.255.255/32"), Ipv4Space.FindFree(32, P("255.255.255.252/30"), All("255.255.255.252/31", "255.255.255.254/32")));
        Assert.Null(Ipv4Space.FindFree(32, P("255.255.255.252/30"), All("255.255.255.252/30")));
    }

    [Fact]
    public void FindFree_InARangeThatIsTooSmall_FindsNothing() =>
        Assert.Null(Ipv4Space.FindFree(16, P("192.168.100.0/24"), []));
}
