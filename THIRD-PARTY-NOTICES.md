# Third-party notices

Lab Manager is MIT licensed. It uses the components below. Verify the license of each package version
you ship; the table reflects the upstream license at the time of writing.

The app comes with this file and with the texts of its components in the folder `Licenses`. `tools/verify-app.ps1` fails
when a package that comes with the app is not in the table.

## Vendored in the repository

| Component | Location | License | Notes |
|---|---|---|---|
| MorphoHDL layout engine (`force_layout.js`, `utils.js`, `main.wasm`), Copyright 2026 Google LLC, <https://github.com/paradigms-of-intelligence/morpho> | `src/LabManager.App/Assets/morpho/vendor`, `.../graphs_engine` | Apache-2.0 | Unmodified. Full license text is in `src/LabManager.App/Assets/morpho/vendor/LICENSE`. Details in `src/LabManager.App/Assets/morpho/NOTICE.md`. `main.wasm` is a binary: confirm its provenance against the upstream release before publishing. |

## NuGet packages

| Package | License |
|---|---|
| Microsoft.NETCore.App (.NET itself, because the app needs no installation of it), System.Management, System.CodeDom, System.Security.Cryptography.ProtectedData, System.Memory.Data, System.Numerics.Tensors, Microsoft.Bcl.*, Microsoft.Extensions.* | MIT, Copyright (c) .NET Foundation and Contributors. All rights reserved. |
| CommunityToolkit.Mvvm | MIT, Copyright © .NET Foundation and Contributors. All rights reserved. |
| Azure.Core, Azure.ResourceManager, Azure.ResourceManager.Network, Azure.ResourceManager.Compute, System.ClientModel (Azure SDK for .NET) | MIT, Copyright (c) 2015 Microsoft |
| Microsoft.Identity.Client, Microsoft.Identity.Client.Extensions.Msal (MSAL.NET, the sign-in to Azure), Microsoft.IdentityModel.Abstractions | MIT, Copyright (c) Microsoft Corporation |
| Microsoft.Web.WebView2, Microsoft.Web.WebView2.* (SDK and loader) | BSD-3-Clause, Copyright (C) Microsoft Corporation |
| Microsoft.WindowsAppSDK, Microsoft.WindowsAppSDK.*, Microsoft.Windows.AI.MachineLearning | Microsoft Software License Terms; redistribution of the app with the Windows App SDK runtime is permitted by those terms |
| Microsoft.Windows.SDK.NET.Ref (Windows for .NET) | Microsoft Software License Terms of the Windows SDK |
| Microsoft.Windows.SDK.BuildTools, Microsoft.Windows.SDK.BuildTools.MSIX | Microsoft Software License Terms; build-time only, not redistributed |
| Microsoft.Windows.SDK.BuildTools.WinApp | MIT; build-time only, not redistributed |
| xunit, xunit.runner.visualstudio (tests only) | Apache-2.0; not redistributed |
| Microsoft.NET.Test.Sdk, coverlet.collector, Azure.ResourceManager.PrivateDns (tests only) | MIT; not redistributed |

## Runtime dependencies that are not bundled

- **AutomatedLab** (<https://github.com/AutomatedLab/AutomatedLab>), MIT. Installed separately from the
  PowerShell Gallery.
- **Microsoft Edge WebView2 Runtime**, Microsoft license; installed by Windows or the user.

## The MIT license

For the components above that are under MIT, with the copyright notices that are named there:

> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
> documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
> rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
> persons to whom the Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
> Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
> WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
> COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
> OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Items to review

- The terms of the Windows App SDK and of the WebView2 Runtime are Microsoft proprietary terms, not an open-source
  license. They allow redistribution with an application. Read them before you ship an installer.
- Check the Apache-2.0 attribution of MorphoHDL: keep `vendor/LICENSE` and `NOTICE.md` in the package.
