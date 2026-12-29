# Architecture

Lab Manager is a WinUI 3 / .NET 10 app that sits on top of AutomatedLab and Hyper-V.

## Projects

| Project | Purpose |
|---|---|
| `LabManager.App` | WinUI 3 shell: pages, view models, WebView2 graph host, one module per feature |
| `LabManager.Core` | Lab model, lab-store reader, builder (draft, validator, script generator), graph, cleanup planner, capabilities and access levels, change plans |
| `LabManager.HyperV` | Hyper-V inventory and operations through WMI, guest access, lab trust checks |
| `LabManager.Automation` | Worker client, job host, plan jobs, protocol, `worker.ps1` |
| `LabManager.Agent` | AI assistant: chat client, tool loop, tools, endpoint policy |
| `LabManager.Azure` | The Azure session: account, tenant, subscription and client |
| `LabManager.Hybrid` | Links between Hyper-V networks and Azure |

## Process model

AutomatedLab is a Windows PowerShell 5.1 module, so a .NET 10 process cannot host it. The app talks to
a PowerShell 5.1 worker over a named pipe using newline-delimited JSON. Each record has a `type`:
`result`, `error`, `progress` or `log`.

Long operations (deploy, install, start, stop, remove, checkpoint, export, update, run script) run as
their own detached `powershell.exe` job processes. A job writes an NDJSON log under
`%ProgramData%\LabManager\Jobs`. After an app restart, the Jobs page follows the file to reattach. A job
whose process is gone without a final record is shown as interrupted.

The app is unpackaged, self-contained and requests administrator rights, because Hyper-V and AutomatedLab
need them.

Change plans run as jobs too, in a second process of the app's own executable without a window
(`LabManager.exe --apply-plan <job id> --request <file> --state <folder>`). They use the same log format,
so the Jobs page treats both kinds alike. See [Change plans](#change-plans).

## Features

A feature is one file in `src/LabManager.App/Features` and one line in `FeatureModules.All`. Its class derives
from `FeatureModule` and overrides what it adds:

| Member | Adds |
|---|---|
| `Pages` | Pages, with their section, order, title and glyph in the menu |
| `CreateCapabilityProviders` | Live readiness checks |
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

## Capabilities and access levels

A capability reports its state on this machine with the evidence for it, names what it depends on, and offers
fixes. A check only reads. A check that fails or takes too long is Unknown, never Ready. A fix only builds a
change plan.

Every area (`CapabilityArea`) has a level. Off hides its pages and assistant tools, View allows reading, Manage
allows changes. Areas that cost money (Azure, hybrid links) start at View and all others at Manage. Services
check the level themselves with `IAccessPolicy.RequireManage`, so a page cannot skip it. The levels are kept in
the state folder. When they cannot be read or trusted, no area is above View.

Cancelling a job is always allowed: lowering a level must not trap a running job.

## Change plans

A change to Azure, host networking or a VPN link is first a `ChangePlan`: ordered steps with the values before
and after, what cannot be undone, warnings, blockers and an optional cost estimate. The user reviews it, and
`AutomationService.StartPlanJobAsync` applies it.

- `PlanGuard` checks every plan before it runs and again in the job's process: each area it changes is at
  Manage, nothing blocks it, the approval is for this plan, and a destructive plan has its name typed.
- `PlanRunner` keeps no journal. It asks the feature's `IPlanExecutor` for the live state before and after each
  step, so running a plan again after an interruption does what is missing and nothing twice.
- One plan per `Scope` runs at a time.
- Secrets are named in the plan and supplied separately. They reach the job only through the request file, and
  the log writer hides them if an error message repeats one.
- A cancelled plan job is asked to stop, so it can record what it finished. It is killed if it does not.

## Data sources

- The AutomatedLab lab store (`%ProgramData%\AutomatedLab\Labs\<lab>`) gives structure: machines, roles,
  planned addresses. It is read directly, without starting AutomatedLab.
- Hyper-V WMI gives live state and guest addresses.
- Lab files can contain plain-text credentials and product keys, so the UI masks them.

## Graph

Labs, machines and virtual switches are shown with the morpho layout engine (WebAssembly) inside WebView2.
`MorphoGraphAdapter` maps lab topology to morpho's cells, pins and nets: a lab, machine or switch is a
cell; a connection is a net; a network adapter is a pin. Lab and network boundaries are drawn around
groups.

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
confirmation).

## Updates

AutomatedLab is installed or updated by the app, with a status-bar notice. The app can also check GitHub
Releases for new versions of itself; this is a setting.

## Sample data

`dotnet build src/LabManager.App -p:SampleData=true` builds the app with made-up labs. It needs no administrator
rights, Hyper-V, AutomatedLab or Azure, and it cannot change the machine. Everything that reads or changes the
machine is created in `Services/Backend.cs`; this build compiles `SampleData/Backend.cs` in its place. Release,
CI and publish builds refuse the switch. `tools/sample-screenshots.ps1` saves a picture of each page. The app draws
the picture itself, so no visible desktop is needed.
