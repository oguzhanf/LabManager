using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Tests;

public class EncryptionTests
{
    [Fact]
    public void WhatTheAppSetsOnBothEnds_Fits()
    {
        Assert.Equal(EncryptionFit.Fits, Encryption.Compare(EncryptionSettings.Strong, ThroughWindows(EncryptionSettings.Strong), out _));

        // A Basic gateway has no settings of its own: Windows then has to offer something Azure accepts by default.
        Assert.Equal(EncryptionFit.Fits, Encryption.Compare(null, ThroughWindows(EncryptionSettings.AzureDefault), out _));
    }

    [Fact]
    public void BothDefaults_Fit() => Assert.Equal(EncryptionFit.Fits, Encryption.Compare(null, null, out _));

    [Fact]
    public void ADifferentValue_IsNamedWithBothSides()
    {
        var windows = EncryptionSettings.Strong with { DhGroup = "DHGroup2" };

        var fit = Encryption.Compare(EncryptionSettings.Strong, windows, out var differences);

        Assert.Equal(EncryptionFit.DoesNotFit, fit);
        Assert.Equal(new EncryptionDifference("Diffie-Hellman group", "DHGroup14", "DHGroup2"), Assert.Single(differences));
    }

    [Fact]
    public void WindowsWithoutSettings_CannotMeetAStrongerGroup()
    {
        Assert.Equal(EncryptionFit.DoesNotFit, Encryption.Compare(EncryptionSettings.Strong, null, out _));
        Assert.Equal(EncryptionFit.Unclear,
            Encryption.Compare(EncryptionSettings.Strong with { DhGroup = "DHGroup2" }, null, out _));
    }

    [Theory]
    [InlineData("DHGroup14", "GCMAES256", "GCMAES256", "None")]   // Azure's default key exchange is group 2 only.
    [InlineData("DHGroup2", "GCMAES256", "GCMAES256", "PFS2048")] // AES-GCM is offered without PFS only.
    [InlineData("DHGroup2", "AES192", "SHA256", "None")]
    public void SettingsOutsideAzuresDefault_DoNotFitIt(string group, string encryption, string integrity, string pfs)
    {
        var windows = EncryptionSettings.AzureDefault with
        {
            DhGroup = group, IpsecEncryption = encryption, IpsecIntegrity = integrity, PfsGroup = pfs,
        };

        Assert.Equal(EncryptionFit.DoesNotFit, Encryption.Compare(null, windows, out var differences));
        Assert.Single(differences);
    }

    [Fact]
    public void TwoNamesOfOneGroup_AreEqual() =>
        Assert.Equal(EncryptionFit.Fits, Encryption.Compare(
            EncryptionSettings.Strong with { DhGroup = "DHGroup2048", PfsGroup = "PFS14" }, EncryptionSettings.Strong, out _));

    [Fact]
    public void SettingsWindowsDoesNotHave_AreNamed()
    {
        var settings = EncryptionSettings.Strong with { IkeEncryption = "GCMAES256", IkeIntegrity = "GCMAES256" };

        Assert.Null(Encryption.ToWindows(settings));
        Assert.Equal(["IKE encryption GCMAES256", "IKE integrity GCMAES256"], Encryption.NotInWindows(settings));
    }

    private static EncryptionSettings ThroughWindows(EncryptionSettings settings) =>
        Encryption.FromWindows(Encryption.ToWindows(settings)!);
}

public class SharedKeyTests
{
    [Fact]
    public void AGeneratedKey_IsNewEachTimeAndPassesTheRules()
    {
        var keys = Enumerable.Range(0, 20).Select(_ => SharedKeys.Generate()).ToList();

        Assert.Equal(20, keys.Distinct().Count());
        Assert.All(keys, k => Assert.Null(SharedKeys.FindProblem(k)));
    }

    [Theory]
    [InlineData("Somepass1")]
    [InlineData("tooShort123")]
    [InlineData("has a space in the middle")]
    [InlineData("has-hyphens-in-the-middle")]
    [InlineData("has~a~tilde~in~the~middle")]
    [InlineData("hat-einen-Umlaut-ä-in-der-Mitte")]
    public void AKeyThatCannotBeUsed_IsRefusedWithoutRepeatingIt(string key)
    {
        var problem = SharedKeys.FindProblem(key);

        Assert.NotNull(problem);
        Assert.DoesNotContain(key, problem);
    }
}
