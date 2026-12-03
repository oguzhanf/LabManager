namespace LabManager.Core.Roles;

/// <summary>Editorial grouping used by the role picker.</summary>
public enum RoleCategory
{
    ActiveDirectory,
    CertificateServices,
    Networking,
    FileAndStorage,
    Web,
    Database,
    SharePoint,
    Productivity,
    Development,
    DevOps,
    Federation,
    Management,
    Monitoring,
    VirtualizationManagement,
    Virtualization,
    RemoteDesktop,
    ConfigurationManager,
    Dynamics,
    Other,
}

/// <summary>A single entry from AutomatedLab's role enum.</summary>
public sealed class LabRole
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public required RoleCategory Category { get; init; }

    /// <summary>The bit value from the AutomatedLab.Roles flags enum.</summary>
    public required ulong Value { get; init; }

    /// <summary>
    /// True when this entry is a mask covering several roles rather than a role a
    /// machine can be given directly.
    /// </summary>
    public required bool IsComposite { get; init; }

    /// <summary>For a composite, the single-bit roles it expands to. Empty otherwise.</summary>
    public IReadOnlyList<string> ComposedOf { get; init; } = [];

    public string Description { get; init; } = "";
}

/// <summary>
/// The AutomatedLab role catalogue.
///
/// The role names, bit values and composite relationships come from
/// <c>RoleCatalogData.g.cs</c>, generated directly from the installed
/// <c>[AutomatedLab.Roles]</c> enum so it cannot drift from the module.
/// </summary>
public static partial class RoleCatalog
{
    /// <summary>Every entry in the enum, composites included.</summary>
    public static IReadOnlyList<LabRole> All => AllRoles;

    /// <summary>
    /// Roles a machine can actually be assigned. Excludes composite masks such as
    /// <c>SQLServer</c> or <c>RDS</c>, which are unions of other roles.
    /// </summary>
    public static IReadOnlyList<LabRole> Assignable { get; }

    /// <summary>Composite masks, offered in the picker as shortcuts that expand.</summary>
    public static IReadOnlyList<LabRole> Composites { get; }

    private static readonly Dictionary<string, LabRole> ByNameIndex;

    // These are derived from AllRoles, which lives in the generated partial. Field
    // initializers run in textual order within a file, but the order across a
    // partial class's files is not defined -- deriving them inline read AllRoles as
    // null. A static constructor is guaranteed to run after every field
    // initializer, so it is the safe place to build them.
    static RoleCatalog()
    {
        Assignable = AllRoles.Where(r => !r.IsComposite).ToList();
        Composites = AllRoles.Where(r => r.IsComposite).ToList();
        ByNameIndex = AllRoles.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
    }

    public static LabRole? Find(string name) =>
        ByNameIndex.GetValueOrDefault(name);

    public static IEnumerable<IGrouping<RoleCategory, LabRole>> AssignableByCategory() =>
        Assignable.GroupBy(r => r.Category).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal);

    /// <summary>
    /// Expands a role name to the concrete roles it represents. A single-bit role
    /// returns itself; a composite returns its members.
    /// </summary>
    public static IReadOnlyList<LabRole> Expand(string name)
    {
        var role = Find(name);
        if (role is null) return [];
        if (!role.IsComposite) return [role];

        return role.ComposedOf.Select(Find).OfType<LabRole>().ToList();
    }
}
