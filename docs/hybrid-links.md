# Hybrid links

A hybrid link is a site-to-site VPN between the network of a lab on this Hyper-V host and an Azure virtual network.
Machines on both sides then reach each other by their own addresses.

Lab Manager creates links, shows them, finds out why one does not work, repairs, changes and removes them. It also
shows links that something else made, such as AutomatedLab's `Connect-Lab`, and can take those over.

| Page | What it is for |
|---|---|
| Hybrid links | Every link with its state from both ends and its traffic, and the other connections in the subscription |
| The page of a link | Both ends with the tunnel, the checks with what they saw, settings and cost, and what belongs to the link |
| New link, Change link | The virtual network, the labs, the machine that ends the tunnel, the public address and the names. The button opens the plan |

![The page of a link that is down: both ends, and the checks with the likeliest cause first](images/hybrid-link.png)

Links that are down, not finished or on a retired gateway are also in the list on Home. The Capabilities page checks what
links need, the map shows the tunnels, and the assistant can look at links and plan changes.

## The parts of a link

| End | Parts |
|---|---|
| Azure | VPN gateway, its public IP address and the `GatewaySubnet`, a local network gateway (what Azure knows about the lab), and the connection with the shared key |
| Hyper-V | The gateway machine: a Windows Server machine in the lab that runs Routing and Remote Access (RRAS), with a VPN interface and its routes |
| Lab | A route to Azure on every machine, unless the gateway machine is its default gateway, and DNS forwarders if you want names to resolve across the link |

You can also end the tunnel on a router of your own. Lab Manager then sets up only the Azure end and exports the
settings the router needs. The shared key is not in that file. You copy it on the page of the link.

## Before you start

- **Sign in to Azure** with an account that may create VPN gateways, public IP addresses and connections in the
  resource group of the virtual network. The Capabilities page shows what the account may do.
- **Set the levels.** Creating, repairing and removing links needs Manage for Hybrid links, Azure and Guest access.
  Changing NAT or routes of this host also needs Network, and giving the gateway machine an adapter needs Machines. The
  review of a plan names the levels it needs.
- **Store a credential** for the gateway machine and the lab on the Guest access page. Scripts run through PowerShell
  Direct, so the machines need no network for that.
- **Have a Windows Server machine** (2016 or later) in the lab. One network adapter on the lab's switch is enough. A
  machine with AutomatedLab's role `Routing` is offered first. If the lab has none, the form for a link opens Modify lab
  with such a machine filled in.

## The way out

The Hyper-V end always starts the tunnel, so it works through NAT and needs no port mapping.

| This host | How the gateway machine gets out |
|---|---|
| Is a virtual machine in Azure, or has no external switch | Through the NAT of this host. If it is missing, the plan gives this host an address on the lab's switch, adds the lab to the host's one NAT network, and makes this host the default gateway of the machine |
| Has the Default Switch, and the machine is on it | Through the NAT that Windows brings with it |
| Is on a network of its own, with an external switch | Directly. In Azure this cannot work, because Azure drops packets from machines on an external switch |

Azure has to know the public address that the tunnel comes from. Lab Manager asks for it from inside the gateway
machine, at `api.ipify.org`, over three separate connections and without a proxy. It does that only when you look the
address up, diagnose a link or apply a plan. You can enter another address or a DNS name instead. If your network blocks the
service, the plan then warns that nobody has checked the way out, and goes on.

One Azure gateway needs a different address for each link, and all labs behind this host's NAT share one. So a second
lab joins the link that is there: the gateway machine gets an adapter on that lab's switch.

## Creating a link

Every change is a plan that you review first. What can fail early comes before what takes long and costs money:

1. Lab Manager writes the link down, so an unfinished one can be finished or removed.
2. The way out, if it is missing. The step is complete when the machine is seen on the internet with the planned address.
3. Routing and Remote Access in the gateway machine. This can restart it, and Windows goes on with the installation for some
   minutes after that. When somebody signs in to the machine or out of it at that time, also with a PowerShell session,
   Windows can undo the installation. Lab Manager waits until Windows is ready, and installs a second time when it was undone
   all the same.
4. In Azure: the `GatewaySubnet` (and a range for it, if the virtual network is full), the public IP address, the
   gateway, the local network gateway and the connection. A gateway often takes 45 minutes or more.
5. The VPN interface and what keeps it open, the routes of the lab machines and the DNS forwarders.
6. The tunnel connects.
7. If you want this host itself to reach Azure: its route and name rules.

The plan stops before the first change when a machine cannot be reached, the public address is another one than in the
review, or an entered key cannot be used. You can cancel at any time. Cancelling does not stop Azure from creating a
gateway. The link is then in the list as not finished, and "Finish" plans only what is missing. It uses the public
address of today and waits for a gateway that Azure is still creating.

A machine can stop answering during a step, because Windows crashes or restarts for its updates. The plan then waits for it,
for up to 20 minutes, and does the step again. If that happens a second time in the same step, the plan fails and says so.

Step 7 can be left for later, because the link works without it: when this host has opened a connection in the meantime
that the route would cut off, when nobody is connected any more to see whether the route does harm, or when it did and
was undone. The diagnosis of the link offers it again.

### The router of a lab as the gateway machine

A machine with AutomatedLab's role `Routing` can end the tunnel and stay the router of its lab. AutomatedLab only starts
Routing and Remote Access and does not set it up. Windows then says that site-to-site VPN is installed, but keeps all ports
for clients that dial in, and a tunnel ends with the error 633.

So the plan sets the service up again. This takes up to five minutes, and nothing gets through the machine during that time.
Its NAT stays, so the lab has its internet back afterwards. If clients dial in to the machine, that has to be set up again.
The review says all of this, and the diagnosis finds such a router behind a link that does not connect.

AutomatedLab turns on NAT at the adapter on an external switch. When the lab itself is on that switch and the router has no
other adapter, the NAT lets almost nothing through between the lab and Azure, although the tunnel is connected. So the plan
takes the adapter out of the NAT, and the diagnosis names it for a link that is there. A NAT that another network of the lab
needs for its way to the internet stays. The diagnosis then says which side does not reach Azure.

### What gets through the tunnel

Nothing on the way changes an address: a machine in the lab sees the address that a machine in Azure really has, and the
other way round. In one piece, packets of up to 1400 bytes fit. TCP finds that size by itself. Larger ones are sent in
pieces, and according to Microsoft, Azure's gateway does not support those. So a program that sends large UDP packets, or
`ping -l 6000`, can fail although the link is fine.

### What keeps the tunnel open

The tunnel stays up without traffic, and comes back by itself after a restart of the gateway machine or an outage. But five
minutes after the last packet from Azure, Windows closes the encrypted channel inside it, and still shows the tunnel as
connected. The next packet from the lab opens it again at once. One from Azure may not, so a machine in Azure could no longer
reach the lab.

That is why the gateway machine sends a ping to the gateway in Azure every five seconds, with a scheduled task such as
"Lab Manager keeps Azure-vnet-hub open". Azure does not have to answer. Without an answer, Windows still closes the channel, and
the next ping opens it again. The task goes when the link is removed. For a link that something else made, the diagnosis says
when nothing keeps it open, and a repair adds the task.

### When Windows crashes in the gateway machine

Now and then, Windows Server 2025 crashes when the tunnel comes up again, for example after a start of its VPN service or a
change of its interface. The error is in its driver `wanarp.sys`, which carries the traffic of such interfaces (stop code 0x50).
In a test, this happened once in 48 restarts of the service. Windows restarts by itself, and the tunnel is back after two to
three minutes. A plan waits for the machine and goes on, and the diagnosis says that the machine could not be looked at.

The machines of the test had the version of the evaluation ISO (26100.1742) without updates. Whether updates or another version
of Windows Server avoid it was not tried.

### Networks that share the gateway

A virtual network can share its gateway with networks that are peered with it, such as the one of a lab in Azure. The link
then reaches them as well: the VPN interface and the machines of the lab get routes to their ranges. The page of the link
names them. When a network starts to share the gateway later, the diagnosis finds the missing routes and repairs them.

Both sides of the peering have to be set for this: the network of the link allows it, and the other network does it. If
only the first is set, machines in the other network have no way back to the lab, and the diagnosis says which peering to
change. If the other side cannot be read, the link does not count as reaching that network, and routes that are there stay.

Route tables and security groups in the peered networks are not looked at, and names in them are not set up.

### Public addresses in Azure

A virtual network can have a range that is not private, such as 20.0.0.0/8. With a route to it, the lab no longer reaches
the owners of these addresses on the internet, because that traffic goes into the tunnel. Everybody who may change the
virtual network, or one that shares its gateway, can add such a range.

So the review of a new or a changed link names the range and the network that has it. A repair never starts to use one:
the diagnosis says that it is there, and that is all. The route of this host follows the same rule, and the exported
settings for a router of your own leave the range out.

### What blocks a plan

- Address ranges overlap: the lab, the virtual network, networks that are peered with it, and the other links of the
  gateway. This also stops a repair that would change routes.
- The public address is private, unknown, or changes from request to request.
- The machine is not Windows Server 2016 or later, or has no way out and none can be set up.
- The virtual network has a policy-based or ExpressRoute gateway.
- The account may not create what the link needs.
- The other links of the gateway cannot be read, so nobody knows whether their addresses fit.
- The definition of a linked lab is damaged, or somebody besides administrators can change it. It decides which traffic
  goes to Azure, so it is not used then. The link can still be removed.
- Something else has made a resource or a VPN interface with a name that the link needs.

### Gateway size and cost

| Size | Links | Throughput | Encryption |
|---|---|---|---|
| Basic | 10 | 100 Mbps | Azure's default. The key exchange uses Diffie-Hellman group 2 (1024 bit), which is weak today. Meant for development and tests |
| VpnGw1AZ | 30 | 650 Mbps | Set by Lab Manager: AES-256, SHA-256, group 14, GCM-AES-256 |

A gateway costs money from its creation until it is removed, used or not. The plan shows the estimated price of a
month, from Azure's public price list for the region of the virtual network. When the list does not answer within 10
seconds, the plan uses list prices of one region and day, and says which. The price of a gateway covers 10 links. The
plan of a further one shows what that costs.

Azure has retired the sizes `VpnGw1` to `VpnGw5` without `AZ`. They keep running, but Azure refuses every change to them
and to their links. A plan that has to change something moves the gateway first. With a Standard public IP that is a
change of size. With a Basic one it is Microsoft's migration in three phases: the address stays the same, the links are
down for up to 10 minutes, and the last phase cannot be undone. Lab Manager runs it only when the gateway works and
still has its address.

## Diagnosis

The diagnosis looks at both ends, runs one check for each cause, and shows what it saw. When Windows is trying to connect at
that moment, it waits up to two minutes for the result, because only that tells why an attempt fails.

| Check | Finds | Can be repaired |
|---|---|---|
| Azure end | A gateway, connection or local network gateway that is gone or failed | Yes |
| VPN gateway | A failed state, a retired size, a gateway that Windows cannot connect to | The first two |
| GatewaySubnet | A security group or an unsupported route table on it | Yes |
| Gateway machine | It is off, gone, or has no address in a linked lab network | The last one |
| Way to the internet | No default gateway, no NAT for the lab, no address of this host in the lab, an external switch in Azure | The first three |
| Public address | It changed since Azure was told, also while Windows still shows the tunnel as connected, changes all the time, or a DNS name leads elsewhere | The first one |
| VPN service | Routing and Remote Access is missing, off, stopped, was never set up for tunnels, has NAT on the adapter in the lab, or does not start by itself | Yes |
| VPN interface | It is missing, disabled, connects to another address, disconnects without traffic, or nothing keeps it open | Yes |
| Connection settings | IKEv1, only Azure may start the tunnel, policy-based traffic selectors | Yes |
| UDP 500 and 4500 | No answer from Azure, and where the packets stop: in the machine or on this host, in this host's network in Azure, or behind it | No |
| Encryption settings | The two ends have no settings in common | Yes |
| Shared key | The keys differ, or the link uses AutomatedLab's built-in key | Yes |
| Definition of the lab | It is damaged, or somebody besides administrators can change it | No. For the second, "Lab definitions" on the Capabilities page shows what can be done |
| Overlapping ranges | Two ranges that share addresses | Only when no lab uses one of them any more |
| Address ranges | A range missing from the local network gateway or the VPN interface, a network that shares the gateway since, or a lab that was built again with another network | Yes |
| Public addresses in Azure | A range that is not private and that the link does not use | No. Change the link if the lab should use it |
| Networks that share the gateway | A peered network that is allowed to use the gateway and does not | No. The other side of the peering has to change |
| Routes of the lab machines | Machines that send traffic for Azure elsewhere | Yes |
| Routes and rules in Azure | A route table or security group that keeps the two sides apart | Yes. It can be there on purpose, so look at the plan |
| Name resolution | A forwarder that is missing or wrong, a DNS server that is off, blocked or does not answer | The first two |
| DNS servers of the virtual network | A virtual network that only asks the lab. Azure then cannot maintain the gateway when the tunnel is down | No |
| This host's own way to Azure | A route or name rule that is missing on this host | Yes |

NAT on the way out is normal and never a finding. A tunnel that is up proves that the ports, the keys and the encryption settings fit.
What could not be looked at is listed with the reason. The diagnosis never says "no problem" without saying that.

A repair starts from what is really there. If someone resized the gateway or added a range in Azure, a repair of
something else does not undo that.

## Whose link it is

Labs on other hosts often have the same names and ranges, so those prove nothing. Lab Manager changes a link only when

- it made the link or took it over, so it is written down, or
- a machine of a lab here, with the role `Routing`, has a VPN interface to the gateway of the link. The machine is asked
  again before every plan. While its VPN service is stopped, its phone book tells.

Every other connection is only shown, and its page says why.

In Azure, the tag `lab-manager-link` with the name of the link says what belongs to it. A resource without that tag, or
with the name of another link, is neither changed nor deleted, unless the link was taken over with it. The plan names it
and what it costs.

## Links made with Connect-Lab

`Connect-Lab` (checked in AutomatedLab 5.60.0) asks for a gateway size that Azure no longer creates. Two things about links
that it made earlier should change:

- **The shared key.** All of them have the same one, and it is in AutomatedLab's source. The diagnosis offers a new one.
- **The gateway.** It has a retired size and a Basic public IP. The plan for a new key includes the migration.

A repair takes the link over: Lab Manager writes it down and marks its Azure resources.

## Removing a link

The plan deletes what belongs to the link and nothing else, and starts with what costs money. You type the name of the
link to confirm.

- The gateway is deleted only when this link or `Connect-Lab` created it and nothing else uses it. If another link in
  Lab Manager uses it, it belongs to that link from then on. If it stays, the plan says what it keeps costing.
- Routes, forwarders and DNS settings that someone changed after the link was made stay as they are. A route of this host
  into the tunnel that the link did not make stays too, and the plan names it.
- Routing and Remote Access stays installed, because other machines can use it. An adapter that was taken out of its NAT stays
  out.
- If the link has set up the way to the internet for the gateway machine, that stays too. The plan says so, and names what to
  delete when nothing else needs it: the address and the NAT of this host, and the default gateway in the machine. If another
  link in Lab Manager needs it, it belongs to that link from then on.
- A machine that is off or cannot be reached keeps its part. The plan names it.
- A removal that stopped halfway is in the list as partly removed. "Finish removal" goes on with what is left.

A resource group in which something has the tag `lab-manager-link` should not be deleted before the link is removed.

## Security

- The shared key is 40 random letters and digits, unless you enter one. The job makes it, sets it in Azure and reads
  it back from there when it needs it again. It is never written to a file, a log or a command line.
- PowerShell can log parameters, in a machine and on this host. So the key goes to the gateway machine encrypted, for a
  key pair that the machine makes for this one time and deletes afterwards.
- Scripts are fixed text, and names and addresses reach them as data. Each script checks that it runs in the intended
  machine by its id, because a name can be given to another machine.
- What Lab Manager knows about links is in the administrators-only state folder. A record that someone else could have
  written is not used, because it decides what a removal deletes.
- A link that this host only seems to have is never changed. See "Whose link it is".

## For developers

`src/LabManager.Hybrid` has no user interface. Its parts:

| Folder or class | Content |
|---|---|
| `Model` | Links as data, and `LinkFacts`: everything read from both ends at one moment. A part that could not be read has the reason instead of a value |
| `Cloud` | Azure. `AzureReader` uses the SDK's types, and brings a saved sign-in back with the first use. `AzureWriter` changes JSON as it was read, because the SDK drops properties it does not know, and Azure deletes a subnet that an update of its network leaves out |
| `Machines` | The scripts for machines, and the public address |
| `Diagnosis` | `LinkDiagnoser` turns facts into checks. It reads nothing itself |
| `Plans` | `LinkPlanner` compares a link as it should be with the facts. Creating, changing and repairing are the same comparison. `RemovalPlanner` plans the removal, and `LinkPlanExecutor` applies plans of the kind `hybrid.link` |
| `Storage` | One file for each link. It is written before a plan changes anything and again when all is done, so what an interrupted plan left behind is known |
| `LinkService` | The one entry for pages, capability checks and assistant tools |
| `LinkForm` | What goes with what in the form for a link, without its controls |
| `LinkCapabilities`, `LinkMap`, `LinkAddresses`, `LinkAttention`, `LinkTools` | What the feature adds to the Capabilities page, the map, the address plan, Home and the assistant |

The pages are `Views/Link*` in `src/LabManager.App`. `LinkActions` has what can be done to a link, once for all pages.
In a sample build, `SampleData/HybridBackend.cs` answers for the machines and adds the links to the made-up subscription of
the Azure pages. So the pages show what the real reader, diagnosis and planner make of it.

Tests run plans in `SimulatedWorld`: Azure behind a real `ArmClient`, this host and its machines in memory. Its tunnel
comes up only when both ends really fit, so a test that ends with a connected tunnel has checked the key, the addresses,
the encryption and the way out. `LinkRepairTests` breaks a working link in every way that a plan can repair.

Where it meets the rest of the app:

- `HybridFeature` connects it with `AzureFeature`: the sign-in, the price list (`AzureLinkPrices`), and the nodes and groups
  of Azure on the map. The capabilities depend on the sign-in, so they are checked again when it changes.
- The address plan calls a virtual network `azure:` and its id in lower case. `LinkAddresses` joins it to this host.
- `AzureTags.Link` is the tag that marks the resources of a link.
