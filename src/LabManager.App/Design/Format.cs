using System.Globalization;

namespace LabManager.App.Design;

/// <summary>Times, sizes and money, written the same way on every page.</summary>
public static class Format
{
    /// <summary>"8 s", "14 min 2 s", "1 h 17 min", "2 d 4 h".</summary>
    public static string Duration(TimeSpan span) => span switch
    {
        { TotalSeconds: < 0 } => "",
        { TotalMinutes: < 1 } => $"{(int)span.TotalSeconds} s",
        { TotalHours: < 1 } => $"{(int)span.TotalMinutes} min {span.Seconds} s",
        { TotalDays: < 1 } => $"{(int)span.TotalHours} h {span.Minutes} min",
        _ => $"{(int)span.TotalDays} d {span.Hours} h",
    };

    /// <summary>An expected time, without false precision: "1 min", "40 min", "1 h 15 min".</summary>
    public static string Expected(TimeSpan span)
    {
        var minutes = (int)Math.Max(1, Math.Round(span.TotalMinutes));
        return minutes < 60 ? $"{minutes} min"
            : minutes % 60 == 0 ? $"{minutes / 60} h"
            : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>"just now", "5 min ago", "3 h ago", then the day and time.</summary>
    public static string When(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var now = DateTimeOffset.Now;
        var ago = now - local;

        return ago switch
        {
            { TotalMinutes: < 1 } => "just now",
            { TotalHours: < 1 } => $"{(int)ago.TotalMinutes} min ago",
            _ when local.Date == now.Date => $"{(int)ago.TotalHours} h ago",
            _ when local.Date == now.Date.AddDays(-1) => $"yesterday {local:t}",
            _ when local.Year == now.Year => local.ToString("d MMM, ", CultureInfo.CurrentCulture) + local.ToString("t", CultureInfo.CurrentCulture),
            _ => local.ToString("d MMM yyyy", CultureInfo.CurrentCulture),
        };
    }

    /// <summary>"512 MB", "61 GB", "1.3 TB".</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // One decimal only where it tells something: 1.3 TB, but 61 GB.
        var digits = unit > 0 && value < 10 && Math.Round(value, 1) % 1 != 0 ? 1 : 0;
        return value.ToString($"N{digits}", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    /// <summary>"142.35 USD".</summary>
    public static string Money(decimal amount, string currency) =>
        $"{amount.ToString("N2", CultureInfo.CurrentCulture)} {currency}";

    /// <summary>"1 machine", "4 machines".</summary>
    public static string Count(int number, string one, string? many = null) =>
        number == 1 ? $"1 {one}" : $"{number} {many ?? one + "s"}";
}
