# Third-party notices

Lab Manager is MIT licensed. It uses the components below. Verify the license of each package version
you ship; the table reflects the upstream license at the time of writing.

## Vendored in the repository

| Component | Location | License | Notes |
|---|---|---|---|
| MorphoHDL layout engine (`force_layout.js`, `utils.js`, `main.wasm`), Copyright 2026 Google LLC, <https://github.com/paradigms-of-intelligence/morpho> | `src/LabManager.App/Assets/morpho/vendor`, `.../graphs_engine` | Apache-2.0 | Unmodified. Full license text is in `src/LabManager.App/Assets/morpho/vendor/LICENSE`. Details in `src/LabManager.App/Assets/morpho/NOTICE.md`. `main.wasm` is a binary: confirm its provenance against the upstream release before publishing. |

## NuGet packages

| Package | License |
|---|---|
| CommunityToolkit.Mvvm | MIT |
| System.Management, System.CodeDom | MIT |
| System.Security.Cryptography.ProtectedData | MIT |
| Azure.ResourceManager, Azure.ResourceManager.Network, Azure.ResourceManager.Compute, Azure.Core, System.ClientModel (Azure SDK for .NET) | MIT |
| Microsoft.Bcl.AsyncInterfaces, Microsoft.Extensions.*, System.Memory.Data (used by the Azure SDK) | MIT |
| Microsoft.Identity.Client (MSAL.NET, the sign-in to Azure), Microsoft.IdentityModel.Abstractions, Microsoft.Bcl.Cryptography | MIT |
| Microsoft.WindowsAppSDK and its parts, with Microsoft.Windows.AI.MachineLearning | Microsoft Software License Terms; redistribution of the app with the Windows App SDK runtime is permitted by those terms |
| Microsoft.Web.WebView2 (SDK and loader, comes with the Windows App SDK) | BSD-3-Clause, Copyright (C) Microsoft Corporation |
| System.Numerics.Tensors (comes with the Windows App SDK) | MIT |
| Microsoft.Windows.SDK.BuildTools, Microsoft.Windows.SDK.BuildTools.MSIX | Microsoft Software License Terms; build-time only, not redistributed |
| Microsoft.Windows.SDK.BuildTools.WinApp | MIT; build-time only, not redistributed |
| xunit, xunit.runner.visualstudio (tests only) | Apache-2.0; not redistributed |
| Microsoft.NET.Test.Sdk, coverlet.collector, Azure.ResourceManager.PrivateDns (tests only) | MIT; not redistributed |

## Runtime dependencies that are not bundled

- **AutomatedLab** (<https://github.com/AutomatedLab/AutomatedLab>), MIT. Installed separately from the
  PowerShell Gallery.
- **Microsoft Edge WebView2 Runtime**, Microsoft license; installed by Windows or the user.
- **.NET runtime**, MIT. Bundled when the app is published self-contained.

## Items to review

- The terms of the Windows App SDK and of the WebView2 Runtime are Microsoft proprietary terms, not an open-source
  license. They allow redistribution with an application. Read them before you ship an installer.
- The license of the WebView2 SDK wants its full text in what comes with the app. It is `LICENSE.txt` in the package.
- Check the Apache-2.0 attribution of MorphoHDL: keep `vendor/LICENSE` and `NOTICE.md` in the package.
