using System.Text.Json;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
using LabManager.Core.Security;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Readiness;

/// <summary>
/// One thing that can be installed or turned on. Its two scripts are constants. The check sets
/// <c>$global:LmResult = @{ applied = ...; detail = ... }</c> and only reads. What is downloaded has no scripts: the app
/// does that itself.
/// </summary>
public sealed record SetupItem(
    string Id, string Kind, string Name, string Title, TimeSpan Expected, string ReversalNote, string CheckScript = "", string ApplyScript = "")
{
    /// <summary>What it changes in detail, for the review.</summary>
    public IReadOnlyList<PropertyChange> Changes { get; init; } = [];

    /// <summary>For PowerShell modules, which <see cref="ModuleInstaller"/> installs with everything they need.</summary>
    public IReadOnlyList<ModuleNeed> Needs { get; init; } = [];

    /// <summary>How often it is tried when PowerShell ends in the middle of it. An error that the script reports counts at once.</summary>
    public int Attempts { get; init; } = 1;
}

/// <summary>What a fix achieves: the items it needs, in order.</summary>
public sealed record SetupGoal(
    string Id, string Title, string Summary, CapabilityArea Area, IReadOnlyList<SetupItem> Items, IReadOnlyList<string> Warnings)
{
    /// <summary>See <see cref="ChangePlan.RunsAlone"/>.</summary>
    public bool RunsAlone { get; init; }
}

/// <summary>What a setup plan carries for its executor.</summary>
public sealed record SetupPayload
{
    /// <summary>The new folder for lab sources: "D:\LabSources". Null when the plan creates none.</summary>
    public string? Folder { get; init; }

    /// <summary>Where modules come from, as the review showed it. Null when the plan installs none.</summary>
    public ModuleSource? Source { get; init; }

    /// <summary>The version of AutomatedLab to install. Null for the newest.</summary>
    public string? Version { get; init; }

    /// <summary>The releases to install, in this order. The review showed them, and nothing else is installed.</summary>
    public IReadOnlyList<ModulePackage>? Packages { get; init; }
}

/// <summary>Everything the app can set up on this computer, and the plans that do it.</summary>
/// <param name="modules">Where modules come from now. Null for the PowerShell Gallery.</param>
/// <param name="installer">Installs modules and downloads. Another one only for tests and sample data.</param>
/// <param name="labStore">Another one only in tests.</param>
public sealed class HostSetup(
    IHyperVProcessRunner runner, Func<ModuleSourceState>? modules = null, ModuleInstaller? installer = null, LabStoreFolder? labStore = null)
{
    private readonly ModuleInstaller _installer = installer ?? new ModuleInstaller(TrustedHttp.CreateHandler(followsRedirects: true));

    public const string PlanKind = "host.setup";

    /// <summary>One for all goals: Windows does not service two features at the same time.</summary>
    public const string Scope = "host:setup";

    private static readonly SetupItem HyperV = new(
        "feature:hyper-v", "Windows feature", "Hyper-V", "Turn on Hyper-V with its PowerShell module and tools",
        TimeSpan.FromMinutes(5), "Turn it off again in 'Turn Windows features on or off'.",
        FeatureCheck("'Microsoft-Hyper-V', 'Microsoft-Hyper-V-Management-PowerShell', 'Microsoft-Hyper-V-Management-Clients'"),
        FeatureApply("'Microsoft-Hyper-V', 'Microsoft-Hyper-V-Management-PowerShell', 'Microsoft-Hyper-V-Management-Clients'"));

    private static readonly SetupItem HyperVModule = new(
        "feature:hyper-v-powershell", "Windows feature", "Hyper-V module for Windows PowerShell", "Add the Hyper-V PowerShell module",
        TimeSpan.FromMinutes(2), "Turn it off again in 'Turn Windows features on or off'.",
        FeatureCheck("'Microsoft-Hyper-V-Management-PowerShell'"), FeatureApply("'Microsoft-Hyper-V-Management-PowerShell'"));

    private static readonly SetupItem HyperVTools = new(
        "feature:hyper-v-tools", "Windows feature", "Hyper-V GUI management tools", "Add the Hyper-V tools",
        TimeSpan.FromMinutes(2), "Turn it off again in 'Turn Windows features on or off'.",
        FeatureCheck("'Microsoft-Hyper-V-Management-Clients'"), FeatureApply("'Microsoft-Hyper-V-Management-Clients'"));

    private static readonly SetupItem HyperVService = new(
        "service:vmms", "Service", "Hyper-V Virtual Machine Management", "Start the Hyper-V service, now and with Windows",
        TimeSpan.FromMinutes(1), "Stop the service again in Services.",
        """
        $s = Get-Service -Name vmms -ErrorAction SilentlyContinue
        $global:LmResult = @{ applied = ($null -ne $s -and "$($s.Status)" -eq 'Running'); detail = $(if ($s) { "The service is $($s.Status)." } else { 'The service does not exist.' }) }
        """,
        """
        Set-Service -Name vmms -StartupType Automatic
        Start-Service -Name vmms
        """);

    private const string DeleteModules = @"Delete the folders of these versions in Program Files\WindowsPowerShell\Modules.";

    private static readonly SetupItem AutomatedLab = new(
        "module:automatedlab", "PowerShell module", "AutomatedLab", "Install AutomatedLab and what it needs", TimeSpan.FromMinutes(2), DeleteModules)
    {
        Needs = [new ModuleNeed("AutomatedLab", VersionRange.Any)],
    };

    /// <summary>
    /// Loads AutomatedLab without the settings stored for it. They decide in which folders it works, and others can change
    /// them. PSFramework reads them once, and this tells it that it has done so. The same as in worker.ps1.
    ///
    /// While it loads, AutomatedLab reads the samples in LabSources, and it stops when there is no such folder. So it gets
    /// one without samples. A step that needs LabSources names the right one afterwards.
    /// </summary>
    internal const string ImportAutomatedLab = """
        $settings = Get-Module -ListAvailable -Name PSFramework | Sort-Object Version -Descending | Select-Object -First 1
        if (-not $settings) { throw 'PSFramework is missing, which AutomatedLab needs. Install AutomatedLab again.' }
        Add-Type -Path (Join-Path $settings.ModuleBase 'bin\PSFramework.dll')
        [PSFramework.Configuration.ConfigurationHost]::ImportFromRegistryDone = $true
        Import-Module -Name $settings.Path
        Set-PSFConfig -Module AutomatedLab -Name LabSourcesLocation -Value $settings.ModuleBase
        try { Import-Module AutomatedLab }
        catch { throw "AutomatedLab could not be loaded. It stopped $("$($_.ScriptStackTrace)".Split("`n")[0].Trim()). $($_.Exception.Message)" }
        """;

    private static readonly SetupItem LabSources = new(
        "folder:labsources", "Folder", "LabSources", "Download the lab sources folder of AutomatedLab", TimeSpan.FromMinutes(2), "Delete the folder.")
    {
        Changes = [new("From", null, LabSourcesFolder.Address), new("Can change it", null, "Administrators and Windows"), new("Can read it", null, "Every user of this computer")],
    };

    private static readonly SetupItem SshClient = new(
        "capability:openssh-client", "Windows capability", "OpenSSH Client", "Add the OpenSSH client of Windows",
        TimeSpan.FromMinutes(3), "Remove it again in Settings, Optional features.",
        """
        $ssh = "$env:SystemRoot\System32\OpenSSH\ssh.exe"
        $global:LmResult = @{ applied = (Test-Path -LiteralPath $ssh); detail = $ssh }
        """,
        "Add-WindowsCapability -Online -Name 'OpenSSH.Client~~~~0.0.1.0'");

    private static readonly SetupItem AzureModules = new(
        "module:az", "PowerShell modules", "Azure modules", "Install the Azure modules that AutomatedLab needs", TimeSpan.FromMinutes(3), DeleteModules)
    {
        Needs = [.. AzureLabModules.Needed.Select(m => new ModuleNeed(m.Name, VersionRange.AtLeast(m.Version)))],
    };

    private static readonly SetupItem LabRemoting = new(
        "remoting:labs", "Windows settings", "PowerShell remoting to labs", "Let Windows PowerShell pass credentials on to lab machines",
        TimeSpan.FromMinutes(1), "Run 'Undo-LabHostRemoting -Force' in Windows PowerShell as administrator.",
        // The same values as in ComputerProbe.FindRemoting.
        """
        function Read-Key($Path) { Get-ItemProperty -LiteralPath "HKLM:\SOFTWARE\$Path" -ErrorAction SilentlyContinue }
        $client = Read-Key 'Microsoft\Windows\CurrentVersion\WSMAN\Client'
        $policy = Read-Key 'Policies\Microsoft\Windows\WinRM\Client'
        $hosts = if ($policy.TrustedHosts -eq 1) { $policy.TrustedHostsList } else { $client.trusted_hosts }
        $credSsp = if ($null -ne $policy.AllowCredSSP) { $policy.AllowCredSSP } else { $client.auth_credssp }
        $lists = [ordered]@{ AllowFreshCredentials = 'WSMAN/*'; AllowFreshCredentialsWhenNTLMOnly = 'WSMAN/*'; AllowSavedCredentials = 'TERMSRV/*'; AllowSavedCredentialsWhenNTLMOnly = 'TERMSRV/*' }
        $missing = @(
            if ($hosts -ne '*') { 'trusted hosts' }
            if ($credSsp -ne 1) { 'CredSSP' }
            foreach ($name in $lists.Keys) { if (('*', $lists[$name]) -notcontains (Read-Key "Policies\Microsoft\Windows\CredentialsDelegation\$name").'1') { $name } }
            if ((Read-Key 'Microsoft\Windows\CurrentVersion\Policies\System\CredSSP\Parameters').AllowEncryptionOracle -ne 2) { 'AllowEncryptionOracle' })
        $global:LmResult = @{ applied = ($missing.Count -eq 0); detail = $(if ($missing.Count) { "Not set: $($missing -join ', ')." } else { 'Set.' }) }
        """,
        $$"""
        {{ImportAutomatedLab}}
        Enable-LabHostRemoting -Force
        # It leaves a list with more than '*' in it as it is, and Import-Lab then refuses that list.
        if ((Get-Item -Path WSMan:\localhost\Client\TrustedHosts).Value -ne '*') { Set-Item -Path WSMan:\localhost\Client\TrustedHosts -Value '*' -Force }
        """)
    {
        Changes =
        [
            new("Computers WinRM connects to without knowing them", "As set now", "All"), new("CredSSP, which passes credentials on", "As set now", "On"),
            new("Policies for sending credentials", "As set now", "To every computer"), new("CredSSP with computers that lack the fix for CVE-2018-0886", "As set now", "Allowed"),
        ],

        // Each change makes Windows read the policies again. When it does so during the next change, access is denied, and
        // AutomatedLab ends the whole process. What was set until then stays, so the next attempt goes on from there.
        Attempts = 5,
    };

    private const string RestartNote =
        "Windows may have to restart before this works. Lab Manager does not restart it. Save your work first, then restart yourself.";

    public static SetupGoal TurnOnHyperV { get; } = new(
        "hyper-v", "Turn on Hyper-V", "Turns on the Windows feature that runs virtual machines.", CapabilityArea.Machines, [HyperV],
        [RestartNote, "Other virtualization software on this computer may run slower or stop working."]);

    public static SetupGoal StartHyperV { get; } = new(
        "hyper-v-service", "Start the Hyper-V service", "Starts the service that manages virtual machines.",
        CapabilityArea.Machines, [HyperVService], []);

    public static SetupGoal AddHyperVModule { get; } = new(
        "hyper-v-module", "Add the Hyper-V module", "Lab Manager changes machines through this PowerShell module.",
        CapabilityArea.Machines, [HyperVModule], [RestartNote]);

    public static SetupGoal AddConsole { get; } = new(
        "hyper-v-tools", "Add the Hyper-V tools", "Adds the program that shows the screen of a machine, and Hyper-V Manager.",
        CapabilityArea.Machines, [HyperVTools], [RestartNote]);

    public static SetupGoal InstallAutomatedLab { get; } = new(
        "automatedlab", "Install AutomatedLab", "Installs the module that builds labs, for all users of this computer.",
        CapabilityArea.Labs, [AutomatedLab], ["AutomatedLab is a community project under the MIT license."]);

    public static SetupGoal CreateLabSources { get; } = new(
        "labsources", "Create the lab sources folder", "Creates the folder where AutomatedLab looks for ISOs, tools and custom roles.",
        CapabilityArea.Labs, [LabSources],
        ["This downloads the folder from the AutomatedLab repository on GitHub.", "To copy an ISO into the folder, Windows asks for administrator rights."]);

    public static SetupGoal AddSshClient { get; } = new(
        "openssh-client", "Add the OpenSSH client", "Adds ssh.exe, which Lab Manager uses to connect to guests.",
        CapabilityArea.Guests, [SshClient], []);

    public static SetupGoal InstallAzureModules { get; } = new(
        "azure-modules", "Install the Azure modules", "Installs what AutomatedLab needs for labs in Azure, for all users of this computer.",
        CapabilityArea.Labs, [AzureModules], ["The modules are from Microsoft, under the Apache License 2.0."]);

    public static SetupGoal AllowLabRemoting { get; } = new(
        "lab-remoting", "Let AutomatedLab connect to machines", "AutomatedLab sets up machines over PowerShell remoting, and they pass the credentials on. Without it, AutomatedLab loads no lab.",
        CapabilityArea.Labs, [LabRemoting],
        [
            "This makes the computer less secure. Windows PowerShell then connects to computers it cannot identify, and can pass your credentials on to every one of them, also to those that never got the fix for a known hole in CredSSP (CVE-2018-0886).",
            "It applies to the whole computer, not only to labs.",
        ]);

    internal static IReadOnlyList<SetupGoal> Goals { get; } =
        [TurnOnHyperV, StartHyperV, AddHyperVModule, AddConsole, InstallAutomatedLab, CreateLabSources, AddSshClient, InstallAzureModules, AllowLabRemoting];

    private static readonly Dictionary<string, SetupItem> Items =
        Goals.SelectMany(g => g.Items).DistinctBy(i => i.Id).ToDictionary(i => i.Id, StringComparer.Ordinal);

    /// <summary>Where modules come from now, and whether the user has to choose that first.</summary>
    public ModuleSourceState Modules => modules?.Invoke() ?? new(ModuleSource.Gallery);

    /// <summary>The goal as a fix for a capability.</summary>
    /// <param name="folder">Where to create the folder for lab sources: "D:\LabSources".</param>
    public CapabilityFix FixFor(SetupGoal goal, string? folder = null) => new()
    {
        Id = $"setup.{goal.Id}",
        Title = goal.Title,
        Description = goal.Summary,
        BuildPlanAsync = cancellationToken => BuildPlanAsync(goal, folder, cancellationToken),
    };

    /// <summary>A newer version of AutomatedLab as a fix for its capability.</summary>
    /// <param name="from">The version that is installed.</param>
    public CapabilityFix FixForUpdate(string from, string to) => new()
    {
        Id = $"setup.{InstallAutomatedLab.Id}-update",
        Title = "Update AutomatedLab",
        Description = $"Installs version {to} beside {from}.",
        BuildPlanAsync = cancellationToken => BuildUpdateAsync(from, to, cancellationToken),
    };

    /// <summary>Looks at what is already there and plans the rest.</summary>
    public Task<ChangePlan> BuildPlanAsync(SetupGoal goal, string? folder = null, CancellationToken cancellationToken = default) =>
        PlanAsync(goal, new SetupPayload { Folder = folder }, cancellationToken);

    /// <summary>Plans a newer version of AutomatedLab.</summary>
    /// <param name="from">The version that is installed. It stays.</param>
    public Task<ChangePlan> BuildUpdateAsync(string from, string to, CancellationToken cancellationToken = default) => PlanAsync(
        InstallAutomatedLab with
        {
            Title = $"Update AutomatedLab to {to}",
            Summary = $"Installs version {to} beside {from}, for all users of this computer. No other job can run at the same time.",
            RunsAlone = true,
        },
        new SetupPayload { Version = to }, cancellationToken);

    private async Task<ChangePlan> PlanAsync(SetupGoal goal, SetupPayload wanted, CancellationToken cancellationToken)
    {
        var source = goal.Items.Any(i => i.Needs.Count > 0) ? Modules : null;
        wanted = wanted with { Source = source?.Source };

        var blockers = new List<string>();
        var needsFolder = goal.Items.Contains(LabSources) && wanted.Folder is null;
        if (needsFolder) blockers.Add("No drive has enough room for ISOs. Free 40 GB, or choose a folder in Settings, under Lab folders.");
        if (source?.WhyChoose is { } why) blockers.Add($"{why} Choose in Settings where Lab Manager gets modules.");

        var steps = new List<ChangeStep>();
        foreach (var item in needsFolder ? [] : goal.Items)
        {
            var resource = new PlanResource(item.Kind, item.Name, Location: "This computer");
            var check = await CheckAsync(item, PlanJson.ToElement(wanted), cancellationToken);
            if (check.State == StepCheckState.Applied)
            {
                steps.Add(ChangeStep.Unchanged(item.Id, resource, $"{item.Name} is already there"));
                continue;
            }

            // No source is asked before the user has chosen one.
            if (item.Needs.Count > 0 && source!.WhyChoose is null)
                wanted = wanted with { Packages = await _installer.FindAsync(source.Source, NeedsOf(item, wanted.Version), cancellationToken) };

            steps.Add(new ChangeStep
            {
                Id = item.Id,
                Action = ChangeAction.Create,
                Resource = resource,
                Title = item.Title,
                Changes = [.. ChangesOf(item, wanted)],
                IsDestructive = false,
                IsReversible = true,
                ReversalNote = item.ReversalNote,
                ExpectedDuration = item.Expected,
            });
        }

        return new ChangePlan
        {
            Id = Guid.NewGuid(),
            Kind = PlanKind,
            Areas = [goal.Area],
            Scope = Scope,
            Title = goal.Title,
            Summary = goal.Summary,
            Steps = steps,
            Warnings = source is null ? goal.Warnings
                : [$"This downloads software from {source.Source.Address} and runs it with administrator rights.", .. goal.Warnings],
            Blockers = blockers,
            RunsAlone = goal.RunsAlone,
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = PlanJson.ToElement(wanted),
        };
    }

    /// <summary>An update names the version that the user has read about.</summary>
    private static IReadOnlyList<ModuleNeed> NeedsOf(SetupItem item, string? version) =>
        item == AutomatedLab && version is not null ? [new ModuleNeed("AutomatedLab", VersionRange.Exactly(version))] : item.Needs;

    private IEnumerable<PropertyChange> ChangesOf(SetupItem item, SetupPayload wanted)
    {
        if (item == LabSources) yield return new PropertyChange("Folder", null, wanted.Folder);
        foreach (var change in item.Changes) yield return change;
        if (item.Needs.Count == 0) yield break;

        // What was asked for comes before what it brings along.
        yield return new PropertyChange("From", null, wanted.Source!.Address);
        foreach (var package in (wanted.Packages ?? []).OrderBy(p => !item.Needs.Any(n => n.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))).ThenBy(p => p.Name))
            yield return new PropertyChange(package.Name, _installer.FindInstalled(package.Name), package.Version);
    }

    /// <summary>Reads what the plan carries, and refuses what no plan of this class has in it.</summary>
    private static SetupPayload Read(JsonElement payload)
    {
        var wanted = PlanJson.FromElement<SetupPayload>(payload);
        if (wanted.Folder is { } folder && LabFolderFinder.FindProblem(folder) is { } problem) throw new InvalidOperationException(problem);
        if (wanted.Version is { } version && ModuleVersions.Parse(version) is null) throw new InvalidOperationException($"'{version}' is not a version.");
        if (wanted.Source is { } source && ModuleSource.From(source.Name, source.Address) != source)
            throw new InvalidOperationException($"Modules cannot come from {source}.");
        return wanted;
    }

    internal async Task<StepCheck> CheckAsync(SetupItem item, JsonElement payload, CancellationToken cancellationToken)
    {
        var wanted = Read(payload);
        if (item == LabSources) return Directory.Exists(wanted.Folder) ? StepCheck.Applied(wanted.Folder) : StepCheck.NotApplied($"{wanted.Folder} is not there.");
        if (item.Needs.Count > 0)
        {
            var missing = wanted.Packages is { } packages ? packages.Where(p => !_installer.IsInstalled(p)).Select(p => p.Name)
                : NeedsOf(item, null).Where(n => !_installer.IsInstalled(n)
                    || (wanted.Version is { } version && ModuleVersions.IsNewer(_installer.FindInstalled(n.Name), version))).Select(n => n.Name);
            var names = string.Join(", ", missing);
            return names.Length == 0 ? StepCheck.Applied("Installed.") : StepCheck.NotApplied($"Not installed: {names}.");
        }

        var result = await RunAsync(item, item.CheckScript, payload, TimeSpan.FromMinutes(3), cancellationToken);
        var found = result.GetData<CheckResult>() ?? throw new InvalidOperationException($"The check of {item.Name} returned nothing.");
        return found.Applied ? StepCheck.Applied(found.Detail) : StepCheck.NotApplied(found.Detail);
    }

    /// <summary>The address that something is downloaded from, or null.</summary>
    internal static string? AddressOf(SetupItem item, SetupPayload wanted) =>
        item == LabSources ? LabSourcesFolder.Address : item.Needs.Count > 0 ? wanted.Source?.Address : null;

    /// <param name="onProgress">Gets a text and how much is done, from 0 to 1.</param>
    internal Task ApplyAsync(SetupItem item, JsonElement payload, Action<string, double?> onProgress, CancellationToken cancellationToken)
    {
        var wanted = Read(payload);
        if (item == LabSources)
        {
            if (new FolderTree(LabFolderKind.Sources).FindProblemAbove(wanted.Folder!) is { } above)
                throw new InvalidOperationException($"'{wanted.Folder}' cannot be protected: {above}");
            return LabSourcesFolder.CreateAsync(_installer, new FolderTree(LabFolderKind.Sources), wanted.Folder!, onProgress, cancellationToken);
        }
        if (item.Needs.Count > 0)
            return _installer.InstallAsync(wanted.Packages ?? throw new InvalidOperationException("The plan does not say which modules to install."), onProgress, cancellationToken);
        if (item.ApplyScript.Contains(ImportAutomatedLab, StringComparison.Ordinal)) (labStore ?? LabStoreFolder.OfThisComputer).Prepare();

        return RunAsync(item, item.ApplyScript, payload, TimeSpan.FromMinutes(60), cancellationToken);
    }

    internal static SetupItem Find(string id) =>
        Items.TryGetValue(id, out var item) ? item : throw new InvalidOperationException($"This version cannot set up '{id}'.");

    private async Task<HyperVOperationResult> RunAsync(SetupItem item, string script, JsonElement payload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var output = await runner.RunAsync(new HyperVInvocation(item.Id, HyperVScripts.ComposeWithoutHyperV(script), payload.GetRawText(), timeout), cancellationToken);
        var result = HyperVOperationResult.FromOutput(item.Id, output);
        if (result.Success) return result;

        var error = $"{item.Name}: {result.Error}";
        throw output.TimedOut || output.StdOut.Contains(HyperVScripts.ResultMarker, StringComparison.Ordinal) ? new InvalidOperationException(error) : new EndedEarlyException(error);
    }

    /// <summary>PowerShell ended before its script did, so the script reports nothing.</summary>
    internal sealed class EndedEarlyException(string message) : InvalidOperationException(message);

    private sealed record CheckResult(bool Applied, string Detail = "");

    private static string FeatureCheck(string names) => $$"""
        $missing = @({{names}} | Where-Object { "$((Get-WindowsOptionalFeature -Online -FeatureName $_).State)" -notin 'Enabled', 'EnablePending' })
        $global:LmResult = @{ applied = ($missing.Count -eq 0); detail = $(if ($missing.Count) { "Off: $($missing -join ', ')." } else { 'On.' }) }
        """;

    private static string FeatureApply(string names) =>
        $"Enable-WindowsOptionalFeature -Online -FeatureName {names} -All -NoRestart";
}

/// <summary>Applies setup plans, one item after the other, in the process of the plan job.</summary>
/// <param name="installer">Another one only for tests.</param>
/// <param name="labStore">Another one only in tests.</param>
public sealed class HostSetupExecutor(IHyperVProcessRunner runner, ModuleInstaller? installer = null, LabStoreFolder? labStore = null) : IPlanExecutor
{
    private readonly HostSetup _setup = new(runner, installer: installer, labStore: labStore);

    /// <summary>Between two attempts.</summary>
    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken) =>
        _setup.CheckAsync(HostSetup.Find(step.Id), PayloadOf(context), cancellationToken);

    public async Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
    {
        var item = HostSetup.Find(step.Id);
        if (HostSetup.AddressOf(item, context.GetPayload<SetupPayload>()) is { } address) context.Log($"{item.Name} comes from {address}.");

        context.ReportProgress($"{step.Title}. This can take some minutes.");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _setup.ApplyAsync(item, PayloadOf(context), context.ReportProgress, cancellationToken);
                return;
            }
            catch (HostSetup.EndedEarlyException ex) when (attempt < item.Attempts)
            {
                context.Log($"This is tried again. {ex.Message}", PlanLogLevel.Warning);
                await Task.Delay(Pause, cancellationToken);
            }
        }
    }

    private static JsonElement PayloadOf(PlanContext context) =>
        context.Plan.Payload ?? throw new InvalidOperationException("The setup plan has no payload.");
}
