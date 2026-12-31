namespace LabManager.Core.PowerShell;

/// <summary>
/// Installs PowerShell modules for all users. The commands of PowerShell for that take sources, settings and even programs from
/// the profile and the registry of the user, also while they run, and every program of the user can change those. This takes
/// nothing from the user. Packages are downloaded into the memory of this process, compared with the hash that their source
/// names, and unpacked where only administrators can write.
/// </summary>
/// <param name="handler">Carries the requests. Tests and sample data have their own.</param>
/// <param name="folder">Another folder than the one for all users, for a module that is only saved.</param>
public sealed class ModuleInstaller(HttpMessageHandler handler, string? folder = null) : IDisposable
{
    private readonly ModuleFeed _feed = new(handler);
    private readonly string _folder = folder ?? ModuleFolders.AllUsers;
    private readonly IReadOnlyList<string> _used = folder is null ? ModuleFolders.Trusted : [folder];

    public void Dispose() => _feed.Dispose();

    /// <summary>The newest installed version of a module, or null.</summary>
    public string? FindInstalled(string name) => ModuleFolders.FindIn(name, _used)?.Version.ToString();

    /// <summary>The newest installed version that will do, or null.</summary>
    public string? FindInstalled(ModuleNeed need) =>
        ModuleFolders.FindAllIn(need.Name, _used).FirstOrDefault(m => need.Versions.Contains(ModuleVersions.Normalize(m.Version)))?.Version.ToString();

    public bool IsInstalled(ModuleNeed need) => FindInstalled(need) is not null;

    /// <summary>Whether exactly this version is installed. PowerShell keeps several beside each other.</summary>
    public bool IsInstalled(ModulePackage package) => IsInstalled(new ModuleNeed(package.Name, VersionRange.Exactly(package.Version)));

    /// <inheritdoc cref="ModuleFeed.FindNewestAsync"/>
    public Task<string?> FindNewestAsync(ModuleSource source, string module, CancellationToken cancellationToken = default) => _feed.FindNewestAsync(source, module, cancellationToken);

    /// <inheritdoc cref="ModuleFeed.DownloadAsync(string, CancellationToken)"/>
    public Task<byte[]> DownloadAsync(string address, CancellationToken cancellationToken = default) => _feed.DownloadAsync(address, cancellationToken);

    /// <summary>
    /// Finds the modules and everything they need, each in its newest release that will do. Most modules do not say which
    /// version they need, and those of AutomatedLab only fit together when they are equally new.
    /// </summary>
    /// <returns>What has to be installed, in this order: a module comes after everything it needs.</returns>
    /// <exception cref="InvalidOperationException">The source does not have one of them.</exception>
    public async Task<IReadOnlyList<ModulePackage>> FindAsync(ModuleSource source, IReadOnlyList<ModuleNeed> needs, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<string, ModuleRelease>(StringComparer.OrdinalIgnoreCase);
        for (IReadOnlyList<ModuleNeed> open = needs; open.Count > 0;)
        {
            var releases = await Task.WhenAll(open.DistinctBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Select(async need =>
            {
                var release = await _feed.FindAsync(source, need, cancellationToken)
                    ?? throw new InvalidOperationException($"{source.Address} does not have {need.Name} in {(need.Versions == VersionRange.Any ? "" : "the version ")}{need.Versions}.");

                // Only the package itself knows.
                return release.Needs is not null ? release
                    : release with { Needs = ZipContent.ReadNeeds(await _feed.DownloadAsync(release.Package, cancellationToken)) };
            }));

            foreach (var release in releases) found[release.Package.Name] = release;
            open = [.. releases.SelectMany(r => r.Needs!).Where(n => !found.ContainsKey(n.Name))];
        }

        var all = found.Values.SelectMany(r => r.Needs!).Concat(needs).ToLookup(n => n.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var need in all.SelectMany(n => n))
            if (!need.Versions.Contains(found[need.Name].Version))
                throw new InvalidOperationException($"{need.Name} is needed in the versions {need.Versions}, and also in others. Lab Manager cannot install both.");

        bool IsThere(ModuleRelease release)
        {
            if (IsInstalled(release.Package)) return true;

            // A source can be behind what is installed.
            var newest = ModuleVersions.Parse(FindInstalled(release.Package.Name));
            return newest is not null && newest > release.Version && all[release.Package.Name].All(n => n.Versions.Contains(newest));
        }

        var ordered = new List<ModulePackage>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name)
        {
            if (!visited.Add(name)) return;
            foreach (var need in found[name].Needs!) Add(need.Name);
            if (!IsThere(found[name])) ordered.Add(found[name].Package);
        }

        foreach (var need in needs) Add(need.Name);
        return ordered;
    }

    /// <summary>
    /// Installs what is missing. All of it is downloaded and checked before anything is unpacked, so a source that fails in the
    /// middle leaves nothing. Running it again goes on where an earlier run was stopped.
    /// </summary>
    /// <param name="onProgress">Gets a text and how much is done, from 0 to 1.</param>
    /// <exception cref="InvalidDataException">A package is not what it should be.</exception>
    /// <exception cref="HttpRequestException">A package could not be downloaded.</exception>
    public async Task InstallAsync(IReadOnlyList<ModulePackage> packages, Action<string, double?>? onProgress = null, CancellationToken cancellationToken = default)
    {
        foreach (var package in packages)
            if (!ModulePackage.IsName(package.Name) || ModuleVersions.Parse(package.Version) is null) throw new InvalidDataException($"'{package.Name} {package.Version}' is no module.");

        var missing = packages.Where(p => !IsInstalled(p)).ToList();
        var downloads = new List<byte[]>();
        foreach (var package in missing)
        {
            onProgress?.Invoke($"Downloading {package.Name} {package.Version}", 0.8 * downloads.Count / missing.Count);
            downloads.Add(await _feed.DownloadAsync(package, cancellationToken));

            foreach (var need in ZipContent.ReadNeeds(downloads[^1]))
                if (!IsInstalled(need) && !packages.Any(p => p.Name.Equals(need.Name, StringComparison.OrdinalIgnoreCase) && need.Versions.Contains(ModuleVersions.Parse(p.Version)!)))
                    throw new InvalidDataException($"Nothing was installed. {package.Name} {package.Version} also needs {need.Name}, {need.Versions}, and its source had not said so. Review the installation again.");
        }

        for (var i = 0; i < missing.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onProgress?.Invoke($"Installing {missing[i].Name} {missing[i].Version}", 0.8 + 0.2 * i / missing.Count);
            await UnpackAsync(missing[i], downloads[i]);
        }
    }

    /// <summary>Unpacks beside the place of the module and moves it there at the end, so a module is there completely or not at all.</summary>
    private async Task UnpackAsync(ModulePackage package, byte[] content)
    {
        var module = Path.Combine(_folder, package.Name);
        var unfinished = Path.Combine(module, $"{package.Version}.unfinished");
        await ZipContent.DeleteAsync(unfinished); // from a run that was stopped
        Directory.CreateDirectory(unfinished);

        try
        {
            ZipContent.UnpackModule(content, unfinished);

            // PowerShell only finds a module in a folder with the version that its manifest names.
            var version = ModuleFolders.ReadVersion(Path.Combine(unfinished, package.Name + ".psd1"));
            if (version is null || ModuleVersions.Parse(version) != ModuleVersions.Parse(package.Version))
                throw new InvalidDataException($"The package of {package.Name} {package.Version} has {(version is null ? "no module" : $"version {version}")} in it.");

            await ZipContent.PutInPlaceAsync(unfinished, Path.Combine(module, version));
        }
        catch
        {
            await ZipContent.DeleteAsync(unfinished);
            if (Directory.GetFileSystemEntries(module).Length == 0) Directory.Delete(module);
            throw;
        }
    }
}
