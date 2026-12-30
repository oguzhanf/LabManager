namespace LabManager.Core.Builder;

/// <summary>A small lab to begin with, so that nobody has to start from an empty page.</summary>
public sealed record LabStarter(string Key, string Title, string Description, params IReadOnlyList<LabStarter.Machine> Machines)
{
    /// <param name="Role">Null for a machine without a role.</param>
    public sealed record Machine(string? Role, bool IsClient = false);
}

/// <summary>None of them needs an ISO of another product than Windows, except SQL Server on this host.</summary>
public static class LabStarters
{
    public static IReadOnlyList<LabStarter> All { get; } =
    [
        new("domain", "A small domain", "Domain controller, server and client", new(RootDc), new(null), new(null, IsClient: true)),
        new("web", "Web and certificates", "Domain controller, certificate authority and web server", new(RootDc), new("CaRoot"), new("WebServer")),
        new("sql", "SQL Server in a domain", "Domain controller, database server and client", new(RootDc), new("SQLServer2022"), new(null, IsClient: true)),
        new("server", "One server", "A single machine without a domain", new LabStarter.Machine(null)),
    ];

    private const string RootDc = "RootDC";

    public static LabStarter? Find(string? key) => All.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}
