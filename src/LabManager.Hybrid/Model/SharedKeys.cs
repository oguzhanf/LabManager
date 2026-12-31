using System.Security.Cryptography;

namespace LabManager.Hybrid.Model;

/// <summary>Rules for the key both ends of a tunnel share.</summary>
public static class SharedKeys
{
    /// <summary>The name of the plan secret when the user enters a key instead of having one made.</summary>
    public const string SecretName = "sharedKey";

    /// <summary>40 letters and digits hold about 238 bits, and no tool on either side has to escape them.</summary>
    private const int Length = 40;

    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string Generate() => RandomNumberGenerator.GetString(Letters, Length);

    /// <summary>
    /// Why this key cannot be used, or null. The message never repeats the key. Azure takes up to 128 printable
    /// ASCII characters, but no space, hyphen or tilde.
    /// </summary>
    public static string? FindProblem(string key)
    {
        if (AutomatedLabLinks.IsBuiltInKey(key))
            return "This is AutomatedLab's built-in key. Anyone can read it in AutomatedLab's source, so choose another one.";
        if (key.Length < 16) return "The shared key needs at least 16 characters.";
        if (key.Length > 128) return "The shared key can have at most 128 characters.";

        return key.Any(c => c is <= ' ' or > '~' or '-' or '~')
            ? "The shared key can only have letters, digits and ASCII symbols, without spaces, hyphens and tildes."
            : null;
    }
}
