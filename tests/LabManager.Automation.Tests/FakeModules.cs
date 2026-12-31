namespace LabManager.Automation.Tests;

/// <summary>
/// Small stand-ins for the modules AutomatedLab and PSFramework, in a folder. This PSFramework keeps the rule of the real
/// one: it reads the stored settings when it is loaded, unless its flag says that this has happened. This AutomatedLab reads
/// the samples in LabSources while it loads, and stops when it finds no such folder. It takes no empty folder for machines.
/// </summary>
internal static class FakeModules
{
    /// <summary>
    /// PowerShell that writes them into <c>$folder</c>. <c>Get-UsedSettings</c> then says "stored" or "none". The computer has
    /// LabSources on one of its drives, see <see cref="NoLabSources"/>.
    /// </summary>
    public const string Create = """
        $env:LM_SOURCES_ON_A_DRIVE = $folder
        foreach ($name in 'PSFramework\1.2.3\bin', 'AutomatedLabCore', 'AutomatedLab.Recipe', 'AutomatedLab') { $null = New-Item -ItemType Directory -Force "$folder\$name" }
        $options = New-Object System.CodeDom.Compiler.CompilerParameters
        $options.OutputAssembly = "$folder\PSFramework\1.2.3\bin\PSFramework.dll"
        $null = (New-Object Microsoft.CSharp.CSharpCodeProvider).CompileAssemblyFromSource($options,
            'namespace PSFramework.Configuration { public static class ConfigurationHost { public static bool ImportFromRegistryDone; public static string Used = "none"; } }')
        Set-Content "$folder\PSFramework\1.2.3\PSFramework.psm1" '
            Add-Type -Path "$PSScriptRoot\bin\PSFramework.dll"
            if (-not [PSFramework.Configuration.ConfigurationHost]::ImportFromRegistryDone) {
                [PSFramework.Configuration.ConfigurationHost]::Used = "stored"
                [PSFramework.Configuration.ConfigurationHost]::ImportFromRegistryDone = $true
            }
            $values = @{}
            function Get-UsedSettings { [PSFramework.Configuration.ConfigurationHost]::Used }
            function Set-PSFConfig {
                param($Module, $Name, $Value)
                if ($Name -eq "VmPath" -and -not $Value) { throw "Failed validation: Is an empty string" }
                $values["$Module.$Name"] = $Value
            }
            function Get-PSFConfigValue { param($FullName) $values[$FullName] }'
        Set-Content "$folder\PSFramework\1.2.3\PSFramework.psd1" "@{ ModuleVersion = '1.2.3'; RootModule = 'PSFramework.psm1' }"
        Set-Content "$folder\AutomatedLabCore\AutomatedLabCore.psm1" 'function Get-SettingsOfAJob { Start-Job { Import-Module AutomatedLab; Get-UsedSettings } | Receive-Job -Wait -AutoRemoveJob }'
        Set-Content "$folder\AutomatedLabCore\AutomatedLabCore.psd1" "@{ ModuleVersion = '1.0.0'; RootModule = 'AutomatedLabCore.psm1' }"
        Set-Content "$folder\AutomatedLab.Recipe\AutomatedLab.Recipe.psm1" '
            $sources = Get-PSFConfigValue -FullName AutomatedLab.LabSourcesLocation
            if (-not $sources) { $sources = $env:LM_SOURCES_ON_A_DRIVE }
            $samples = Join-Path -Path $sources -ChildPath SampleScripts'
        Set-Content "$folder\AutomatedLab.Recipe\AutomatedLab.Recipe.psd1" "@{ ModuleVersion = '5.61.0'; RootModule = 'AutomatedLab.Recipe.psm1' }"
        Set-Content "$folder\AutomatedLab\AutomatedLab.psd1" "@{ ModuleVersion = '5.61.0'; RequiredModules = 'AutomatedLabCore', 'PSFramework', 'AutomatedLab.Recipe' }"
        """;

    /// <summary>PowerShell that makes the computer one without LabSources, as every new one is.</summary>
    public const string NoLabSources = "$env:LM_SOURCES_ON_A_DRIVE = $null";
}
