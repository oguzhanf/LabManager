# Lab Manager

Lab Manager is a Windows desktop app (WinUI 3, .NET 10) that gives a friendly interface to
[AutomatedLab](https://github.com/AutomatedLab/AutomatedLab) and Hyper-V. You see your labs, virtual
machines and networks on a map, and you build, run and clean up labs without writing deployment scripts.

Lab Manager builds on AutomatedLab and requires it. AutomatedLab is created by the AutomatedLab
community and is released under the MIT license. Lab Manager is not affiliated with that project.

![Home: what needs attention, the labs, the running job and the state of each capability](docs/images/home.png)

## Features

- **Home.** What needs your attention comes first, each item with the button that takes you to it. Below are the
  labs, the running job and what works on this computer. Ctrl+K finds any page, lab, machine or action.
- **Capabilities.** Every part of the app reports whether it works on this computer, what was found, what it depends
  on, and how to fix it. The app can turn on Hyper-V, install AutomatedLab or add the OpenSSH client for you. You see
  each step before anything changes.
- **Access levels.** Set each area to Off, View or Manage. Off hides its pages and the assistant's tools for it, View
  only reads, Manage allows changes. Areas that can cost money start at View. The services enforce the level, not only
  the pages.
- **Drag-and-drop lab builder.** Compose a lab from the ISOs and operating systems found on the host,
  pick roles for each machine, and attach networks, including existing virtual switches. On a switch with NAT, machines
  get their address, gateway and DNS servers without further input.
- **Lab detail and Modify lab.** Open a lab to see its machines, networks and state. **Modify lab** reopens it in
  the builder so you can add or remove machines and change their size. The app plans and applies only the difference.
- **Map.** All labs, machines and switches on the host in one picture, with lab and network boundaries, IP
  addresses, roles and live power state. Select anything to see its details and manage it.
- **Operate labs and machines.** Start, stop, checkpoint, restore and export them. Change processors, memory, disks,
  network adapters, firmware and checkpoints of any machine in one pane, beside the list, the lab or the map. Labs in
  Azure are in the same lists. Before one is completed or removed, you see what is created or deleted and what it costs.
- **Azure.** Build labs in Azure in the same builder, and manage the networks, machines and costs there. The app also
  finds what labs have left behind. [docs/azure.md](docs/azure.md) says how to set it up. It has not run with a real
  subscription yet.
- **Networks of this computer.** See which lab uses which switch, NAT network and address range, plan changes, and find
  out why something does not work. More in [docs/networking.md](docs/networking.md).
- **Hybrid links.** Connect the network of a Hyper-V lab with a virtual network in Azure over a site-to-site VPN, and
  find and repair what is wrong with a link. This has not run with a real subscription yet either. More in
  [docs/hybrid-links.md](docs/hybrid-links.md).
- **AutomatedLab updates.** The app can install AutomatedLab and keep it up to date, from the PowerShell Gallery or from
  a source of your company. A notice appears in the status bar when an update is installed.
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

![A lab: its machines as a list and as a map](docs/images/lab.png)

![Capabilities: what works on this computer, with the evidence and the access level of each area](docs/images/capabilities.png)

## Requirements

- Windows 10 or 11, or Windows Server, with the Hyper-V feature and PowerShell module enabled
- Administrator rights (the app requests elevation)
- Windows PowerShell 5.1
- [AutomatedLab](https://github.com/AutomatedLab/AutomatedLab), installed for all users (the app can install or update it)
- Microsoft Edge WebView2 Runtime, installed for all users (included with current Windows 11). Without it, the map is simpler

## Install

1. Download the MSI from the [Releases](https://github.com/oguzhanf/LabManager/releases) page.
2. Run it. The MSI itself is not Authenticode-signed, so Windows SmartScreen shows a warning. Choose
   **More info**, then **Run anyway**, if you trust the release. You can compare the file with the
   `.sha256` published next to it.

The installer puts the app in `%ProgramFiles%\Lab Manager` and adds a Start menu shortcut. A newer version replaces the
one that is installed, and keeps settings, conversations and jobs. After version 0.1, the Assistant page asks once whether
to go on with its model server.

Uninstalling removes only the app. Your labs, machines and networks, AutomatedLab and its folders stay as they are. What
Lab Manager has saved stays in `%ProgramData%\LabManager` for the next installation: settings, conversations, job logs,
guest credentials, the SSH key for guests, and which labs this computer deployed to Azure. Delete that folder if you do
not need them any more.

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

GitHub does both for every push, see [CONTRIBUTING.md](CONTRIBUTING.md#builds-on-github).

To build the installer of a release, run `tools/build-installer.ps1` in PowerShell 7. It publishes the app, builds
`artifacts/LabManager-X.Y.Z.msi` with the WiX toolset (restored from NuGet) and writes the `.sha256` and
`.sig` files. It signs with the key in `%LOCALAPPDATA%\LabManager-release\update-signing-key.bin` and creates
a new key there if none exists, then writes the public half to `src/LabManager.App/update-public-key.txt`.
A copy you build with your own key updates only from releases that you sign. The script does not install anything.
For an installer to try out, add `-WithoutSignature -Version 0.1.57`: that needs no key and leaves the public one alone.

Tests marked as live need a Hyper-V host and are skipped unless you set `LABMANAGER_LIVE_TESTS=1`.

To try the app without labs or administrator rights, build it with sample data. That build cannot change the
machine, and it can never be a release:

```powershell
dotnet build src/LabManager.App -p:SampleData=true
tools/sample-screenshots.ps1 -Pages Home, Map, LabDetail:lab1 -NoBuild
```

## Security model

- State lives in `%ProgramData%\LabManager`. The folder is owned by Administrators with an admin-only
  access list. The app checks this at start-up and refuses to use a folder that does not match.
- Jobs receive secrets in a request file inside that protected folder. The file is deleted after it is read.
  Secrets are never written to logs or put on a command line. The passwords that you save for guests, the key of the
  assistant and the Azure sign-in are in that folder as well, encrypted for you.
- The access level of an area is checked by the service that makes the change, and again in the process of a job that
  applies a plan. The levels are in the protected folder. When they cannot be read or trusted, nothing can be changed.
- Changes to Windows features, Azure and VPN links are planned first and shown for review. A plan that deletes
  something needs its name typed.
- Cleanup and lab operations check that a lab file is trusted before acting on it, and refuse when they
  cannot decide.
- In Azure, the app deletes what is left of a lab only when this computer deployed the lab and has written that down.
  Tags alone prove nothing, because other people can set them.
- AutomatedLab runs scripts and programs from its folders as administrator. So the app creates the folders for lab
  definitions, lab sources and machines in such a way that only administrators can change them. It never changes a
  folder that exists without asking: Capabilities says who can change it and what does not work because of that, and
  offers a plan that protects it.
- The app does not use the settings stored for AutomatedLab, because other programs can change them. Choose the folders
  for lab sources and machines in Settings.
- The app loads PowerShell modules only from Windows and from Program Files, which only administrators can change. It
  does not use a module in your Documents folder. A script that you run on the host can add a folder itself:
  `$env:PSModulePath += ";$env:ProgramFiles\Own modules"`. Choose one that only administrators can change, as
  this one. A new folder at the root of `C:` can be changed by every user. The script finds programs in the `PATH` of
  the computer, not in the part of it that you have added for yourself, and sees no other variables of yours. `$HOME`
  is a folder of Lab Manager, because programs of yours can change what is in your profile.
- The app installs modules from one source only, which you can choose in Settings. The review and the job log show its
  address. PowerShell gets an empty user profile for the installation, so sources or settings of your own do not count.
- What other programs of yours can change does not decide what the app runs: not environment variables, not your
  profile, not the settings of ssh or Windows Terminal.
  [SECURITY.md](SECURITY.md#other-programs-of-the-user) has the details.
- SSH host keys of guests are pinned on first use.
- Lab Manager does not add the certificates of lab machines to the trusted certificates of this computer. So Remote
  Desktop asks once for each machine whether you trust it.
- The assistant sends its API key only to the endpoint you pinned. A change of endpoint needs your
  confirmation. Plain HTTP is accepted only for loopback and private network addresses.
- AutomatedLab lab files can contain plain-text credentials and product keys. The app hides them by default, and only
  administrators can read the files in a folder that the app has created or protected.

See [SECURITY.md](SECURITY.md) to report a vulnerability, [docs/architecture.md](docs/architecture.md)
for the design and [docs/design-system.md](docs/design-system.md) for the look of the app.

## Reporting issues

Please open an issue at <https://github.com/oguzhanf/LabManager/issues>. The app writes its log to
`%ProgramData%\LabManager\labmanager-diagnostics.log`. Remove passwords, keys and host names from logs before you
attach them.

## Third-party software

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

MIT. See [LICENSE](LICENSE).
