using System.Collections.Concurrent;
using System.Security.Principal;
using LabManager.Core.Folders;

namespace LabManager.HyperV.Folders;

/// <summary>Accounts as the user knows them.</summary>
public static class Accounts
{
    /// <summary>Everyone, Authenticated Users, Users and Interactive.</summary>
    private static readonly string[] Everybody = [FolderRules.Everyone, "S-1-5-11", "S-1-5-32-545", "S-1-5-4"];

    /// <summary>A domain that cannot be reached takes seconds to say so.</summary>
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.Ordinal);

    /// <summary>The account this process runs as. Its other programs run without administrator rights.</summary>
    public static string Own { get; } = WindowsIdentity.GetCurrent().User?.Value ?? "";

    /// <summary>
    /// Who can do something that only administrators should: "every user of this computer", or "HOST1\anna and HOST1\bob".
    /// The user is an administrator himself, so for him it says which of his programs that is about.
    /// </summary>
    /// <param name="sids">Empty for an account that could not be read.</param>
    /// <param name="own">The account of the user. Only tests name one.</param>
    public static string Describe(IEnumerable<string> sids, string? own = null)
    {
        var names = sids.Select(sid => sid == (own ?? Own) ? OwnPrograms : NameOf(sid)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count switch
        {
            0 => "nobody else",
            _ when names.Contains(EveryUser) => EveryUser,
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
        };
    }

    private const string EveryUser = "every user of this computer";
    private const string OwnPrograms = "programs that you run without administrator rights";

    /// <summary>Whom something belongs to: "HOST1\anna".</summary>
    /// <param name="sid">Empty when it could not be read.</param>
    public static string NameOf(string sid) =>
        Everybody.Contains(sid) ? EveryUser
        : sid.Length == 0 ? "an account that cannot be read"
        : Names.GetOrAdd(sid, static unknown =>
        {
            try { return new SecurityIdentifier(unknown).Translate(typeof(NTAccount)).Value; }
            catch (SystemException) { return unknown; } // it was deleted, or its domain does not answer
        });
}
