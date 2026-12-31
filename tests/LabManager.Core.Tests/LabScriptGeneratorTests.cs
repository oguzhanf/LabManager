using LabManager.Core.Builder;

namespace LabManager.Core.Tests;

public class LabScriptGeneratorTests
{
    private static LabDraft SimpleDraft()
    {
        var draft = new LabDraft { Name = "demo" };
        draft.AddNetwork("demo-net", "192.168.90.0/24");
        draft.Domains.Add("contoso.com");
        var dc = draft.AddMachine("Windows Server 2019 Datacenter (Desktop Experience)", "RootDC");
        dc.DomainName = "contoso.com";
        return draft;
    }

    [Fact]
    public void Generates_the_AutomatedLab_calls_with_known_parameters()
    {
        var script = LabScriptGenerator.Generate(SimpleDraft());

        Assert.Contains("New-LabDefinition -Name 'demo' -DefaultVirtualizationEngine HyperV -ReferenceDiskSizeInGB 50", script);
        Assert.Contains("Add-LabVirtualNetworkDefinition -Name 'demo-net' -AddressSpace '192.168.90.0/24' -HyperVProperties @{ SwitchType = 'Internal' }", script);
        Assert.Contains("Set-LabInstallationCredential -Username 'Administrator' -Password $LabManagerInstallationPassword", script);
        Assert.Contains("Add-LabDomainDefinition -Name 'contoso.com' -AdminUser 'Administrator' -AdminPassword $LabManagerInstallationPassword", script);
        Assert.Contains("Get-LabMachineRoleDefinition -Role 'RootDC'", script);
        Assert.Contains("New-LabNetworkAdapterDefinition -VirtualSwitch 'demo-net'", script);
        Assert.Contains("Add-LabMachineDefinition @machine", script);
        Assert.Contains("Memory          = 2048MB", script);
    }

    [Fact]
    public void Definition_has_no_Install_Lab_and_the_preview_only_mentions_it_in_a_comment()
    {
        var draft = SimpleDraft();

        Assert.DoesNotContain("Install-Lab", LabScriptGenerator.Generate(draft));

        var preview = LabScriptGenerator.GeneratePreview(draft);
        var installLines = preview.Split('\n').Where(l => l.Contains("Install-Lab")).ToList();
        Assert.Single(installLines);
        Assert.StartsWith("#", installLines[0].TrimStart());
    }

    [Fact]
    public void Existing_external_switch_gets_an_AdapterName_so_AutomatedLab_does_not_throw()
    {
        var draft = new LabDraft { Name = "x" };
        draft.AddExistingNetwork("Uplink", DraftSwitchType.External, "Ethernet 2");

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("-HyperVProperties @{ SwitchType = 'External'; AdapterName = 'Ethernet 2' }", script);
        Assert.DoesNotContain("-AddressSpace", script);
    }

    [Fact]
    public void Existing_external_switch_without_a_known_adapter_still_names_one()
    {
        var draft = new LabDraft { Name = "x" };
        draft.AddExistingNetwork("Uplink", DraftSwitchType.External);

        Assert.Contains("AdapterName = 'Ethernet'", LabScriptGenerator.Generate(draft));
    }

    [Theory]
    [InlineData(DraftSwitchType.Internal, "Internal")]
    [InlineData(DraftSwitchType.Private, "Private")]
    public void Existing_internal_and_private_switches_keep_their_type_and_get_no_adapter(DraftSwitchType type, string expected)
    {
        var draft = new LabDraft { Name = "x" };
        draft.AddExistingNetwork("Host switch", type);

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains($"-HyperVProperties @{{ SwitchType = '{expected}' }}", script);
        Assert.DoesNotContain("AdapterName", script);
    }

    [Fact]
    public void Static_dhcp_and_auto_nics_use_the_matching_parameters()
    {
        var draft = SimpleDraft();
        var m = draft.Machines[0];
        m.Nics[0].Addressing = NicAddressing.Static;
        m.Nics[0].Ipv4 = "192.168.90.10/24";
        m.Nics[0].Gateway = "192.168.90.1";
        m.Nics[0].Dns = "192.168.90.10, 8.8.8.8";
        m.Nics.Add(new NicDraft { Network = "demo-net", Addressing = NicAddressing.Dhcp });
        m.Nics.Add(new NicDraft { Network = "demo-net" });

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("-Ipv4Address '192.168.90.10/24' -Ipv4Gateway '192.168.90.1' -Ipv4DNSServers '192.168.90.10', '8.8.8.8'", script);
        Assert.Contains("New-LabNetworkAdapterDefinition -VirtualSwitch 'demo-net' -UseDhcp", script);
        Assert.Contains("New-LabNetworkAdapterDefinition -VirtualSwitch 'demo-net'" + Environment.NewLine, script);
    }

    [Fact]
    public void Role_properties_are_emitted_and_secret_properties_are_dropped()
    {
        var draft = SimpleDraft();
        var role = draft.Machines[0].Roles[0];
        role.Properties["NetBIOSDomainName"] = "CONTOSO";
        role.Properties["DsrmPassword"] = "hunter2hunter2";

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("-Properties @{ 'NetBIOSDomainName' = 'CONTOSO' }", script);
        Assert.DoesNotContain("hunter2", script);
        Assert.DoesNotContain("DsrmPassword", script);
    }

    [Fact]
    public void Several_roles_on_one_machine_each_get_a_role_definition()
    {
        var draft = SimpleDraft();
        draft.AddRole(draft.Machines[0], "CaRoot");
        draft.AddRole(draft.Machines[0], "DHCP");

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("Get-LabMachineRoleDefinition -Role 'RootDC'", script);
        Assert.Contains("Get-LabMachineRoleDefinition -Role 'CaRoot'", script);
        Assert.Contains("Get-LabMachineRoleDefinition -Role 'DHCP'", script);
    }

    [Fact]
    public void Dynamic_memory_and_data_disk_are_emitted()
    {
        var draft = SimpleDraft();
        var m = draft.Machines[0];
        m.DynamicMemory = true;
        m.MinMemoryMb = 1024;
        m.MaxMemoryMb = 4096;
        m.DiskGb = 100;

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("MinMemory       = 1024MB", script);
        Assert.Contains("MaxMemory       = 4096MB", script);
        Assert.Contains($"Add-LabDiskDefinition -Name '{m.Name}-D1' -DiskSizeInGb 100", script);
        Assert.Contains($"DiskName        = '{m.Name}-D1'", script);
    }

    [Fact]
    public void Numbers_use_the_invariant_culture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
            var draft = SimpleDraft();
            draft.Machines[0].MemoryMb = 4096;
            Assert.Contains("Memory          = 4096MB", LabScriptGenerator.Generate(draft));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("it's")]
    [InlineData("a'; Remove-Item C:\\ -Recurse; '")]
    [InlineData("x$(Get-Date)`n")]
    [InlineData("curly\u2019quote\u2018s")]
    public void Hostile_values_stay_inside_a_single_quoted_literal(string hostile)
    {
        var quoted = PowerShellText.Quote(hostile);

        // Walk the literal the way PowerShell does: a quote char ends the string only when
        // it is not immediately followed by another quote char.
        static bool IsQuote(char c) => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';
        Assert.True(IsQuote(quoted[0]) && IsQuote(quoted[^1]));

        var i = 1;
        while (i < quoted.Length - 1)
        {
            if (IsQuote(quoted[i]))
            {
                Assert.True(IsQuote(quoted[i + 1]), $"unescaped quote at {i} in {quoted}");
                i += 2;
            }
            else i++;
        }

        Assert.Equal(quoted.Length - 1, i);
    }

    [Fact]
    public void Hostile_names_in_a_full_script_never_break_out()
    {
        var draft = SimpleDraft();
        draft.Name = "x'; Remove-Item C:\\ #";
        draft.AdminUser = "a'b";
        draft.Machines[0].Name = "m'$(1)";
        draft.Machines[0].Roles[0].Properties["k'ey"] = "v'al; calc.exe";

        var script = LabScriptGenerator.Generate(draft);

        Assert.Contains("New-LabDefinition -Name 'x''; Remove-Item C:\\ #'", script);
        Assert.Contains("-Username 'a''b'", script);
        Assert.Contains("Name            = 'm''$(1)'", script);
        Assert.Contains("'k''ey' = 'v''al; calc.exe'", script);
    }

    [Theory]
    [InlineData("line1\nline2")]
    [InlineData("a\rb")]
    [InlineData("nul\0")]
    public void Control_characters_are_refused_rather_than_emitted(string value)
    {
        var draft = SimpleDraft();
        draft.Name = value;

        Assert.Throws<ArgumentException>(() => LabScriptGenerator.Generate(draft));
    }

    [Fact]
    public void No_user_text_appears_in_comments()
    {
        var draft = SimpleDraft();
        draft.Name = "evil";
        draft.Machines[0].Name = "dc01";

        foreach (var line in LabScriptGenerator.GeneratePreview(draft).Split('\n').Where(l => l.TrimStart().StartsWith('#')))
        {
            Assert.DoesNotContain("evil", line);
            Assert.DoesNotContain("dc01", line);
        }
    }

    [Fact]
    public void Script_never_contains_a_literal_password()
    {
        var script = LabScriptGenerator.Generate(SimpleDraft());

        Assert.Contains("$LabManagerInstallationPassword", script);
        Assert.DoesNotContain("ConvertTo-SecureString", script);
        Assert.DoesNotContain("-AsPlainText", script);
    }

    /// <summary>Without a folder, AutomatedLab measures every drive with a program from LabSources.</summary>
    [Fact]
    public void VmPath_is_the_folder_of_the_draft_or_else_the_one_of_the_app()
    {
        var draft = SimpleDraft();
        Assert.Contains("-VmPath 'E:\\AutomatedLab-VMs'", LabScriptGenerator.Generate(draft, "E:\\AutomatedLab-VMs"));
        Assert.Contains("-VmPath 'E:\\AutomatedLab-VMs'", LabScriptGenerator.GeneratePreview(draft, "E:\\AutomatedLab-VMs"));

        draft.VmPath = "D:\\Lab VMs";
        Assert.Contains("-VmPath 'D:\\Lab VMs'", LabScriptGenerator.Generate(draft, "E:\\AutomatedLab-VMs"));
    }
}
