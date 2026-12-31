using System.Text.Json;

namespace LabManager.Automation.Tests;

/// <summary>
/// The jobs of azure.ps1 under Windows PowerShell 5.1, with stand-ins for AutomatedLab and the Az modules. Nothing
/// signs in or reaches Azure.
/// </summary>
public sealed class AzureJobTests : IClassFixture<WorkerFunctions>, IDisposable
{
    private const string Password = "Example \"Passw0rd";

    private readonly WorkerFunctions _worker;
    private readonly string _programData = Path.Combine(Path.GetTempPath(), "azjob-" + Guid.NewGuid().ToString("N"));

    public AzureJobTests(WorkerFunctions worker)
    {
        _worker = worker;
        Directory.CreateDirectory(_programData);
    }

    public void Dispose() => Directory.Delete(_programData, recursive: true);

    private string LabFolder => Path.Combine(_programData, "AutomatedLab", "Labs", "azlab1");

    /// <summary>What the definition script of a lab does, for the machines of a request.</summary>
    private const string Define = """
        $deploy = @{
            installationPassword = 'Example "Passw0rd'
            script = @"
        New-LabDefinition -Name 'azlab1' -DefaultVirtualizationEngine Azure
        Add-LabAzureSubscription -SubscriptionId '22222222-2222-2222-2222-222222222222' -DefaultLocationName 'westeurope' -DefaultResourceGroupName 'azlab1'
        Add-LabMachineDefinition -Name 'azlab1-DC1' -Size 'Standard_D2s_v5' -Role 'RootDC'
        "@
        }

        """;

    /// <summary>A lab that is in Azure already: its network has a subnet somebody added, and its machine is named DC1.</summary>
    private const string Deployed = """
        Add-Group azlab1 @{ AutomatedLab = 'azlab1'; 'lab-manager-lab' = '44444444-4444-4444-4444-444444444444' }
        Add-Resource azlab1 'Microsoft.Network/networkSecurityGroups' 'nsg' @{}
        Add-Resource azlab1 'Microsoft.Network/virtualNetworks' 'azlab1' @{ subnets = @(@{ name = 'servers' }, @{ name = 'GatewaySubnet'; properties = @{} }) }
        Add-Resource azlab1 'Microsoft.Network/publicIPAddresses' 'lbip0' @{ ipAddress = '198.51.100.20' }
        Add-Resource azlab1 'Microsoft.Network/loadBalancers' 'lb0' @{ inboundNatRules = @(@{ name = 'azlab1-dc1rdpin' }, @{ name = 'azlab1-dc1winrmin' }) }
        Add-Resource azlab1 'Microsoft.Network/networkInterfaces' 'azlab1-DC1nic0' @{}
        Add-Resource azlab1 'Microsoft.Compute/virtualMachines' 'azlab1-DC1' @{}
        Add-LabMachineDefinition -Name 'azlab1-DC1' -Size 'Standard_D2s_v5' -Role 'RootDC'
        $null = New-Item -ItemType Directory -Force "$env:ProgramData\AutomatedLab\Labs\azlab1"
        Set-Content "$env:ProgramData\AutomatedLab\Labs\azlab1\Lab.xml" '<Lab />'

        """;

    private async Task<Outcome> RunAsync(string script)
    {
        var standIns = Path.Combine(AppContext.BaseDirectory, "StandIns", "FakeAutomatedLab.ps1").Replace("'", "''");
        return new(await _worker.RunAsync(_programData, $"""
            . '{standIns}'
            {script}
            Show-Calls
            """));
    }

    private sealed record Outcome(string[] Lines)
    {
        public string[] Calls { get; } = [.. Lines.Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).Select(l => l[5..])];

        public string End { get; } = Lines.LastOrDefault(l => l.StartsWith("DONE ", StringComparison.Ordinal) || l.StartsWith("FAILED ", StringComparison.Ordinal)) ?? "";

        /// <summary>What a test wrote itself.</summary>
        public JsonElement Shown { get; } = Lines.FirstOrDefault(l => l.StartsWith("SHOW ", StringComparison.Ordinal)) is { } line
            ? JsonDocument.Parse(line[5..]).RootElement : default;

        public void Failed(string because)
        {
            Assert.StartsWith("FAILED ", End);
            Assert.Contains(because, End);
        }

        public void CreatedNothing() => Assert.DoesNotContain(Calls, c => c.StartsWith("deploy", StringComparison.Ordinal) || c.StartsWith("Install-Lab", StringComparison.Ordinal));
    }

    private const string ShowTemplate = """

        [Console]::WriteLine("SHOW $(ConvertTo-Json @{ template = $global:Sent; parameters = @($global:SentParameters.Keys) } -Depth 30 -Compress)")
        """;

    private static Dictionary<string, JsonElement> Resources(Outcome outcome) =>
        outcome.Shown.GetProperty("template").GetProperty("resources").EnumerateArray().ToDictionary(r => $"{r.GetProperty("type").GetString()}/{r.GetProperty("name").GetString()}");

    [Fact]
    public async Task ADeployment_DefinesCreatesAndInstallsTheReviewedLab()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Define + """
            Invoke-Job 'DeployAzureLab' (New-Request -More $deploy)
            """ + ShowTemplate);

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Equal(
        [
            "New-LabDefinition azlab1", "1 images for the definition", "Export-LabDefinition", "deploy 6 resources to azlab1", "New-LabVM went on for azlab1-DC1",
            "Install-Lab AdTrusts, DHCP, Domains, Routing", "Install-Lab StartRemainingMachines", "Install-Lab PostInstallations",
            "Install-Lab InstallSshKnownHosts", "Install-Lab PostDeploymentTests", // and no certificate of a machine becomes a trusted root here
            "PUT /resourceGroups/azlab1/providers/Microsoft.DevTestLab/schedules/shutdown-computevm-azlab1-DC1",
        ], outcome.Calls.SkipWhile(c => c != "PUT /resourceGroups/azlab1").Skip(1).Where(c => !c.StartsWith("connect", StringComparison.Ordinal)));

        // Before that: nothing of the sign-in is kept, nothing asks, and the group carries the proof of whose it is.
        var signIn = Array.IndexOf(outcome.Calls, "autosave off for Process");
        Assert.All(outcome.Calls[..signIn], c => Assert.StartsWith("setting ", c));
        Assert.Equal("connect admin@contoso.com for Process", outcome.Calls[signIn + 1]);
        Assert.Contains("setting DoNotPrompt = True", outcome.Calls);
        Assert.Contains("setting OverridePowerPlan = False", outcome.Calls); // this computer keeps its power plan

        var machine = Resources(outcome)["Microsoft.Compute/virtualMachines/azlab1-DC1"].GetProperty("properties");
        var image = machine.GetProperty("storageProfile").GetProperty("imageReference");
        Assert.Equal("2025-datacenter-core-g2 26100.1", $"{image.GetProperty("sku")} {image.GetProperty("version")}");
        Assert.Equal("Standard_D2s_v5", machine.GetProperty("hardwareProfile").GetProperty("vmSize").GetString());
        Assert.Equal("[parameters('adminPassword1')]", machine.GetProperty("osProfile").GetProperty("adminPassword").GetString());
        Assert.Equal("secureString", outcome.Shown.GetProperty("template").GetProperty("parameters").GetProperty("adminPassword1").GetProperty("type").GetString());
        Assert.Equal("adminPassword1", outcome.Shown.GetProperty("parameters")[0].GetString());
    }

    [Fact]
    public async Task ThePasswordAndTheToken_AppearInNoRecord_AndInNoFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Define + """
            $global:Fail['domain error'] = 'Logon with Example "Passw0rd and the-access-token failed'
            Invoke-Job 'DeployAzureLab' (New-Request -More $deploy)
            """);

        outcome.Failed("Logon with (hidden) and (hidden) failed");
        Assert.All(outcome.Lines, line => Assert.DoesNotContain("Passw0rd", line));
        Assert.All(outcome.Lines, line => Assert.DoesNotContain("the-access-token", line));

        var files = Directory.GetFiles(_programData, "*", SearchOption.AllDirectories);
        Assert.Contains(files, f => Path.GetFileName(f) == "armtemplate.json");
        Assert.All(files, file => Assert.DoesNotContain("Passw0rd", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("$global:Fail['extra'] = $true", "'surprise' (Microsoft.Storage/storageAccounts), which was not in the review")]
    [InlineData("$deploy.allowedAddresses = @()", "does not say which addresses may reach the machines")]
    [InlineData("$deploy.allowedAddresses = @('203.0.113.10', '0.0.0.0/0')", "'0.0.0.0/0' is too much")]
    [InlineData("$deploy.allowedAddresses = @('*')", "'*' is too much")]
    [InlineData("$deploy.script = $deploy.script.Replace('azlab1-DC1', 'azlab1-DC9')", "did not define every machine")]
    [InlineData("$deploy.script += \"`nAdd-LabMachineDefinition -Name 'local1' -HostType HyperV\"", "places 'local1' on HyperV")]
    [InlineData("$global:Fail['remoting'] = $true", "PowerShell remoting to lab machines is not set up")]
    [InlineData("Add-Group azlab1 @{ AutomatedLab = 'azlab1' }", "does not belong to this lab")]
    [InlineData("$deploy.subscriptionId = '33333333-3333-3333-3333-333333333333'", "does not reach the subscription")]
    public async Task WhatWasNotReviewed_IsNotCreated(string change, string because)
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync($"{Define}{change}\nInvoke-Job 'DeployAzureLab' (New-Request -More $deploy)");

        outcome.Failed(because);
        outcome.CreatedNothing();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)] // Here AutomatedLab itself would let everyone in.
    public async Task OnlyConfirmedAddresses_ReachTheMachines_WhateverAutomatedLabPutsIn(int machines)
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync($$"""
            {{Define}}
            $names = @('azlab1-DC1', 'azlab1-WEB1')[0..{{machines - 1}}]
            if ({{machines}} -eq 2) { $deploy.script += "`nAdd-LabMachineDefinition -Name 'azlab1-WEB1' -Size 'Standard_D2s_v5'" }
            $deploy.allowedAddresses = @('203.0.113.10', '203.0.113.64/28', '203.0.113.10')
            Invoke-Job 'DeployAzureLab' (New-Request -Machines $names -More $deploy)
            """ + ShowTemplate);

        Assert.StartsWith("DONE ", outcome.End);
        var rule = Resources(outcome)["Microsoft.Network/networkSecurityGroups/nsg"].GetProperty("properties").GetProperty("securityRules")[0].GetProperty("properties");
        Assert.Equal(["203.0.113.10", "203.0.113.64/28"], rule.GetProperty("sourceAddressPrefixes").EnumerateArray().Select(a => a.GetString()));
        Assert.False(rule.TryGetProperty("sourceAddressPrefix", out _));
    }

    [Fact]
    public async Task ADefinitionThatFails_LeavesNoEmptyGroup_AndSaysWhy()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Define + """
            $global:Fail['subscription'] = 'The region is not known.'
            Invoke-Job 'DeployAzureLab' (New-Request -More $deploy)
            [Console]::WriteLine("SHOW $($global:Azure.Count)")
            """);

        outcome.Failed("The region is not known.");
        Assert.Equal("delete group azlab1", outcome.Calls[^1]);
        Assert.Equal(0, outcome.Shown.GetInt32());
    }

    [Fact]
    public async Task AnErrorThatDoesNoHarm_DoesNotStopTheJob_ButItIsReported()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Define + """
            $global:Fail['harmless'] = 'A provider is registered later.'
            Invoke-Job 'DeployAzureLab' (New-Request -More $deploy)
            """);

        outcome.Failed("The job went through, but these stages reported errors, so check their machines. Defining the lab: A provider is registered later.");
        Assert.Contains("Install-Lab PostDeploymentTests", outcome.Calls);
        Assert.Contains(outcome.Calls, c => c.Contains("shutdown-computevm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeploymentThatAzureRefuses_StopsBeforeTheRoles_AndTheDefinitionStays()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Define + """
            $global:Fail['deployment'] = 'SkuNotAvailable'
            Invoke-Job 'DeployAzureLab' (New-Request -More $deploy)
            """);

        Assert.Equal("FAILED SkuNotAvailable", outcome.End);
        Assert.DoesNotContain(outcome.Calls, c => c.StartsWith("Install-Lab", StringComparison.Ordinal) || c.StartsWith("delete", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(LabFolder, "Lab.xml")));
    }

    [Fact]
    public async Task AddingAMachine_SendsOnlyWhatIsNew_AndLeavesTheNetworkAlone()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            Invoke-Job 'ModifyAzureLab' (New-Request -Machines 'azlab1-WEB1' -More @{ addScript = "Add-LabMachineDefinition -Name 'azlab1-WEB1' -Size 'Standard_D2s_v5' -Role 'WebServer'" })
            """ + ShowTemplate);

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Contains("Install-Lab WebServers", outcome.Calls);

        var resources = Resources(outcome);
        Assert.Equal(
        [
            "Microsoft.Network/loadBalancers/inboundNatRules/lb0/azlab1-web1rdpin", "Microsoft.Network/loadBalancers/inboundNatRules/lb0/azlab1-web1winrmin",
            "Microsoft.Network/networkInterfaces/azlab1-WEB1nic0", "Microsoft.Compute/virtualMachines/azlab1-WEB1",
        ], resources.Keys);

        // The rules come one after the other, the adapter after both, and nothing refers to what is not in the template.
        string[] After(string key) => [.. resources[key].GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()!)];
        const string First = "[resourceId('Microsoft.Network/loadBalancers/inboundNatRules', 'lb0', 'azlab1-web1rdpin')]";
        Assert.Empty(After("Microsoft.Network/loadBalancers/inboundNatRules/lb0/azlab1-web1rdpin"));
        Assert.Equal([First], After("Microsoft.Network/loadBalancers/inboundNatRules/lb0/azlab1-web1winrmin"));
        Assert.Equal([First, First.Replace("rdpin", "winrmin")], After("Microsoft.Network/networkInterfaces/azlab1-WEB1nic0"));
        Assert.Equal(["[resourceId('Microsoft.Network/networkInterfaces', 'azlab1-WEB1nic0')]"], After("Microsoft.Compute/virtualMachines/azlab1-WEB1"));

        Assert.Contains("Start-LabVM azlab1-WEB1", outcome.Calls);
        Assert.DoesNotContain(outcome.Calls, c => c.Contains("virtualNetworks", StringComparison.Ordinal) || c.Contains("Domains", StringComparison.Ordinal));
        Assert.Single(Directory.GetDirectories(Path.Combine(_programData, "LabManager", "LabBackups")));
    }

    [Fact]
    public async Task AMachineThatSomebodyDeleted_IsNotCreatedAgain_WhenAnotherOneIsAdded()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            Add-LabMachineDefinition -Name 'azlab1-OLD1' -Size 'Standard_D2s_v5'
            Invoke-Job 'ModifyAzureLab' (New-Request -Machines 'azlab1-WEB1' -More @{ addScript = "Add-LabMachineDefinition -Name 'azlab1-WEB1' -Size 'Standard_D2s_v5'" })
            """ + ShowTemplate);

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Equal(4, Resources(outcome).Count);
        Assert.DoesNotContain(Resources(outcome).Keys, k => k.Contains("OLD1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AScriptThatAddsSomethingElse_ChangesNothing()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            Invoke-Job 'ModifyAzureLab' (New-Request -Machines 'azlab1-WEB1' -More @{ addScript = "Add-LabMachineDefinition -Name 'azlab1-WEB2' -Size 'Standard_D2s_v5'" })
            """);

        outcome.Failed("The review says that azlab1-WEB1 is added, and azlab1-WEB2 was defined");
        outcome.CreatedNothing();
        Assert.DoesNotContain("Export-LabDefinition", outcome.Calls);
    }

    [Fact]
    public async Task FinishingALab_CreatesWhatFailedAgain_ButNeverANetwork()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            foreach ($end in 'virtualnetworks/azlab1', 'virtualmachines/azlab1-dc1') { ($global:Azure.Values | Where-Object { $_.id.ToLower().EndsWith($end) }).provisioningState = 'Failed' }
            Invoke-Job 'InstallAzureLab' (New-Request -More @{ phases = @('Domains') })
            """ + ShowTemplate);

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Equal(["Microsoft.Compute/virtualMachines/azlab1-DC1"], Resources(outcome).Keys);
        Assert.Equal(["Install-Lab AdTrusts, DHCP, Domains, Routing"], outcome.Calls.Where(c => c.StartsWith("Install-Lab", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RolesThatNeedMedia_FindThemInTheStorageOfTheSubscription()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            Invoke-Job 'InstallAzureLab' (New-Request -More @{ phases = @('Domains'); media = @([pscustomobject]@{ role = 'SharePoint2019'; path = 'D:\LabSources\ISOs\sharepoint.iso'; sizeBytes = 5000 }) })
            [Console]::WriteLine("SHOW $(ConvertTo-Json @(Get-Lab).Sources.ISOs[0] -Compress)")
            """);

        Assert.Contains("upload sharepoint.iso", outcome.Calls);
        Assert.Equal(@"\\automatedlabsourcesabcde.file.core.windows.net\labsources\ISOs\sharepoint.iso", outcome.Shown.GetProperty("Path").GetString());
        Assert.Equal("SharePoint2019", outcome.Shown.GetProperty("Name").GetString());
    }

    [Fact]
    public async Task MachinesThatThisComputerCannotReach_AreNamedWithWhatToCheck()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            $global:Fail['unreachable'] = $true
            Start-AzureJob -Parameters (New-Request)
            $null = Import-Lab -Name azlab1
            try { Assert-MachinesReachable -Seconds 0 } catch { [Console]::WriteLine("FAILED $_") }
            """);

        outcome.Failed("This computer cannot reach the new machines at 198.51.100.20. The review let in 203.0.113.10.");
    }

    // ---- guards ----

    [Fact]
    public async Task SettingDnsServers_KeepsSubnetsNobodyMentioned_AndServersSomebodyChose()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + """
            Add-Resource other 'Microsoft.Network/virtualNetworks' 'azlab1' @{}
            Start-AzureJob -Parameters (New-Request)
            # The way AutomatedLab does it, from inside its module.
            $set = { $n = Get-AzVirtualNetwork -Name azlab1; $n.DhcpOptions.DnsServers = '192.168.90.10'; $n | Set-AzVirtualNetwork; @($n).Count }
            $found = & (Get-Module AutomatedLabCore) $set | Select-Object -Last 1
            $first = $global:LastPut; $global:LastPut = $null
            $null = & (Get-Module AutomatedLabCore) $set
            [Console]::WriteLine("SHOW $(ConvertTo-Json @{ found = $found; first = $first; second = $global:LastPut } -Compress)")
            """);

        var body = JsonDocument.Parse(outcome.Shown.GetProperty("first").GetString()!).RootElement.GetProperty("properties");
        Assert.Equal(1, outcome.Shown.GetProperty("found").GetInt32());
        Assert.Equal("192.168.90.10", body.GetProperty("dhcpOptions").GetProperty("dnsServers")[0].GetString());
        Assert.False(body.TryGetProperty("subnets", out _));
        Assert.Equal(JsonValueKind.Null, outcome.Shown.GetProperty("second").ValueKind);
    }

    [Fact]
    public async Task ThisHost_IsOutOfReachOfTheJob()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync("""
            Set-AzureGuards
            & (Get-Module AutomatedLabCore) { foreach ($c in 'Get-VM', 'Get-VMSwitch', 'Remove-VMSwitch', 'New-VM', 'Remove-VM') { try { Note "$c gave $(@(& $c).Count)" } catch { Note "$c was refused: $_" } } }
            """);

        const string Refused = "was refused: This job works in Azure and does not change this computer.";
        Assert.Equal(["Get-VM gave 0", "Get-VMSwitch gave 0", $"Remove-VMSwitch {Refused}", $"New-VM {Refused}", $"Remove-VM {Refused}"], outcome.Calls);
    }

    // ---- removal ----

    private const string Removal = """
        $request = New-Request -More @{ groups = @('azlab1'); resources = @($global:Azure.Values | Where-Object { $_.id -like '*/providers/*' } | ForEach-Object { $_.id }) }

        """;

    [Fact]
    public async Task RemovingALab_DeletesItsGroupAndItsDefinition_AndNothingOfThisHost()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + Removal + "Invoke-Job 'RemoveAzureLab' $request");

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Equal(["delete group azlab1", "Remove-Lab deleted the definition"], outcome.Calls[^2..]);
        Assert.False(Directory.Exists(LabFolder));
        Assert.Single(Directory.GetDirectories(Path.Combine(_programData, "LabManager", "LabBackups")));
    }

    [Theory]
    [InlineData("Add-Resource azlab1 'Microsoft.Storage/storageAccounts' 'documents' @{}", "'documents' came into the resource group 'azlab1'")]
    [InlineData("$request.groups = @('another')", "would delete the resource group 'azlab1', which was not in the review")]
    [InlineData("($global:Azure.Values | Where-Object { $_.id -like '*/virtualNetworks/*' }).properties.subnets[1].properties.ipConfigurations = @(@{ id = 'gateway' })", "'azlab1' has a gateway. Remove its link on the Hybrid links page first")]
    public async Task WhatCameSinceTheReview_StopsTheRemoval(string change, string because)
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync($"{Deployed}{Removal}{change}\nInvoke-Job 'RemoveAzureLab' $request");

        outcome.Failed(because);
        outcome.Failed("Nothing was deleted");
        Assert.DoesNotContain(outcome.Calls, c => c.StartsWith("delete", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(LabFolder, "Lab.xml")));
    }

    /// <summary>By itself, AutomatedLab takes every group with the name of the lab as a tag, and anybody can have put it there.</summary>
    [Fact]
    public async Task AnotherGroupWithTheTagOfTheLab_Stays()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync(Deployed + Removal + """
            $global:PreparedLab = New-FakeLab azlab1 -Groups @('colleague', 'azlab1' | ForEach-Object { [pscustomobject]@{ ResourceGroupName = $_; Tags = @{ AutomatedLab = 'azlab1' } } })
            Invoke-Job 'RemoveAzureLab' $request
            """);

        Assert.StartsWith("DONE ", outcome.End);
        Assert.Equal(["delete group azlab1"], outcome.Calls.Where(c => c.StartsWith("delete", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AGroupThatCannotBeDeleted_KeepsTheDefinition()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync($"{Deployed}{Removal}$global:Fail['delete'] = 'The group is locked.'\nInvoke-Job 'RemoveAzureLab' $request");

        outcome.Failed("The group is locked.");
        Assert.DoesNotContain("Remove-Lab deleted the definition", outcome.Calls);
        Assert.True(File.Exists(Path.Combine(LabFolder, "Lab.xml")));
    }

    // ---- sign-in ----

    [Theory]
    [InlineData("[Console]::Write('{\"token\":\"a-token-for-' + $args[0] + '\",\"account\":\"' + $args[1] + '\"}')", "a-token-for-11111111-1111-1111-1111-111111111111 45")]
    [InlineData("[Console]::Write('{\"error\":\"The sign-in has expired.\"}')", "The sign-in has expired.")]
    [InlineData("exit 5", "Lab Manager did not give the job a sign-in for Azure.")]
    public async Task TheToken_ComesFromTheApp_ThroughAPipe(string app, string expected)
    {
        if (!OperatingSystem.IsWindows()) return;

        var helper = Path.Combine(_programData, "app helper.ps1");
        File.WriteAllText(helper, app);

        var lines = await _worker.RunAsync(_programData, $$"""
            $script:AzureJob = @{
                tenantId = '11111111-1111-1111-1111-111111111111'
                signIn = @{ fileName = (Get-Process -Id $PID).Path; arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', '{{helper}}') }
            }
            try { $answer = Get-AzureToken; "$($answer.token) $($answer.account)"; "secrets: $($script:Secrets.Count)" } catch { "$_" }
            """);

        Assert.Equal(expected, lines[0]);
        if (lines.Length > 1) Assert.Equal("secrets: 1", lines[1]);
    }

    [Fact]
    public async Task TheToken_IsRenewed_WhileAutomatedLabIsBusy()
    {
        if (!OperatingSystem.IsWindows()) return;

        var outcome = await RunAsync("""
            $script:AzureJob = @{ connected = $false; tenantId = '1'; subscriptionId = '22222222-2222-2222-2222-222222222222'; subscriptionName = 'x' }
            Start-AzureRenewal -Minutes 0.004
            & (Get-Module AutomatedLabCore) { $until = (Get-Date).AddSeconds(20); while ((Get-Date) -lt $until -and @($global:Calls | Where-Object { $_ -like 'connect*' }).Count -lt 3) { Start-Sleep -Milliseconds 50 } }
            """);

        Assert.True(outcome.Calls.Count(c => c.StartsWith("connect", StringComparison.Ordinal)) >= 3, string.Join(Environment.NewLine, outcome.Calls));
    }
}