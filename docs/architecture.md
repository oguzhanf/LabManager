# Architecture

Lab Manager is a WinUI 3 / .NET 10 app that sits on top of AutomatedLab and Hyper-V.

## Projects

| Project | Purpose |
|---|---|
| `LabManager.App` | WinUI 3 shell: pages, view models, WebView2 graph host, one module per feature |
| `LabManager.Core` | Lab model, lab-store reader, builder (draft, validator, script generator), graph, cleanup planner, capabilities and access levels, change plans |
| `LabManager.HyperV` | Hyper-V inventory and operations through WMI, guest access, lab trust checks, what this computer needs and how to set it up |
| `LabManager.Automation` | Worker client, job host, plan jobs, protocol, `worker.ps1` |
| `LabManager.Agent` | AI assistant: chat client, tool loop, tools, endpoint policy |
| `LabManager.Azure` | The Azure session: account, tenant, subscription and client |
| `LabManager.Hybrid` | Links between Hyper-V networks and Azure |

## Process model

AutomatedLab is a Windows PowerShell 5.1 module, so a .NET 10 process cannot host it. The app talks to
a PowerShell 5.1 worker over a named pipe using newline-delimited JSON. Each record has a `type`:
`result`, `error`, `progress` or `log`.

Long operations (deploy, install, start, stop, remove, checkpoint, export, run script) run as
their own detached `powershell.exe` job processes. A job writes an NDJSON log under
`%ProgramData%\LabManager\Jobs`. After an app restart, the Jobs page follows the file to reattach. A job
whose process is gone without a final record is shown as interrupted.

The app is unpackaged, self-contained and requests administrator rights, because Hyper-V and AutomatedLab
need them.

Every program of the user can set environment variables for the app. The first line of `Program.Main` calls
`ProcessEnvironment.Clean`, for the app and for the processes of plan jobs, and all other processes inherit the result.
`TemporaryFolder` then makes them keep temporary files below the state folder. A new place that starts a program of
Windows names it with its folder; a test looks for others.

Settings and caches of a user go through `IUserFiles`, which `SecureUserFiles` keeps in the state folder. The profile
of the user is no place for something that the app believes.
[SECURITY.md](../SECURITY.md#other-programs-of-the-user) says why.

Windows PowerShell looks for modules in the user's Documents folder first, and every program of the user can change
that folder. So each PowerShell process of the app gets its list of folders from `ModuleFolders`: the modules of
Windows, then those installed for all users. The processes that AutomatedLab starts inherit the list. A new place that
starts PowerShell calls `ModuleFolders.Restrict`. `worker.ps1` checks the list before anything else and ends when it
has another folder in it.

Modules are installed in one place, by the plans of `HostSetup`. That includes the updates of AutomatedLab that nobody
asks for. `ModuleSources` knows where they come from. `ModuleFeed` asks that source for the newest version with a single
web request. `CleanProfile` prepares the process that installs: an empty profile and none of the user's environment
variables. A new item for a module sets `SetupItem.From`. Then its address is in the review and in the log, and it is
installed in such a process. [SECURITY.md](../SECURITY.md#powershell-modules) says why.

Change plans run as jobs too, in a second process of the app's own executable without a window
(`LabManager.exe --apply-plan <job id> --request <file> --state <folder>`). Any other folder than the state folder of
the app is refused. They use the same log format, so the Jobs page treats both kinds alike. See
[Change plans](#change-plans).

## Features

A feature is one file in `src/LabManager.App/Features` and one line in `FeatureModules.All`. Its class derives
from `FeatureModule` and overrides what it adds:

| Member | Adds |
|---|---|
| `Pages` | Pages, with their section, order, title and glyph in the menu |
| `CreateCapabilityProviders` | Live readiness checks |
| `GetAttentionItems` | Lines in the list on Home of what needs the user |
| `AddAssistantTools` | Assistant tools |
| `SettingsSections` | Blocks on the Settings page |
| `GetPaletteItems` | Resources and actions that the search box in the title bar finds (Ctrl+K) |
| `CreateGraphContributors` | Nodes and edges on the overview map |
| `PlanExecutors` | The code that applies the feature's change plans |

`AppServices` assembles these. Module constructors must do nothing, because the process of a plan job creates
every module and has no window.

Pages are built from the shared controls and styles in [Design system](design-system.md). A section of the menu
with one page is one item. A section with several opens to show them.

What the pages show about this host is read once for all of them: `App.Host` has the labs and machines, `App.Jobs`
has the jobs. Both keep themselves up to date and raise `Updated` on the UI thread.

What can be done to a lab or a machine is defined once, in `LabActions` and `MachineActions`. Every page that shows
one offers the same actions and asks the same questions. Work on a lab runs as a job. A single operation on a machine
calls Hyper-V directly, and its rows show it while it runs.

Labs in Azure are in the same lists. Their machines are turned on and off with a direct call to Azure. Everything else
(`AzureLabActions`) is a change plan, and needs Labs and Azure at Manage. A lab with parts on this host and in Azure has
none of these actions, only those of its single machines: AutomatedLab would work on one of the two parts.
`Places.WhyNotManaged` has the text that says so.

## Capabilities and access levels

A capability reports its state on this machine with the evidence for it, names what it depends on, and offers
fixes. A check only reads. A check that fails or takes too long is Unknown, never Ready. A capability whose
dependency does not work is Blocked and names it. A fix only builds a change plan.

| Id | Ready when | Fix |
|---|---|---|
| `machines.hyperv` | the Hyper-V service runs and answers | turn on Hyper-V, or start its service |
| `machines.change` | the Hyper-V PowerShell module is installed | add the module |
| `machines.console` | the Hyper-V tools are installed | add the tools |
| `machines.capacity` | there is memory and disk space for another machine | |
| `labs.automatedlab` | the newest known version is installed for all users | install it from the chosen source of modules |
| `labs.definitions` | every lab definition can be read | |
| `labs.sources` | the lab sources folder exists | download the folder |
| `labs.images` | there are ISOs, and they have been scanned | |
| `labs.remoting` | this computer may connect to lab machines the way AutomatedLab does. No job loads a lab before that | let AutomatedLab change the settings |
| `labs.deploy` | jobs can run, and Hyper-V, AutomatedLab, lab sources, images and remoting work | |
| `guests.direct` | an account for guests is stored | |
| `guests.ssh` (optional) | the OpenSSH client is installed | add the client |
| `hostscripts.run` | jobs can run | |
| `cleanup.find` | Hyper-V can be asked | |
| `assistant.model` (optional) | the configured model answers | |

What works, but not fully, is Limited.

The checks run shortly after the start, when the Capabilities page opens with old results, and after a setup job.
Home and the menu say when something needs setup. `IsOptional` keeps a capability that many people never use out of
both. The fixes for this computer are the plans of `HostSetup`, which one executor applies.

Every area (`CapabilityArea`) has a level. Off hides its pages and assistant tools, View allows reading, Manage
allows changes. Areas that cost money (Azure, hybrid links) start at View and all others at Manage. The levels are
kept in the state folder. When they cannot be read or trusted, no area is above View.

The services check the level themselves, so a page cannot skip it. Their constructors or methods ask for an
`IAccessPolicy`:

| Service | Area |
|---|---|
| `HyperVOperations` | Machines, and Network for virtual switches |
| `JobHost.StartJobAsync` | `JobHost.AreaOf(command)`: Labs, and Host scripts for a script. Name any other area there. |
| `GuestAccessService` | Guest access |
| `CleanupExecutor` | Cleanup, and the area of what is removed |
| `LabDefinitionDeleter` | Labs |
| `PlanGuard` | every area the plan names |
| `ToolAccess`, for the assistant | Assistant, and the area the tool names |

A new service does the same with `RequireView` and `RequireManage`, which throw `AccessDeniedException`, or with
`WhyNot` where a result carries the reason. Cancelling a job is always allowed: lowering a level must not trap a
running job.

## Change plans

A change to Azure, host networking or a VPN link is first a `ChangePlan`: ordered steps with the values before
and after, what cannot be undone, warnings, blockers and an optional cost estimate. The user reviews it, and
`AutomationService.StartPlanJobAsync` applies it.

- `PlanGuard` checks every plan before it runs and again in the job's process: each area it changes is at
  Manage, nothing blocks it, the approval is for this plan, and a destructive plan has its name typed.
- `PlanRunner` keeps no journal. It asks the feature's `IPlanExecutor` for the live state before and after each
  step, so running a plan again after an interruption does what is missing and nothing twice.
- One plan per `Scope` runs at a time. A plan with `RunsAlone` does not run beside any other job: an update of
  AutomatedLab would change what a lab job is using.
- Secrets are named in the plan and supplied separately. They reach the job only through the request file, and
  the log writer hides them if an error message repeats one.
- A cancelled plan job is asked to stop, so it can record what it finished. It is killed if it does not.

## Data sources

- The AutomatedLab lab store (`%ProgramData%\AutomatedLab\Labs\<lab>`) gives structure: machines, roles,
  planned addresses. It is read directly, without starting AutomatedLab.
- Hyper-V WMI gives live state and guest addresses.
- Lab files can contain plain-text credentials and product keys, so the UI masks them.

## Map

Labs, machines and virtual switches are shown with the morpho layout engine (WebAssembly) inside WebView2.
`MorphoGraphAdapter` maps lab topology to morpho's cells, pins and nets: a lab, machine or switch is a
cell; a connection is a net; a network adapter is a pin. Lab and network boundaries are drawn around
groups. `LabMap` is the control that pages use. Where the web view does not start it draws a simpler picture itself.

A feature adds to the map with an `IGraphContributor`. It uses the kinds that exist:

- An Azure resource group is a `Lab` node, a virtual network is a `Switch`, a VPN or NAT gateway is a `Gateway`.
  `Platform` says that they are in Azure.
- A machine or gateway belongs to the group with the same `Cluster`, and to every network it has a `Link` to. The
  machine can already be on the map: that is how the machines of an Azure lab get their virtual network. The names in
  `Switches` count only for a machine or gateway without such a link, and within one platform. They are not enough where
  two resource groups each have a virtual network of the same name.
- A VPN tunnel or a peering is an edge of kind `Tunnel` with a `Label` and a `State`. It can start and end at any node:
  a gateway, a machine that routes, a network or a group.
- A gateway in no group stands below the groups: the NAT of this computer, or a VPN gateway whose resource group is
  not shown. Each `Link` between it and a network is a thin line. All other links only say what belongs together and
  are not drawn.
- `Details`, `PageTag` and `PageParameter` fill the pane beside the map.
- A contributor raises `Changed` when it has something new, from any thread. An open map asks once for everything
  that is reported within a second, and keeps the zoom, the position and what is selected. Home does the same for its
  list of what needs attention.
- While the window can be seen, both also ask the features again once a minute, because Azure does not announce a
  change. A feature answers with what it knows. When that is old, it reads again in the background and raises `Changed`,
  but not when the read failed: being asked again would start the next one.

The page of a lab asks the features as well, and shows what belongs to the lab: what stands in its group, and the
networks it uses (`GraphComposer.ComposeForLabAsync`).

As soon as anything is in Azure, the map has two halves: this computer and Azure. Tunnels and the lines to gateways run
through the gaps between the groups, so none passes behind a card or across a group that has nothing to do with it. Between
the halves each tunnel has a row of its own for its label, and the gap is as wide as the widest label needs. `lab-layout.js`
places everything, with the ways of the lines from `lab-ways.js`, and both know nothing about drawing.
`node tools/verify-lab-layout.mjs` checks them. `lab-renderer.js` draws, in the
colours and with the signs of the design system.

## Builder

The builder produces a `LabDraft`. The validator checks it, and the script generator turns it into an
AutomatedLab deployment script that runs as a job. Roles come from a generated catalog
(`tools/Generate-RoleCatalog.ps1`).

## Cleanup

The planner compares lab folders, Hyper-V objects and switches. It lists stale labs and broken
configuration, flags items for review, and removes only items that pass trust checks. When a check cannot
decide, the item is left alone.

## State and trust

State is in `%ProgramData%\LabManager`, owned by Administrators with an admin-only access list. Secrets for
jobs go through a request file in that folder and are deleted after use. Lab files must pass a trust check
before the app acts on them.

## Assistant

The assistant speaks to an OpenAI-compatible endpoint that the user configures, either through a setup URL
that returns the base URL, key and model, or through explicit override values. The endpoint is pinned; a
change needs confirmation. Tools are classified as read-only, mutating (approval) or destructive (typed
confirmation). Every tool that changes something names its area, and the access levels decide which tools the model
gets to see. They are checked again when it calls one.

## Updates

AutomatedLab is installed or updated by the app, with a status-bar notice. The app can also check GitHub
Releases for new versions of itself; this is a setting.

## Sample data

`dotnet build src/LabManager.App -p:SampleData=true` builds the app with made-up labs. It needs no administrator
rights, Hyper-V, AutomatedLab or Azure, and it cannot change the machine. Everything that reads or changes the
machine is created in `Services/Backend.cs`; this build compiles `SampleData/Backend.cs` in its place, so the two
files have the same members. Release, CI and publish builds refuse the switch.

`tools/sample-screenshots.ps1` saves a picture of each page, at any access level. The app draws the picture itself,
so its window opens out of sight and does not take the focus. Each checkout uses its own sample folder, so several can
do this at the same time.
