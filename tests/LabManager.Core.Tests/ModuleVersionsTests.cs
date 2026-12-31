using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

public class ModuleVersionsTests
{
    [Theory]
    [InlineData("5.61.0", "5.62.0", true)]
    [InlineData("5.61.0", "5.61.1", true)]
    [InlineData("5.61.0", "6.0.0", true)]
    [InlineData("5.61.0", "5.61.0", false)]
    [InlineData("5.62.0", "5.61.0", false)]
    [InlineData("5.9.0", "5.10.0", true)] // as numbers, not as text
    [InlineData("5.61", "5.61.0", false)] // the same release
    [InlineData("5.61.0", "5.61", false)]
    [InlineData("5.61.0.0", "5.61", false)]
    [InlineData("5.61", "5.61.1", true)]
    [InlineData(null, "5.62.0", false)]
    [InlineData("5.61.0", null, false)]
    [InlineData("", "5.62.0", false)]
    [InlineData("5.61.0", "garbage", false)]
    [InlineData("5.61.0", "5.62.0-preview1", false)] // nobody is told about a preview
    public void AVersionIsNewer_OnlyWhenBothAreKnownReleases(string? installed, string? other, bool expected) =>
        Assert.Equal(expected, ModuleVersions.IsNewer(installed, other));
}
