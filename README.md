# Lab Manager

Lab Manager is a Windows desktop app (WinUI 3, .NET 10) that gives a friendly interface to
[AutomatedLab](https://github.com/AutomatedLab/AutomatedLab) and Hyper-V. You see your labs, virtual
machines and networks as a graph, and you build, run and clean up labs without writing deployment scripts.

Lab Manager builds on AutomatedLab and requires it. AutomatedLab is created by the AutomatedLab
community and is released under the MIT license. Lab Manager is not affiliated with that project.

> Screenshots will be added in `docs/images/`.

## Features

- **Drag-and-drop lab builder.** Compose a lab from the ISOs and operating systems found on the host,
  pick roles for each machine, and attach networks, including existing virtual switches.
- **Lab detail and Modify lab.** Open a lab to see its machines, networks and state. **Modify lab** reopens it in
  the builder so you can add or remove machines and networks. The app plans and applies only the difference.
- **Lab and network graph.** All labs, machines and switches on the host appear in one graph with lab and
  network boundaries, IP addresses, roles and live power state.
- **Operate labs.** Start, stop, checkpoint, restore and export labs and machines.
- **AutomatedLab updates.** The app can install AutomatedLab and keep it up to date. A notice appears in the
  status bar when an update is installed.
- **Cleanup.** Find stale labs and broken configuration, review the plan, then remove them. Trust checks
  fail closed: if the app cannot prove that an item belongs to a lab it created, it does not touch it.
- **Guest access.** Run commands in guests with PowerShell Direct. Turn on OpenSSH in a guest and pin its
  host key so later connections detect a changed key.
- **AI assistant.** Chat with any OpenAI-compatible endpoint, for example a self-hosted gateway or model
  server on your LAN. The assistant drives the app through tools. Changing actions need your approval and
  destructive actions need a typed confirmation. You configure the endpoint yourself; none is built in.
- **Durable jobs.** Long operations run in their own processes. If you close or restart the app, the Jobs page
  reattaches to jobs that are still running and shows the result of those that finished.
- **Self-update.** The app checks GitHub Releases for new versions and can install them by itself. A toggle
  in Settings turns automatic install off, and the app then only tells you that an update exists. An update
  installs only when its SHA-256 matches and its signature is valid (see [Update signing](#update-signing)).
  The app never updates while a lab job runs.

## Requirements

- Windows 10 or 11, or Windows Server, with the Hyper-V feature and PowerShell module enabled
- Administrator rights (the app requests elevation)
- Windows PowerShell 5.1
- [AutomatedLab](https://github.com/AutomatedLab/AutomatedLab) (the app can install or update it)
- Microsoft Edge WebView2 Runtime (included with current Windows 11)

## Install

1. Download the MSI from the [Releases](https://github.com/oguzhanf/LabManager/releases) page.
2. Run it. The MSI itself is not Authenticode-signed, so Windows SmartScreen shows a warning. Choose
   **More info**, then **Run anyway**, if you trust the release. You can compare the file with the
   `.sha256` published next to it.

The installer puts the app in `%ProgramFiles%\Lab Manager` and adds a Start menu shortcut.

### Update signing

Each release has three files: `LabManager-X.Y.Z.msi`, `.msi.sha256` and `.msi.sig`. The `.sig` is an
ECDSA P-256 signature over the SHA-256 digest of the MSI. The matching public key is built into the app
(`src/LabManager.App/update-public-key.txt`). Self-update refuses to install a release that has no `.sig`,
has a bad signature, or runs in a build with no key, and it writes the reason to the app log. The private
key stays with the maintainer and is not in this repository. This protects the update path against a
tampered or replaced download. It is not Authenticode: it does not remove the SmartScreen warning.

## Build from source

Requirements: .NET SDK 10 and the Windows App SDK build prerequisites.

```powershell
dotnet build LabManager.slnx -c Debug
dotnet test LabManager.slnx --no-build
```

To build the installer, run `tools/build-installer.ps1` in PowerShell 7. It publishes the app, builds
`artifacts/LabManager-X.Y.Z.msi` with the WiX toolset (restored from NuGet) and writes the `.sha256` and
`.sig` files. It signs with the key in `%LOCALAPPDATA%\LabManager-release\update-signing-key.bin` and creates
a new key there if none exists, then writes the public half to `src/LabManager.App/update-public-key.txt`.
A copy you build with your own key updates only from releases that you sign. The script does not install anything.

Tests marked as live need a Hyper-V host and are skipped unless you set `LABMANAGER_LIVE_TESTS=1`.

## Security model

- State lives in `%ProgramData%\LabManager`. The folder is owned by Administrators with an admin-only
  access list. The app checks this at start-up and refuses to use a folder that does not match.
- Jobs receive secrets in a request file inside that protected folder. The file is deleted after it is read.
  Secrets are never written to logs or put on a command line.
- Cleanup and lab operations check that a lab file is trusted before acting on it, and refuse when they
  cannot decide.
- SSH host keys of guests are pinned on first use.
- The assistant sends its API key only to the endpoint you pinned. A change of endpoint needs your
  confirmation. Plain HTTP is accepted only for loopback and private network addresses.
- AutomatedLab lab files can contain plain-text credentials and product keys. The app hides them by default.

See [SECURITY.md](SECURITY.md) to report a vulnerability and [docs/architecture.md](docs/architecture.md)
for the design.

## Reporting issues

Please open an issue at <https://github.com/oguzhanf/LabManager/issues>. Remove passwords, keys and host
names from logs before you attach them.

## Third-party software

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

MIT. See [LICENSE](LICENSE).
