using LabManager.Core.Roles;

namespace LabManager.Core.Tests;

/// <summary>
/// Guards the generated role catalogue. AutomatedLab.Roles is a [Flags] enum in
/// which several names are unions of other roles; treating a mask as an
/// assignable role would let the wizard put a bitmask on a machine.
/// </summary>
public class RoleCatalogTests
{
    [Fact]
    public void All_ContainsEveryEnumName()
    {
        Assert.Equal(63, RoleCatalog.All.Count);
    }

    [Fact]
    public void Assignable_ExcludesCompositeMasks()
    {
        Assert.Equal(56, RoleCatalog.Assignable.Count);
        Assert.All(RoleCatalog.Assignable, r => Assert.False(r.IsComposite));
    }

    [Fact]
    public void Composites_AreExactlyTheKnownUnions()
    {
        Assert.Equal(
            ["ADDS", "SharePoint", "SCOM", "Dynamics", "RDS", "SCVMM", "SQLServer"],
            RoleCatalog.Composites.Select(r => r.Name));
    }

    [Fact]
    public void EveryAssignableRoleValueIsASingleBit()
    {
        Assert.All(RoleCatalog.Assignable, r =>
            Assert.True((r.Value & (r.Value - 1)) == 0 && r.Value != 0,
                $"{r.Name} = {r.Value} is not a single bit"));
    }

    [Fact]
    public void CompositeValue_IsTheUnionOfItsMembers()
    {
        foreach (var composite in RoleCatalog.Composites)
        {
            var union = composite.ComposedOf
                .Select(RoleCatalog.Find)
                .OfType<LabRole>()
                .Aggregate(0UL, (acc, r) => acc | r.Value);

            Assert.Equal(composite.Value, union);
        }
    }

    [Fact]
    public void Adds_ExpandsToTheThreeDomainControllerRoles()
    {
        Assert.Equal(
            ["RootDC", "FirstChildDC", "DC"],
            RoleCatalog.Expand("ADDS").Select(r => r.Name));
    }

    [Fact]
    public void SqlServerComposite_CoversEverySqlVersion()
    {
        Assert.Equal(
            [
                "SQLServer2012", "SQLServer2014", "SQLServer2016", "SQLServer2017",
                "SQLServer2019", "SQLServer2022", "SQLServer2025",
            ],
            RoleCatalog.Expand("SQLServer").Select(r => r.Name));
    }

    [Fact]
    public void Expand_OnSingleRoleReturnsItself()
    {
        var expanded = Assert.Single(RoleCatalog.Expand("FileServer"));
        Assert.Equal("FileServer", expanded.Name);
    }

    [Fact]
    public void Expand_OnUnknownRoleReturnsEmpty()
    {
        Assert.Empty(RoleCatalog.Expand("NoSuchRole"));
    }

    [Fact]
    public void Find_IsCaseInsensitive()
    {
        Assert.NotNull(RoleCatalog.Find("rootdc"));
        Assert.Equal("RootDC", RoleCatalog.Find("ROOTDC")!.Name);
    }

    [Fact]
    public void EveryRoleHasADisplayNameAndCategory()
    {
        Assert.All(RoleCatalog.All, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.DisplayName), $"{r.Name} has no display name");
            Assert.NotEqual(RoleCategory.Other, r.Category);
        });
    }

    [Fact]
    public void RoleNamesAreUnique()
    {
        Assert.Equal(RoleCatalog.All.Count, RoleCatalog.All.Select(r => r.Name).Distinct().Count());
    }

    [Fact]
    public void AssignableByCategory_CoversEveryAssignableRole()
    {
        var grouped = RoleCatalog.AssignableByCategory().SelectMany(g => g).ToList();
        Assert.Equal(RoleCatalog.Assignable.Count, grouped.Count);
    }
}
