# Host networking

Lab Manager reads the networks of this host, shows what uses them, plans changes for review, and finds problems.
The code is in four places:

| Where | What |
|---|---|
| `src/LabManager.Core/Networking` | Addresses, the model of the host, what uses what, the address plan, changes, planner, diagnosis. Pure code. |
| `src/LabManager.HyperV/Networking` | Reads Windows, runs the scripts that change it, checks the result. |
| `src/LabManager.App/Features/Network*.cs`, `Services/NetworkMonitor.cs` | Capability checks, assistant tools, map, search and Home, and the state that all pages share. |
| `src/LabManager.App/Views/Network*`, `Views/Address*`, `ViewModels/Network*.cs` | The pages. |

Only IPv4 is covered.

## The pages

| Page | Tag | What it shows |
|---|---|---|
| Networks | `Networks` | Switches, NAT with port mappings, the adapters of this host, routes, name rules and DHCP, with everything that can be done to them. What belongs to Windows or another program has its own heading and the reason why it stays as it is. |
| Address plan | `AddressPlan` | The next free network, a check for any other one, conflicts, and all ranges as a picture and as a list. |
| Network health | `NetworkHealth` | Problems with their evidence, and the change that fixes each. |

To open them from another page:

```csharp
App.NavigateTo("Networks", "lab1");             // a switch by its name
App.NavigateTo("Networks", "nat:LabManager-NAT"); // anything else by its key, as in a claim or a finding
App.NavigateTo("Networks", "new:route");        // the form for something new: network, switch, port, route, name, dhcp
App.NavigateTo("NetworkHealth", finding.Id);    // a problem
```

- `NetworkEntries` turns the state into rows. A new kind of item is a new tab there.
- `NetworkActions` has every action, so the list, the pane and the other pages offer the same.
- `NetworkForm` asks for what an action needs. It holds no rules: while the user types, it gives the request to the
  planner and shows the first blocker. The form and the review therefore always agree.

## Reading

`IHostNetworkReader` returns a `HostNetwork`: adapters with their addresses, switches, routes, NAT, name rules,
services, the networks of Windows features, the DHCP server, open connections. It asks WMI, the registry and the
Host Compute Network API directly, because the PowerShell modules for the same data take seconds to load.

- Each part (`HostNetworkParts`) is read by itself and can fail by itself. A part that failed is in `Problems`, and
  its list is empty. **An empty list is not "none".** Call `FindProblem` or `Require` before you conclude anything.
- Without administrator rights, Hyper-V answers with an empty list instead of an error. The reader notices that and
  reports the part as failed.
- `NetworkOverview` joins the network with the labs and machines, and answers what uses a switch, an address or a
  NAT network. It leaves out what labs have in Azure: a virtual network with the name of a switch is another network,
  and an address there can be free here.

In the app, use `NetworkMonitor.Shared`. It has the overview, the address plan and the findings of the last reading,
and it follows the host from its first use on.

- `Current` is what is known, and null before the first reading. `Look` returns the same, and reads again in the
  background when that is old. Home and the map use it, because nothing tells the app when someone changes a route or
  a NAT network by other means.
- `Updated` is for pages: on the UI thread, after every reading. `Changed` is for everything else: on any thread, and
  only after a reading that succeeded.
- `PlanAsync` makes a plan on a new reading, which also tests the connection of this host.
- `GetAsync` has everything the other features know, and waits for them. A page or a check does not: how fast Azure
  answers must not decide when someone sees the switches of this host.

## What is left alone

The Default Switch, WSL and containers have networks of their own. `NetworkOwnership` recognises them by the id that
Windows reports, never by name alone. They are shown with their owner, and nothing changes or deletes them. When it
is not known who owns a network, it is left alone too.

Windows lists the switches of Hyper-V in the same place, each with a range that nobody uses. Such an entry is no owner.
A switch belongs to containers when Docker or the Host Network Service made it, or when one of their networks uses it.

Name rules of other programs, routes from DHCP or a VPN, and rules from Group Policy are also only shown.

## Labs that others can change

A lab whose definition somebody besides administrators can change is shown, and nothing acts on it: see
[State and trust](architecture.md#state-and-trust). It keeps its networks in the lists, on the map and in the address plan.
Until the lab store of AutomatedLab is protected, every user of this computer may add a folder to it, so a definition can
come from anyone: see [Folders of labs](architecture.md#folders-of-labs).

- **The values in a plan** come from `NetworkOverview.Trusted`, the same host with only the labs that pass: addresses,
  VLANs, domains, DNS servers, and which port mappings go with a switch. What needs another lab is refused, with the
  reason.
- **What a plan warns of or leaves alone** comes from all labs. A new network stays out of every range that a lab names.
- Of two labs that name the same machine, network or domain, one that passes counts.
- A repair looks its values up again when the user picks it. The lab can be gone or be another one by then.

## The address plan

`AddressPlan` lists which addresses each network uses, where two collide, and the next free one.

- A **claim** is a range and the network that uses it. Several claims can be about one network: the definition of a
  lab, the address of this host in it. They have the same `Network` and never collide.
- Networks in one **zone** reach each other, so they must differ: that is a conflict. This host with its labs is one
  zone. Every Azure virtual network is a zone of its own.
- A **link** joins two zones. Without one, the same addresses twice are only a note: both networks work, and cannot
  be linked until one of them changes.
- `FindFree` stays away from every range in every zone. It starts in 192.168.64.0/18, away from the usual ranges of
  home and office networks.
- `FindFreeOnHost` is for a new network on this host. With NAT, it starts as close to the NAT network as possible: all
  labs share that, so its range also covers everything between them. Without NAT, it stays out of that range. Inside a
  wide NAT range, the usual ranges of home and office networks come last too.
- `Check` says what a network would collide with before it exists. Set `SharesNat` in the claim when the network may be
  in the range of the NAT network that the labs share: when it gets NAT, and for the network of a lab. The lab builder
  proposes a range outside, because its labs get no NAT, and accepts one inside: otherwise a NAT network for
  192.168.0.0/16 would take all of these addresses from new labs. In any other NAT range it is a conflict.
- What a **route** leads to counts too, also behind a VPN connection. The default route does not, even when a VPN
  has split it into two halves.

### Add the networks of another feature

Implement `IAddressPlanFeature` in the feature module. Nothing has to be registered.

```csharp
public sealed class AzureFeature : FeatureModule, IAddressPlanFeature
{
    public IReadOnlyList<IAddressPlanContributor> CreateAddressPlanContributors() => [new AzureAddresses()];
}

internal sealed class AzureAddresses : IAddressPlanContributor
{
    public CapabilityArea Area => CapabilityArea.Azure;

    public async Task<AddressContribution> ContributeAsync(CancellationToken cancellationToken) => new()
    {
        Claims = (await ReadNetworksAsync(cancellationToken)).SelectMany(n => n.Ranges, (n, range) => new AddressClaim
        {
            Network = $"azure:{n.Id}",
            Zone = $"azure:{n.Id}",
            Range = range,
            Owner = $"virtual network '{n.Name}'",
            PageTag = "AzureNetworks",
        }).ToList(),
    };
}
```

A feature that connects networks returns `Links`: `new AddressLink("azure:" + networkId, AddressClaim.HostZone)`.

- The plan asks with every reading of this host, which happens whenever a machine or a job changed something, and once
  a minute while Home or the map is open. Answer with what the feature knows already, and refresh that in the
  background.
- Raise `Changed` when there is something new, for example after a sign-in. The plan then asks again.
- A page waits one second for the answer. Until it comes, the plan has what the feature said last, or says that there is
  no answer yet. A new network waits up to 15 seconds, because its addresses have to be right.
- Throw when the networks are not known. The plan then names what is missing, and the page says so next to the free
  network. An empty answer means that there are none, and then their addresses count as free.

## Changes

Every change is planned, reviewed and applied as a job, like everywhere in the app. `HostNetworkPlanner` turns a
request into a `NetworkPlanPart`: steps, warnings, blockers, and the changes themselves.

```csharp
await PlanFlow.ReviewAndApplyAsync(XamlRoot, title,
    ct => NetworkMonitor.Shared.PlanAsync(title, view => HostNetworkPlanner.DeleteSwitch(view, id), cancellationToken: ct));
```

Every `NetworkChange` holds the item as it was when the plan was made and as it should be. So the live state tells
whether the change is still to be made, is made already, or no longer fits. In the last case the plan stops and asks
for a new review.

| Item | How |
|---|---|
| NAT | Windows supports one NAT network. All labs share `LabManager-NAT`, whose range covers them. AutomatedLab makes one for each lab, named after its switch; the plan replaces it and makes its port mappings again. The review names other switches that get or lose their way out with the new range. |
| Port mappings | Windows keeps those of a NAT network that is deleted. They do nothing any more, and can be in the way of new ones (`HostNetwork.LeftoverMappings`). So a plan deletes them together with the network. |
| Switches | Through `HyperVOperations`. A switch that is deleted takes its NAT network, port mappings and routes with it when nothing else uses them. |
| Addresses, routes | Saved, so they are still there after a restart. The scripts look at both copies that Windows keeps: the one in use and the saved one. |
| Names of a lab | A name resolution rule (NRPT) sends one domain to the domain controllers of its lab. The DNS servers of this host stay as they are. |
| DHCP | Only on Windows Server. A new server answers on every adapter, so the plan first limits it to lab switches. |

### When this host can be cut off

Some changes can take the network away from this host, or from the person who uses it remotely: an external switch
on the adapter in use, another default route, or a route to a lab that also covers the user's own address.

- The review names what can be lost: the connection of this host, DNS servers, Remote Desktop users, servers this
  host is connected with.
- It promises to undo the change only when a loss would be noticed: the router or a DNS server answers now, or the
  app is used in a remote session, whose state Windows reports. That took nine seconds after such a session was cut.
- A new route is only made while its router answers. Windows does not use a route whose router is off, so the test would
  see no loss. That would come when the router starts, and nobody would be watching any more. For the same reason, a new
  default router has to be there at the end of the test.
- The job tests that again before its first step and right before the risky one. If it does not work, that step is
  not made.
- It watches the connections that the review named (`NetworkChange.AtRisk`), also when one of them is closed at that
  moment. A remote user has to be connected then: otherwise nobody could notice that they cannot come back.
- When a connection is not back after 90 seconds, the change is undone, and the job checks that it is.

A user who closes the remote session during these 90 seconds also triggers the undo. The review says so.

### In the plan of another feature

1. Add `Steps`, `Warnings` and `Blockers` of the part to your plan, and keep `Changes` in your payload.
2. In your executor, create `new NetworkStepExecutor(payload.Network, NetworkBackend.StepServices)`.
3. Call its `PrepareAsync` in yours. It stops the plan before the first step when a promised undo could not work.
4. Pass on every step it `Handles`, in `CheckAsync` and in `ApplyAsync`.

Two plans can run at once. A lock for the whole computer covers reading, changing and checking.

## Problems and repairs

`NetworkDiagnosis` compares what was read with what labs need. Each `NetworkFinding` has an id that stays the same,
the evidence, and repairs. A repair is a request to the planner, made on a new reading when the user picks it.
Findings are on the Network health page, next to the item they are about, on Home, on the Capabilities page and in
the assistant.

| Finding | Repair |
|---|---|
| Two networks use the same addresses | The next free network; a NAT range that is too wide is made smaller |
| Several NAT networks, or one that serves nothing | Combine them, delete it |
| A lab without the address of this host, or without the NAT it needs | Set both |
| Machines whose gateway nobody has | Give that address to this host |
| An external switch without its adapter | Connect it to a free one |
| An adapter or a service that is off | Turn it on, unless someone disabled the service |
| A machine or this host in the wrong VLAN | Set it as the lab defines |
| An address that two have | Give this host another one |
| A port mapping or a route that leads nowhere | Delete it |
| Port mappings of a NAT network that was deleted | Delete them |
| Lab names this host cannot resolve | Add or correct the name rule |

A repair uses the values of a lab only when nobody else [can change that lab](#labs-that-others-can-change).

When Windows NAT (`WinNat`) stops, WSL loses its way to other networks too, and a start does not bring it back. That takes a
restart of the service `hns` and then of WSL, or of the computer. The Default Switch is the same kind of network. The app
leaves both alone, so its plan only says so.

## Tests

The scripts run for real in the tests, with stand-ins for the network cmdlets and module loading turned off, so a
cmdlet without a stand-in is unknown instead of changing the computer. One rule is checked for every script:
`Remove-NetRoute`, `Remove-NetIPAddress` and `Remove-NetNat` remove everything when they get no filter, so nothing is
ever piped into a cmdlet that removes.

The live tests make the same plans on a real host, and compare each change and its undo with what Windows PowerShell
says. They only run on a machine of GitHub, never on yours:

| In the commit message | Tests | What they need |
|---|---|---|
| `[networks]` | `HostNetworkLiveTests`: each kind of change, NAT, name rules with Group Policy, and a remote session that is cut. `DhcpServerLiveTests`: the DHCP Server role | `live.ps1 -AddComputer`: a small Linux system in WSL is the other computer on the switch |
| `[connection]` | `HostConnectionLiveTests`: an external switch, a wrong address and a wrong VLAN for the adapter that connects the machine | A job of its own, and a guard that puts the connection back if the app does not |

Not covered there: the Default Switch, which Windows Server does not have (WSL has the same kind of network), a real VPN
connection, and Remote Desktop through Azure Virtual Desktop.
