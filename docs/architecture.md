# Architecture

Lab Manager is a WinUI 3 / .NET 10 app that sits on top of AutomatedLab and Hyper-V.

## Projects

| Project | Purpose |
|---|---|
| `LabManager.App` | WinUI 3 shell: pages, view models, WebView2 graph host |
| `LabManager.Core` | Lab model, lab-store reader, builder (draft, validator, script generator), graph, cleanup planner |
| `LabManager.HyperV` | Hyper-V inventory and operations through WMI, guest access, lab trust checks |
| `LabManager.Automation` | Worker client, job host, protocol, `worker.ps1` |
| `LabManager.Agent` | AI assistant: chat client, tool loop, tools, endpoint policy |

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
