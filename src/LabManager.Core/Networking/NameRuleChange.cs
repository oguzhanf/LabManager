using LabManager.Core.Plans;

namespace LabManager.Core.Networking;

/// <summary>
/// Sends the names of a domain to its own DNS servers, so this host finds the machines of a lab without a change to
/// its own DNS servers. Only rules that Lab Manager made are changed or deleted.
/// </summary>
public sealed record NameRuleChange : NetworkChange
{
    /// <summary>"contoso.com". The rule covers the domain itself and every name in it.</summary>
    public required string Domain { get; init; }

    public IReadOnlyList<Ipv4Address>? Before { get; init; }
    public IReadOnlyList<Ipv4Address>? After { get; init; }

    /// <summary>The names the rule holds: with a leading dot everything in the domain, without it the domain itself.</summary>
    public static IReadOnlyList<string> NamespacesOf(string domain) => [$".{domain}", domain];

    /// <summary>The domain a rule is for, without the leading dot.</summary>
    public static string DomainOf(NameRule rule) => rule.Namespaces.FirstOrDefault()?.TrimStart('.').ToLowerInvariant() ?? "";

    /// <summary>True when a rule is for exactly this domain.</summary>
    public static bool IsFor(NameRule rule, string domain) =>
        rule.Namespaces.Any(n => string.Equals(n.TrimStart('.'), domain, StringComparison.OrdinalIgnoreCase));

    public override HostNetworkParts GetParts() => HostNetworkParts.NameRules;

    public override StepCheck Check(HostNetwork now)
    {
        now.Require(HostNetworkParts.NameRules);

        var rules = now.NameRules.Where(r => IsFor(r, Domain)).ToList();
        var ours = rules.Where(r => r.IsOurs).ToList();

        if (After is null)
            return ours.Count == 0 ? StepCheck.Applied($"There is no rule for {Domain}.") : StepCheck.NotApplied();

        if (now.NameRulesComeFromPolicy)
            throw new PlanOutOfDateException("Group Policy now manages the name resolution rules of this host, so Windows ignores rules made here.");

        if (rules.FirstOrDefault(r => !r.IsOurs) is { } other)
            throw new PlanOutOfDateException($"Another program now has a rule for {Domain}: '{other.DisplayName}'.");

        if (ours.FirstOrDefault(r => !HasServers(r, After) && (Before is null || !HasServers(r, Before))) is { } changed)
            throw new PlanOutOfDateException($"The rule for {Domain} now names {string.Join(", ", changed.Servers)}.");

        return ours is [var only] && HasServers(only, After)
            ? StepCheck.Applied($"Names in {Domain} are asked from {string.Join(", ", After)}.", only.Id)
            : StepCheck.NotApplied();
    }

    public static bool HasServers(NameRule rule, IReadOnlyList<Ipv4Address> servers) =>
        rule.Servers.SequenceEqual(servers.Select(s => s.ToString()), StringComparer.Ordinal);

    public override ChangeStep ToStep()
    {
        var action = ActionFor(Before, After);
        static string? Text(IReadOnlyList<Ipv4Address>? servers) => servers is null ? null : string.Join(", ", servers);

        return new ChangeStep
        {
            Id = $"name:{Domain.ToLowerInvariant()}",
            Action = action,
            Resource = new PlanResource("Name resolution rule", Domain, Location: ThisHost),
            Title = action switch
            {
                ChangeAction.Create => $"Ask {Text(After)} for names in {Domain}",
                ChangeAction.Delete => $"Delete the name resolution rule for {Domain}",
                _ => $"Change the DNS servers for names in {Domain}",
            },
            Changes = [new("DNS servers", Text(Before), Text(After))],
            IsDestructive = action == ChangeAction.Delete,
            IsReversible = true,
            ReversalNote = action == ChangeAction.Create ? "Delete the rule." : "Set the rule as it was.",
            ExpectedDuration = TimeSpan.FromSeconds(5),
        };
    }

    public override NetworkChange Reverse() => this with { Before = After, After = Before };
}
