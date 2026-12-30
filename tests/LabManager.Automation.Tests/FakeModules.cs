namespace LabManager.Automation.Tests;

/// <summary>
/// Small stand-ins for the modules AutomatedLab and PSFramework, in a folder. This PSFramework keeps the rule of the real
/// one: it reads the stored settings when it is loaded, unless its flag says that this has happened.
/// </summary>
internal static class FakeModules
{
    /// <summary>PowerShell that writes them into <c>$folder</c>. <c>Get-UsedSettings</c> then says "stored" or "none".</summary>
    public const string Create = """
        foreach ($name in 'PSFramework\1.2.3\bin', 'AutomatedLabCore', 'AutomatedLab') { $null = New-Item -ItemType Directory -Force "$folder\$name" }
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
            function Get-UsedSettings { [PSFramework.Configuration.ConfigurationHost]::Used }'
        Set-Content "$folder\PSFramework\1.2.3\PSFramework.psd1" "@{ ModuleVersion = '1.2.3'; RootModule = 'PSFramework.psm1' }"
        Set-Content "$folder\AutomatedLabCore\AutomatedLabCore.psm1" 'function Get-SettingsOfAJob { Start-Job { Import-Module AutomatedLab; Get-UsedSettings } | Receive-Job -Wait -AutoRemoveJob }'
        Set-Content "$folder\AutomatedLabCore\AutomatedLabCore.psd1" "@{ ModuleVersion = '1.0.0'; RootModule = 'AutomatedLabCore.psm1' }"
        Set-Content "$folder\AutomatedLab\AutomatedLab.psd1" "@{ ModuleVersion = '5.61.0'; RequiredModules = 'AutomatedLabCore', 'PSFramework' }"
        """;
}
