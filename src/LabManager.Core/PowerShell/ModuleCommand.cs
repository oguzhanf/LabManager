using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using LabManager.Core.Capabilities;

namespace LabManager.Core.PowerShell;

/// <summary>
/// The mode of the app in which a lab job asks for PowerShell modules: no window, and one line of JSON on the standard output.
/// For some roles, AutomatedLab gets modules on this computer. It would use the commands of PowerShell for that, which load
/// programs that every program of the user can name.
/// </summary>
/// <param name="Names">None when the job only wants to know where modules come from.</param>
/// <param name="Folder">Where to save them. Null when the job only wants to know the newest version.</param>
/// <param name="Versions">Those that will do for each of them.</param>
public sealed record ModuleCommand(IReadOnlyList<string> Names, string? Folder, VersionRange Versions)
{
    public const string Switch = "--modules";

    /// <summary>False when the command line is not for this mode at all.</summary>
    /// <exception cref="ArgumentException">It is for this mode, but malformed.</exception>
    public static bool TryParse(IReadOnlyList<string> args, [NotNullWhen(true)] out ModuleCommand? command)
    {
        command = null;
        if (args.Count == 0 || args[0] != Switch) return false;

        try
        {
            var names = args.Count > 1 ? args[1].Split(',') : [];
            if (args.Count > 4 || !names.All(ModulePackage.IsName) || (args.Count > 2 && !Path.IsPathFullyQualified(args[2]))) throw new FormatException();

            command = new ModuleCommand(names, args.ElementAtOrDefault(2), VersionRange.Parse(args.ElementAtOrDefault(3)));
            return true;
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Usage: {Switch} [<names with commas in between> [<folder to save the modules in> [<versions, such as [2.0, 3.0)>]]]", ex);
        }
    }

    /// <param name="create">Creates the installer for a folder, or with null the one for all users.</param>
    /// <returns>JSON with "source" and "modules", each with "name" and "version", or with "error" and a message for the user.</returns>
    public async Task<string> RunAsync(Func<string?, ModuleInstaller> create, ModuleSourceState source, IAccessPolicy access, CancellationToken cancellationToken = default)
    {
        try
        {
            access.RequireManage(CapabilityArea.Labs, "Getting a PowerShell module for a lab");
            if (source.WhyChoose is { } why) throw new InvalidOperationException($"{why} Choose in Settings where Lab Manager gets modules.");

            var forAllUsers = Folder is null || ModuleFolders.AllUsers.Equals(Path.TrimEndingDirectorySeparator(Folder), StringComparison.OrdinalIgnoreCase);
            using var installer = create(forAllUsers ? null : Folder);
            var needs = Names.Select(n => new ModuleNeed(n, Versions)).ToList();
            if (Folder is not null) await installer.InstallAsync(await installer.FindAsync(source.Source, needs, cancellationToken), cancellationToken: cancellationToken);

            var modules = await Task.WhenAll(needs.Select(async need => new
            {
                name = need.Name,
                version = (Folder is not null ? installer.FindInstalled(need) : await installer.FindNewestAsync(source.Source, need.Name, cancellationToken))
                    ?? throw new InvalidOperationException($"{source.Source.Address} does not have {need.Name}."),
            }));
            return JsonSerializer.Serialize(new { source = source.Source.Address, modules });
        }
        catch (Exception ex)
        {
            // The job can only show what it reads here.
            return JsonSerializer.Serialize(new { error = ex.Message });
        }
    }
}
