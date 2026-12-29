using LabManager.Core.Features;

namespace LabManager.Core.Tests;

public class SearchRankingTests
{
    private static readonly (string Title, string Other)[] Items =
    [
        ("Machines", "Every virtual machine on this host"),
        ("lab1", "5 machines"),
        ("lab1-backup", "A backup copy"),
        ("lab1-DC1", "Machine in lab1, RootDC"),
        ("lab2-DC1", "Machine in lab2, RootDC"),
        ("GatewaySubnet", "Subnet"),
    ];

    private static IEnumerable<string> Rank(string query) =>
        SearchRanking.Rank(query, Items, i => i.Title, i => [i.Other]).Select(i => i.Title);

    [Fact]
    public void ANameThatIsTheQuery_ComesBeforeNamesThatStartWithIt()
    {
        Assert.Equal(["lab1", "lab1-DC1", "lab1-backup"], Rank("LAB1"));
    }

    [Fact]
    public void EveryWordHasToBeFound_AndMayBeInTheMiddleOfAName()
    {
        Assert.Equal(["lab2-DC1"], Rank("dc1 lab2"));
        Assert.Equal(["GatewaySubnet"], Rank("subnet"));
        Assert.Empty(Rank("lab1 gateway"));
    }

    [Fact]
    public void AName_CountsMoreThanADescription()
    {
        Assert.Equal("Machines", Rank("machine").First());
        Assert.Contains("lab1", Rank("machine"));
    }

    [Fact]
    public void AnEmptyQuery_KeepsEverythingInItsOrder()
    {
        Assert.Equal(Items.Select(i => i.Title), Rank("  "));
    }
}
