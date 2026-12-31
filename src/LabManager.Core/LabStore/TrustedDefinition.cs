using LabManager.Core.Models;

namespace LabManager.Core.LabStore;

/// <summary>
/// The definition of a lab for everything that acts on it. It decides what is created, changed and deleted, so it only
/// counts when nobody but administrators can change it. The pages show every lab, and say so for the others.
///
/// "Others can change it" means everybody besides administrators and Windows. That can be another user of this computer,
/// and also a program of the same user that runs without administrator rights.
/// </summary>
public static class TrustedDefinition
{
    /// <summary>The capability that says who can change the definitions, and has the plans that protect them.</summary>
    public const string Capability = "labs.definitions";

    /// <summary>Why the definition of a lab is not used, ready to show. Null when it is.</summary>
    public static string? WhyNot(Lab lab) => lab.TrustProblem is { } problem ? Refusal(lab.Name, problem) : null;

    /// <param name="problem">As in <see cref="Lab.TrustProblem"/>. Only the first part is named: the next files mostly have the same.</param>
    internal static string Refusal(string lab, string problem) =>
        $"The definition of lab '{lab}' is not used, because somebody besides administrators can change it. {problem.Split("; ")[0].TrimEnd('.')}. " +
        "Open Capabilities, 'Lab definitions', to see what can be done.";

    /// <summary>Reads a definition again right before it is used. It can have changed since a page showed it.</summary>
    /// <param name="store">Marks what it does not trust. See <see cref="Lab.TrustProblem"/>.</param>
    /// <exception cref="InvalidOperationException">The definition is gone, cannot be read, or others can change it.</exception>
    public static async Task<Lab> ReadAsync(ILabStore store, string name, CancellationToken cancellationToken) =>
        await FindAsync(store, name, cancellationToken) ?? throw new InvalidOperationException($"There is no definition of '{name}' any more.");

    /// <summary>The same for a lab that may not be there yet.</summary>
    /// <returns>Null when there is no lab with this name.</returns>
    /// <exception cref="InvalidOperationException">The definition cannot be read, or others can change it.</exception>
    public static async Task<Lab?> FindAsync(ILabStore store, string name, CancellationToken cancellationToken)
    {
        var lab = (await Task.Run(store.ReadAllLabs, cancellationToken)).FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (lab is null) return null;
        if (WhyNot(lab) is { } distrust) throw new InvalidOperationException(distrust);
        if (lab.ParseError is { } damage) throw new InvalidOperationException($"The definition of '{name}' cannot be read. {damage}");

        return lab;
    }
}
