# Azure

Lab Manager deploys AutomatedLab labs in Azure, and manages the networks and machines there. It shows what everything
costs and finds what labs left behind.

| Page | What it is for |
|---|---|
| Azure | Sign-in, directory and subscription, what each resource group costs, the processor quota, and what needs attention |
| Azure networks | Virtual networks with subnets and peerings, security groups, route tables, NAT gateways, Bastion hosts, public addresses, DNS servers and private DNS zones |
| Azure machines | Connect, start, stop, restart, change the size, stop every day, delete |
| Azure leftovers | What labs left behind, and what it costs |
| New lab, Modify lab | The lab builder, for this computer and for Azure |

Home, Labs, Machines and the map show labs in Azure too. The assistant can look at all of it, and its changes go through
the same reviews. A VPN between a lab on this computer and Azure is described in [hybrid-links.md](hybrid-links.md).

> **This has not run with a real subscription yet.** It was tested against stand-ins for Azure and for AutomatedLab.
> [What to check first](#what-to-check-first) lists what only a real subscription can show.

## Before you start

### The app registration

Lab Manager signs in with an app registration in Microsoft Entra ID, and the source code comes without one. Whoever
builds the app creates it once:

1. Open **App registrations** in the Microsoft Entra admin center and choose **New registration**.

   | Setting | Value |
   |---|---|
   | Name | Lab Manager. People see it when they sign in |
   | Supported account types | Accounts in any organizational directory (multitenant) |
   | Platform | Mobile and desktop applications |
   | Redirect URI | `http://localhost`, without a port |
   | API permissions | Azure Service Management, delegated, `user_impersonation`. Microsoft Graph `User.Read` is there from the start and can be removed |
   | Allow public client flows | No |
   | Client secrets and certificates | None |

2. Put the **application (client) ID** on a line of its own in `src/LabManager.Azure/azure-client-id.txt` and build the
   app. The ID is not a secret.

Without an ID, the Azure page says that sign-in is not set up. The rest of the app works.

In a directory other than the one with the registration, an administrator normally has to approve the app first, until
its publisher is verified.

### This computer

- **AutomatedLab and its Azure modules**, installed for all users of Windows PowerShell 5.1. The Capabilities page
  installs both. Lab Manager runs as administrator and therefore loads modules only from Windows and Program Files. It
  does not use a copy in your Documents, because every program you run could change that.

  AutomatedLab needs at least Az.Accounts 5.1.0, Az.Compute 10.0.1, Az.Network 7.17.0, Az.Resources 8.0.0,
  Az.Security 1.8.0, Az.Storage 9.0.0 and Az.Websites 3.4.1.
- **Permission to connect to lab machines.** AutomatedLab sets up its machines with PowerShell remoting. It insists on a
  setting that lets this computer send credentials to any host, for every lab, also on Hyper-V. Lab Manager changes it
  only when you choose that on the Capabilities page, under "Connecting to lab machines". No job does it by itself.

### The subscription

- The role **Contributor** is enough.
- The subscription has to turn on the services Microsoft.Compute, Microsoft.Network, Microsoft.Storage and
  Microsoft.DevTestLab, which does the daily shutdown. A deployment turns on what is missing, and so does the Capabilities
  page.
- The region needs enough quota for the processors of the lab. The builder shows it, and the review checks it.

## Signing in

The sign-in page opens in your default browser, which does not run as administrator. Guests and people with a personal
Microsoft account first enter the directory they want to sign in to.

- **Where the sign-in is kept.** Tokens, directory and subscription are in one file for each Windows user, in the state
  folder that only administrators can open. The file is also encrypted for the user with DPAPI, so another administrator
  cannot use the tokens. A file that is damaged, or that somebody else could have written, counts as no sign-in. Signing
  out deletes it.
- **When it expires.** The pages keep showing what was read last and ask for a new sign-in. A plan stops before its first
  step, and a job of AutomatedLab before its next stage. Neither opens a browser.
- **Another directory.** A plan is only applied with a sign-in to the directory it was made in.
- **Jobs of AutomatedLab** use the Az modules, which cannot use this sign-in. So the job asks the app for an access token
  through a pipe. The token is valid for a short time, stays in the process of the job, and is renewed before every
  stage. What can renew it never leaves the file. The sign-in of your own PowerShell stays as it is.

## Access levels

You set them on the Capabilities page.

| To do this | You need |
|---|---|
| Sign in and see everything | Azure at View, which is the default |
| Change networks and machines, start and stop machines | Azure at Manage |
| Deploy, finish, change or remove a lab, delete a machine of a lab or change its size | Azure and Labs at Manage |
| Remove leftovers | Azure and Cleanup at Manage |

## Labs

AutomatedLab creates a lab in a resource group of its own:

| Resource | Name | |
|---|---|---|
| Resource group, virtual network | The name of the lab | The network has the subnets from the builder |
| Network security group | `nsg` | Lets in only the addresses you confirmed |
| Load balancer with a public address | `lb0`, `lbip0` | One address for the whole lab, with four ports for each machine: Remote Desktop, two for PowerShell, SSH. It is also the machines' way to the internet |
| Each machine | Its own name | With a network adapter and disks |

### Deploying

**Deploy…** first shows every resource and every setting from the builder, what the lab costs, and what is in the way: a
name that is taken, a size or an image that the region does not have, too little quota, a lock, a missing permission or a
missing ISO. When you agree, AutomatedLab does the work in a job. Installing roles can take hours.

- **Who can connect.** You enter the public addresses that may reach the machines. The one of this computer has to be
  among them, because AutomatedLab sets the machines up from here. Lab Manager proposes the address that Azure saw when
  you signed in, and asks no other service for it. A proxy or a VPN can give this computer another one. When it cannot
  reach the new machines, the job stops early and says so.
- **The password** of the administrator goes only to the job. AutomatedLab writes it into its template as plain text,
  where Azure would keep it in the history of deployments. The job turns it into a secure parameter, and also takes it
  out of the copy on this computer.
- **LabSources.** AutomatedLab keeps files for all labs of a subscription in a storage account, in the resource group
  `AutomatedLabSources`. A deployment creates it or uses the one that is there, and copies the ISOs that roles need. It
  stays when a lab is removed, and Azure bills it. SQL Server needs no ISO, because it comes with Azure's own images,
  unless its role has settings.
- **What AutomatedLab changes on every machine.** It turns off Windows Firewall and User Account Control, and stores the
  key of the LabSources storage account. Whoever administers one of the machines can read and change what is in
  LabSources.
- **Daily shutdown.** New labs are stopped every day at 02:00 in the time zone of this computer. You can change that for
  each lab. It starts to apply when the job is done, so that it does not interrupt the installation.

When a deployment stops halfway, the lab stays in the list. **Install remaining…** creates what is missing and runs the
stages again.

### Changing a lab

Modify lab adds machines, removes them and changes their size. The lab keeps its networks and domains.

- **New machines** are a job of AutomatedLab. It always describes the whole lab, which would undo what was changed since:
  delete the subnet of a VPN gateway, or reset DNS servers and rules. So the job leaves out everything that exists. The
  review checks that the network still has the subnet of each new machine, with the range that the lab defines.
- **Removals and new sizes** are a plan of Lab Manager, which also updates the definition of the lab.
- A change with both has two reviews: first removals and sizes, then the new machines.

### Removing a lab

AutomatedLab deletes whole resource groups, and finds them by a tag with the name of the lab. In a shared subscription,
that can be the lab of somebody else, and whoever may set tags can put it on any group. So AutomatedLab only gets to see
the group that the definition names. The review refuses unless all of this is true, and the job checks once more that what
is in the group is still the same:

- **The group is this lab's.** It carries the lab's ID as a tag. A lab made without Lab Manager has no ID. Then the
  definition has to name every machine and network in the group.
- **Everything in the group is the lab's.** It has the lab's tag, or Azure says that it is a part of such a machine, for
  example its disk. A name that looks right proves nothing.
- **No hybrid link uses it**, and its network has no VPN gateway. Azure would stop the deletion halfway. Remove the link
  first.
- **No lock** protects it.

What stays is the storage for LabSources, the peering in any other network that was connected with the lab, and any other
group with the tag of the lab. The review names them.

### Labs made without Lab Manager

They are shown, started, stopped and removed like the others. To add machines or to finish one, use AutomatedLab in
Windows PowerShell.

## Networks

Every change is a plan that you review first, with each value before and after, the cost, and what is in the way.

- **A plan changes only what it shows.** Subnets, rules, routes and peerings are changed one by one, so what others added
  to the same network stays.
- **Management ports are never open to everyone:** 22, 135, 445, 3389, 5985 and 5986. "Everyone" includes the tag
  `Internet`, the address ranges of Azure itself, and ranges larger than a /8. The whole security group counts: deleting
  a rule that denies something can open a port too. **Limit who can connect…** changes all these rules at once, for
  example when your own address has changed.
- **New subnets are private.** Machines in them cannot reach the internet, and Windows is not activated and gets no
  updates, until the subnet has a way out. The form for a new network offers a NAT gateway.
- **A new address range** is compared with this host, its labs and Azure. See
  [the address plan](networking.md#the-address-plan).
- **Parts of a hybrid link** are shown here, and changed on the page of the link.

The Azure networks page, Home and Capabilities show problems, most of them with a repair:

| Problem | Repair |
|---|---|
| A management port that is open to everyone | Limits it to addresses that you enter |
| A peering with only one side, or to a network that is gone | Connects the networks again, or deletes what is left |
| Two networks that do not know all addresses of each other | Brings the peering up to date |
| A private subnet with machines that cannot reach the internet | Uses the NAT gateway of the network, or creates one |
| A network with a VPN gateway whose DNS servers are not in Azure | None. These servers have to forward public names to 168.63.129.16, which only machines in Azure can reach |
| A public address or a NAT gateway that nothing uses | Deletes it |

## Machines

- **Start, stop and restart** run at once, like on this computer. Stopping gives the hardware back, so that only the
  disks are billed. A machine that was shut down from inside keeps its hardware and is still billed. The pages say so.
- **A new size** stops a running machine and starts it again. The list has only sizes that fit the machine.
- **Deleting** also deletes the network adapter, the disks, the port rules and the shutdown schedule of the machine. Lab
  Manager finds them by their IDs and never by their names.
- **Connecting** works in three ways, and the page shows which ones a machine has:

  | Way | What it needs |
  |---|---|
  | Over the internet | A rule that lets your address in |
  | Over a VPN link | A VPN gateway in the network of the machine, or in a network connected with it. You use the private address |
  | Azure Bastion | A Bastion host for the network. It opens in the Azure portal, and no port has to be open |

## Costs

Prices come from Azure's public price list, in US dollars and for a month of 730 hours. The list needs no sign-in and does
not know the discounts of your agreement. When something has no known price, the sum says "At least". Traffic, taxes and
VPN gateways are not in the costs on the Azure page.

## Leftovers

The page shows what labs left behind in the subscription. Lab Manager removes only what is proven to be from a lab of this
computer. Tags are not enough for that, because whoever may set them can copy them. So before a deployment starts, the ID
and the resource group of the lab are written down in the state folder, which only administrators can change.

| What is left | When it can be removed |
|---|---|
| The resource group of a lab without a definition here | This computer has written down that it deployed this lab to this group, and the tags of the group say the same |
| Parts a lab does not use any more: disks, network adapters, public addresses, snapshots, machines that are not in its definition | The same, nobody else could have changed the definition, and the part has the lab's tag |
| The storage for LabSources, when the subscription has no lab | Never. Labs of other people use it too. The page says which group to delete in the portal |

Everything else is shown with the reason and left alone. After a new installation of Windows, that is also what this
computer deployed before. Delete it in the Azure portal.

## Not supported

Azure Stack and the sovereign clouds, sign-in with a device code, single machines outside a lab, reservations and spot
prices.

## What to check first

Only a real subscription can show whether these work:

- Sign-in with the app registration, also in a directory where an administrator has to approve it
- Deploying, extending and removing a lab, in a job that is long enough for its token to be renewed
- PowerShell remoting from this computer to the public address of the lab
- Each kind of network change
- The setting for connecting to lab machines, when Capabilities turns it on
- Remote Desktop, SSH and the browser, started from the app while it runs as administrator
- The proposal for the public address of this computer
- A change of a lab in two steps

## For contributors

### Where the code is

| Where | What |
|---|---|
| `src/LabManager.Azure/SignIn` | The session, the stored sign-in, the browser, the token for jobs |
| `src/LabManager.Azure/Arm` | Requests to Azure Resource Manager, plans, and the executor that applies them |
| `src/LabManager.Azure/Inventory` | What is in the subscription, and what the map and the address plan get from it |
| `src/LabManager.Azure/Networking`, `Machines` | Rules, plans and diagnosis for networks, plans and operations for machines |
| `src/LabManager.Azure/Labs` | Reviews of what AutomatedLab will do, plans for machines of a lab, leftovers |
| `src/LabManager.Azure/Limits`, `Prices` | Sizes, quotas, permissions and locks, and the price list |
| `src/LabManager.Core/Builder` | The draft of a lab, its checks and the script for AutomatedLab, for both platforms. It asks Azure nothing |
| `src/LabManager.Automation/Worker/azure.ps1` | The jobs in which AutomatedLab works in Azure |
| `src/LabManager.App/Features/Azure*.cs`, `Services/Azure*.cs` | Capability checks, assistant tools, and the state that all pages share |
| `src/LabManager.App/Views/Azure*`, `Views/Lab*` | The pages and the builder |

### Plans

`ArmPlanBuilder` adds the step that the user sees and the change that is made in one call, so the two cannot differ:

```csharp
var live = await api.GetAsync(subnetId, cancellationToken); // null when it does not exist
plan.Update(subnetId, live, new JsonObject { ["properties"] = new JsonObject { ["natGateway"] = new JsonObject { ["id"] = gatewayId } } },
    [new("NAT gateway", "none", "nat-hub")]);
```

`ArmPlanExecutor` never trusts what a plan remembers. Before each step it reads the resource. If it is as wanted, there is
nothing to do. If it is as it was at the review, the change is made. In any other case the plan is out of date, and the
user reviews a new one. So a plan that was interrupted can be applied again.

- An update holds only the values that change, and the executor applies them to the resource as it is then.
- An update of a virtual network leaves out the list of subnets. Azure then keeps them all (since API version 2023-09-01)
  and would delete those that are missing from a list.
- A new subnet always sets `defaultOutboundAccess`. With API versions after 2026-03-31, Azure makes a subnet private when
  that is missing.
- `ArmTypes` has the API version of each type, and whether a deleted resource is lost for good or can be made again.

### Reading

- `AzureFeature.Inventory.Current` is what was read last. Whoever shows something from Azure calls `AzureMonitor.Watch()`,
  which reads again when that is old, and listens to `AzureMonitor.Changed`. `AzureMonitor.GetAsync` waits for a reading.
- An empty list does not mean "none". Look at `NetworksKnown`, `MachinesKnown` and `Problems` first.
- `Updated` is also raised after a reading that failed. So do not ask again just because it was: the time of the last
  attempt decides.

### Whose something is

| Tag | Where | What it says |
|---|---|---|
| `AutomatedLab` | On nearly everything AutomatedLab creates | The name of the lab, which two labs can share |
| `lab-manager-lab` | On the resource group of a lab | The ID of the lab, which is also in its definition |
| `lab-manager-host` | On the resource group of a lab | The installation of Lab Manager that deployed it |
| `lab-manager-link` | On everything a hybrid link created | Only the page of the links changes or deletes it |

Whoever may set tags can copy all of them. What is deleted needs a proof on this computer as well: the definition of the
lab, or an entry in `DeployedLabs` (`azure-labs.json` in the state folder). An entry is taken out again when the group is
gone, because somebody else can have a group of that name later.

### What the jobs do about AutomatedLab

This is from its source, versions 5.60.0 and 5.61.0.

| AutomatedLab | The job |
|---|---|
| Takes over a resource group that exists | Creates the group itself, and refuses one that is not this lab's |
| Describes the whole lab in every deployment | Leaves out what exists, and refuses what was not in the review |
| Opens ports 22, 3389, 5985 and 5986 to every address when a lab has several machines | Lets in only the confirmed addresses |
| Has the password in its template as plain text | Makes it a secure parameter and replaces the copy on this computer |
| Deletes every resource group that has the lab's name as a tag | Shows it only the group that the definition names, and compares what is in it with the review right before |
| Deletes everything whose name starts with the name of a machine | Does not use that command. A plan deletes by ID |
| Takes the newest image, also a paid edition, and does not know newer systems and sizes | Gives it the images and sizes of the review |
| Looks for switches of this host with the names of the lab's networks | Hides Hyper-V from it and refuses every change there |
| Reports harmless conditions as errors | Goes on, and says at the end which stages reported errors |

### For other features

| Need | Use |
|---|---|
| A client for the subscription | `AzureFeature.Session.GetArmClient()` |
| A price | `AzureFeature.Prices`, one line for each item, then `Estimate` |
| The map node of a virtual network, the group on the map | `AzureFeature.FindMapNetwork`, `FindMapCluster`. Null while the map does not show it |
| The job that changes a lab right now | `AzureLabPlans.ScopeOf(lab)`, compared with the scope of the job |

```csharp
App.NavigateTo("AzureNetworks", networkId);     // any network resource by its ID
App.NavigateTo("AzureNetworks", "new:network"); // a form: network, group, routes, zone
App.NavigateTo("AzureMachines", machineId);
App.NavigateTo("AzureLeftovers", groupId);
App.NavigateTo("NewLab", "azure:domain");       // in Azure, from a template: domain, web, sql, server
App.NavigateTo("ModifyLab", "lab1:lab1-SRV1");  // with a machine selected
App.NavigateTo("ModifyLab", new ModifyLabRequest("lab1", "Routing", "lab1")); // with a new machine on the network lab1
```

### Tests and sample data

- `SampleData/InMemoryArm.cs` is a subscription in memory. It is as strict as Azure where that matters: an update loses
  what it does not send, a resource in use cannot be deleted, and a change based on an old version is refused. The tests
  run against it, and the sample build shows it.
- The sample app shows other states with `--azure out`, `--azure expired`, `--azure confirm` (Azure wants a stronger sign-in)
  and `--azure none` (no app registration).
- `tools/sample-forms.ps1` opens the forms in the sample app, fills them in, and takes a picture of each and of its review.
  A new form needs one line in its table.
- The sign-in is tested with the real MSAL library against a stand-in for the sign-in service.
- The bodies of network requests are compared with Microsoft's typed models, a package that only the tests use.
- The jobs run in Windows PowerShell 5.1 with `StandIns/FakeAutomatedLab.ps1`. Where it matters, that calls the same
  cmdlets in the same order as AutomatedLab 5.60.
- No test signs in or changes anything in Azure.
