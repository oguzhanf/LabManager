using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace LabManager.Core.PowerShell;

/// <summary>
/// The errors of a Windows PowerShell process. When its command is encoded, PowerShell writes them as XML, together with its
/// warnings and its progress, and no argument changes that. What a program writes itself stands beside it as plain text.
/// </summary>
public static partial class PowerShellErrors
{
    private const string Header = "#< CLIXML";

    /// <summary>The errors as somebody can read them. A process that was ended can leave XML without an end.</summary>
    public static string Read(string output) =>
        Objects().Replace(output.Replace(Header, "", StringComparison.Ordinal), m => Decode(string.Concat(Errors().Matches(m.Value).Select(e => e.Groups[1].Value)))).Trim();

    private static string Decode(string text) =>
        Escaped().Replace(WebUtility.HtmlDecode(text), m => ((char)int.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    [GeneratedRegex("<Objs .*?(?:</Objs>|$)", RegexOptions.Singleline)]
    private static partial Regex Objects();

    [GeneratedRegex("<S S=\"Error\">(.*?)</S>", RegexOptions.Singleline)]
    private static partial Regex Errors();

    [GeneratedRegex("_x([0-9A-Fa-f]{4})_")]
    private static partial Regex Escaped();
}
