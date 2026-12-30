// Verifies the WebView-free layout logic in lab-layout.js with morpho's real engine:
// per-lab layout, shelf packing, lab rectangles that never overlap, network
// boundaries, and that a refresh with unchanged topology keeps positions.
//
//   node tools/verify-lab-layout.mjs
//
// Exits non-zero with an explanation on failure. Needs no host and no WebView.

import { resolve, dirname } from 'path';
import { fileURLToPath, pathToFileURL } from 'url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', 'src', 'LabManager.App', 'Assets', 'morpho');

// force_layout.js fetches graphs_engine/main.wasm relative to the working directory.
process.chdir(root);

const { LayoutEngine } = await import(pathToFileURL(resolve(root, 'vendor/force_layout.js')).href);
const layoutModule = await import(pathToFileURL(resolve(root, 'lab-layout.js')).href);
const {
  computeLayout, shelfPack, suggestWidth, convexHull, orderGroups, topologyKey, cardOutline, boundaryHull, wayDown,
  CARD, GATEWAY_CARD, NETWORK_PAD, SWITCH_CARD,
} = layoutModule;

const failures = [];
const check = (condition, message) => { if (!condition) failures.push(message); };

// The app hands over the networks of a machine or a gateway by index (MorphoGraphAdapter). Here they are written as ids.
const graph = (nodes, relations = []) => ({
  nodes: nodes.map(n => ({ ...n, networks: (n.networks ?? []).map(id => nodes.findIndex(other => other.id === id)) })),
  relations, pinNet: [], pinCell: [], netDriverCell: [],
});

// ---- pure pieces -----------------------------------------------------------

const items = Array.from({ length: 25 }, (_, i) => ({ id: `l${i}`, w: 200 + (i * 37 % 300), h: 120 + (i * 53 % 400) }));
const width = suggestWidth(items, 40);
const packed = shelfPack(items, width, 40);
const intersects = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

for (const a of packed) {
  for (const b of packed) {
    if (a !== b) check(!intersects(a, b), `shelfPack: ${a.id} overlaps ${b.id}`);
  }
}
check(JSON.stringify(packed) === JSON.stringify(shelfPack(items, width, 40)), 'shelfPack is not deterministic');

const hull = convexHull([{ x: 0, y: 0 }, { x: 4, y: 0 }, { x: 4, y: 4 }, { x: 0, y: 4 }, { x: 2, y: 2 }]);
check(hull.length === 4, `convexHull should drop the interior point, got ${hull.length} points`);

const order = orderGroups([
  { key: 'a', count: 2, networks: [7] },
  { key: 'b', count: 5, networks: [8] },
  { key: 'c', count: 1, networks: [7] },
]);
check(order.join() === 'b,a,c', `orderGroups should put the biggest component first and keep network-sharing labs together, got ${order}`);

// A machine of another network stands below the network, and the gateway right below that machine.
const [leaves] = wayDown(cardOutline(300, 100, { w: 560, h: 90 }), { x: 300, y: 500 },
  [{ bottom: 320, groups: [{ x: 0, w: 600 }] }], () => true, [{ x: 300, y: 240 }], 0);
check(Math.abs(leaves.x - 300) > CARD.w / 2 && Math.abs(leaves.x - 300) < CARD.w && leaves.y === 145,
  `a line should leave its network just beside the machine below, but leaves at ${leaves.x}, ${leaves.y}`);

// ---- full layout on a synthetic host ----------------------------------------

const nodes = [];
const machine = (name, lab, networks, labs = [lab]) => ({
  id: `machine:${name}`, label: name, kind: 'machine', cluster: lab, labs, networks, roles: [], state: 'Running',
});

const labNames = ['alpha', 'beta', 'gamma', 'delta-backup'];
const specs = { alpha: 12, beta: 7, gamma: 3, 'delta-backup': 0 };
for (const lab of labNames) nodes.push({ id: `lab:${lab}`, label: lab, kind: 'lab', cluster: lab });
for (const sw of ['corp', 'mgmt', 'unused']) nodes.push({ id: `switch:${sw}`, label: sw, kind: 'switch', subnets: [] });

for (const [lab, count] of Object.entries(specs)) {
  for (let i = 0; i < count; i++) {
    // 'mgmt' is shared by every lab; it must not fuse them.
    nodes.push(machine(`${lab}-${i}`, lab, i % 2 ? ['switch:corp', 'switch:mgmt'] : ['switch:mgmt']));
  }
}

nodes.push(machine('shared-vm', 'alpha', ['switch:corp'], ['alpha', 'beta']));
nodes.push({ id: 'machine:stray', label: 'stray', kind: 'machine', cluster: '(unmanaged)', labs: [], roles: [], state: 'Off' });

const data = graph(nodes);
const layout = computeLayout(data, LayoutEngine);

check(layout.groups.length === 5, `expected 4 labs + unmanaged = 5 groups, got ${layout.groups.length}`);

for (const a of layout.groups) {
  for (const b of layout.groups) {
    if (a !== b) check(!intersects(a, b), `lab rectangles ${a.name} and ${b.name} overlap`);
  }
}

nodes.forEach((n, i) => {
  if (n.kind !== 'machine') return;

  const group = layout.groups.find(g => g.key === (n.cluster === '(unmanaged)' ? '(unmanaged)' : n.cluster));
  const inside = layout.wx[i] - CARD.w / 2 >= group.x && layout.wx[i] + CARD.w / 2 <= group.x + group.w
              && layout.wy[i] - CARD.h / 2 >= group.y && layout.wy[i] + CARD.h / 2 <= group.y + group.h;
  check(inside, `${n.label} is drawn outside its lab rectangle ${group.name}`);
  check(Number.isFinite(layout.wx[i]) && Number.isFinite(layout.wy[i]), `${n.label} has a non-finite position`);
});

// No two machine cards anywhere may overlap.
const cards = nodes.map((n, i) => ({ n, i })).filter(e => e.n.kind === 'machine');
for (const a of cards) {
  for (const b of cards) {
    if (a.i < b.i) {
      const ra = { x: layout.wx[a.i], y: layout.wy[a.i], w: CARD.w, h: CARD.h };
      const rb = { x: layout.wx[b.i], y: layout.wy[b.i], w: CARD.w, h: CARD.h };
      const hit = Math.abs(ra.x - rb.x) < CARD.w && Math.abs(ra.y - rb.y) < CARD.h;
      check(!hit, `cards ${a.n.label} and ${b.n.label} overlap`);
    }
  }
}

const mgmt = layout.networks.find(n => n.name === 'mgmt');
check(mgmt && mgmt.members.length === nodes.filter(n => n.networks?.includes('switch:mgmt')).length,
  'the mgmt network should list every machine attached to it');
check(layout.loose.length === 1 && nodes[layout.loose[0]].label === 'unused', 'a switch with no machines should be loose');

const again = computeLayout(data, LayoutEngine);
check(Array.from(layout.wx).join() === Array.from(again.wx).join()
   && Array.from(layout.wy).join() === Array.from(again.wy).join(), 'layout is not deterministic');

const changed = structuredClone(data);
changed.nodes.forEach(n => { if (n.kind === 'machine') n.state = 'Off'; });
check(topologyKey(changed) === topologyKey(data), 'a state-only change must not change the topology key');

const moved = structuredClone(data);
moved.nodes.push(machine('new-vm', 'beta', []));
check(topologyKey(moved) !== topologyKey(data), 'adding a machine must change the topology key');

const rewired = structuredClone(data);
rewired.nodes.find(n => n.label === 'alpha-0').networks = [nodes.findIndex(n => n.id === 'switch:corp')];
check(topologyKey(rewired) !== topologyKey(data), 'another network of a machine must change the topology key');

// ---- Azure beside this computer ------------------------------------------------

const azure = (id, label, kind, extra) => ({ id, label, kind, platform: 'azure', labs: [], roles: [], state: 'Running', ...extra });
const hybridNodes = [
  { id: 'lab:lab1', label: 'lab1', kind: 'lab', cluster: 'lab1', platform: 'hyperv' },
  machine('lab1-DC1', 'lab1', ['switch:lab1']),
  machine('lab1-WEB1', 'lab1', ['switch:lab1']),
  { id: 'switch:lab1', label: 'lab1', kind: 'switch', platform: 'hyperv', subnets: [] },
  { id: 'hybrid:router', label: 'router1', kind: 'gateway', platform: 'hyperv', cluster: 'lab1', networks: ['switch:lab1'] },
  // The resource group, its network and one machine have the names of the lab, the switch and a machine here.
  azure('azure:rg', 'lab1', 'lab', { cluster: 'azure:rg' }),
  azure('azure:vm', 'lab1-DC1', 'machine', { cluster: 'azure:rg', networks: ['azure:vnet'] }),
  azure('azure:vnet', 'lab1', 'switch', { subnets: ['10.20.0.0/16'] }),
  azure('azure:gw', 'vpngw-lab1', 'gateway', { cluster: 'azure:rg', networks: ['azure:vnet'] }),
  azure('azure:lone', 'natgw', 'gateway', {}),
];
const at = id => hybridNodes.findIndex(n => n.id === id);
const hybrid = graph(hybridNodes, [{ from: at('hybrid:router'), to: at('azure:gw'), kind: 'tunnel', label: 'cn-lab1', state: 'Up' }]);
const two = computeLayout(hybrid, LayoutEngine);

check(layout.zones.length === 0, 'a host without Azure needs no zones');
check(two.zones.map(z => z.name).join() === 'This computer,Azure', `expected two zones, got ${two.zones.map(z => z.name)}`);
check(!intersects(two.zones[0], two.zones[1]), 'the zones overlap');
hybridNodes.forEach((n, i) => {
  const zone = two.zones[n.platform === 'azure' ? 1 : 0];
  check(two.wx[i] > zone.x && two.wx[i] < zone.x + zone.w && two.wy[i] > zone.y && two.wy[i] < zone.y + zone.h,
    `${n.id} is drawn outside its zone`);
});

check(two.groups.length === 2 && two.groups.every(g => g.name === 'lab1'), 'a lab and a resource group of one name must stay two groups');
const membersOf = id => two.networks.find(n => n.nodeIndex === at(id))?.members.map(m => hybridNodes[m].id).sort().join();
check(membersOf('switch:lab1') === 'hybrid:router,machine:lab1-DC1,machine:lab1-WEB1', `the local switch has the wrong members: ${membersOf('switch:lab1')}`);
check(membersOf('azure:vnet') === 'azure:gw,azure:vm', `the virtual network has the wrong members: ${membersOf('azure:vnet')}`);
check(two.loose.map(i => hybridNodes[i].id).join() === 'azure:lone', 'a gateway in no group should be loose');

// ---- Networks of one name --------------------------------------------------------

// Two Azure labs, each with a virtual network "vnet1". Their machines are in it because a feature linked them to it, and
// name no network themselves.
const twinNodes = ['rg1', 'rg2'].flatMap(rg => [
  azure(`azure:${rg}`, rg, 'lab', { cluster: rg }),
  ...[1, 2, 3].map(i => azure(`azure:${rg}-vm${i}`, `${rg}-VM${i}`, 'machine', { cluster: rg, networks: [`azure:${rg}-vnet1`] })),
  azure(`azure:${rg}-vnet1`, 'vnet1', 'switch', { subnets: ['10.0.0.0/16'] }),
]);
const twins = computeLayout(graph(twinNodes), LayoutEngine);

check(twins.networks.length === 2 && twins.loose.length === 0, `each lab should be in its own network, got ${twins.networks.length} networks and ${twins.loose.length} loose cards`);
for (const { nodeIndex, members } of twins.networks) {
  const rg = twinNodes[nodeIndex].id.slice(6, 9);
  const group = twins.groups.find(g => g.name === rg);
  check(members.length === 3 && members.every(m => twinNodes[m].cluster === rg), `the network of ${rg} has the wrong machines: ${members.map(m => twinNodes[m].label)}`);
  check(boundaryHull(members, twins.wx, twins.wy, CARD, NETWORK_PAD).every(p => p.x > group.x && p.x < group.x + group.w && p.y > group.y && p.y < group.y + group.h),
    `the network of ${rg} reaches out of its lab`);
}

// ---- Gateways in no group --------------------------------------------------------

// Ten labs in several rows, all behind one NAT, and most with a second network whose machines are in the way. The
// switch of Windows is behind another NAT, and both lead outside. In Azure there are only networks and gateways, so
// that half is as narrow as one card.
const loose = (id, kind, platform = 'hyperv') => ({ id, label: id, kind, platform, cluster: '', labs: [], roles: [], subnets: [], state: 'Running' });
const wayLabs = Array.from({ length: 10 }, (_, i) => `lab${i}`);
const wayNodes = [
  ...wayLabs.flatMap((lab, i) => [
    { id: `lab:${lab}`, label: lab, kind: 'lab', cluster: lab, platform: 'hyperv' },
    ...Array.from({ length: 2 + i * 5 % 7 }, (_, k) => machine(`${lab}-VM${k}`, lab, [k % 2 ? `${lab}-second` : `${lab}-net`])),
    loose(`${lab}-net`, 'switch'), loose(`${lab}-second`, 'switch'),
  ]),
  machine('agent', '(unmanaged)', ['default'], []),
  // A network of so many labs that its boundary reaches into another row, over labs that are not part of it.
  ...['lab0', 'lab1', 'lab3', 'lab7', 'lab8'].map(lab => machine(`${lab}-shared`, lab, ['shared-net'])), loose('shared-net', 'switch'),
  ...['outside', 'default', 'isolated1', 'isolated2', 'isolated3'].map(id => loose(id, 'switch')),
  ...['nat', 'windows-nat'].map(id => loose(id, 'gateway')),
  ...['vnet1', 'vnet2', 'vnet3'].map(id => loose(id, 'switch', 'azure')),
  ...['vpn1', 'vpn2', 'vpn3'].map(id => loose(id, 'gateway', 'azure')),
];
const wayIndex = id => wayNodes.findIndex(n => n.id === id);
const wayLinks = [
  ...wayLabs.map(lab => [`${lab}-net`, 'nat']), ['shared-net', 'nat'], ['outside', 'nat'], ['default', 'windows-nat'], ['outside', 'windows-nat'],
  ['vnet1', 'vpn1'], ['vnet2', 'vpn2'], ['vnet3', 'vpn3'],
];
const ways = computeLayout(
  graph(wayNodes, wayLinks.map(([network, gateway]) => ({ from: wayIndex(network), to: wayIndex(gateway), kind: 'gateway' }))), LayoutEngine);

const boxes = wayNodes.map((n, i) => ({ n, i, ...(n.kind === 'machine' ? CARD : n.kind === 'gateway' ? GATEWAY_CARD : SWITCH_CARD) }))
  .filter(b => b.n.kind === 'machine' || ways.loose.includes(b.i));
const rows = new Set(ways.groups.filter(g => !g.azure).map(g => g.y)).size;

check(rows >= 3, `this case needs at least three rows of labs, got ${rows}`);
check(ways.lines.length === wayLinks.length, `expected ${wayLinks.length} lines to gateways, got ${ways.lines.length}`);
for (const a of boxes) {
  for (const b of boxes) {
    check(a === b || Math.abs(ways.wx[a.i] - ways.wx[b.i]) >= (a.w + b.w) / 2 || Math.abs(ways.wy[a.i] - ways.wy[b.i]) >= (a.h + b.h) / 2,
      `${a.n.id} overlaps ${b.n.id}`);
  }
}
for (const { gateway, network, way } of ways.lines) {
  const name = `the line from ${wayNodes[network].id} to ${wayNodes[gateway].id}`;
  const members = ways.networks.find(n => n.nodeIndex === network)?.members ?? [];
  const foreign = ways.groups.filter(g => !g.members.some(m => members.includes(m)));
  const passed = new Set();

  for (let i = 1; i < way.length; i++) {
    const [a, b] = [way[i - 1], way[i]];
    check(Math.abs(a.x - b.x) < 0.5 || Math.abs(a.y - b.y) < 0.5, `${name} is not made of level and upright pieces`);
    const steps = Math.ceil(Math.hypot(b.x - a.x, b.y - a.y) / 2);

    for (let s = 1; s < steps; s++) {
      const x = a.x + (b.x - a.x) * s / steps, y = a.y + (b.y - a.y) * s / steps;
      for (const box of boxes) if (Math.abs(x - ways.wx[box.i]) < box.w / 2 && Math.abs(y - ways.wy[box.i]) < box.h / 2) passed.add(`behind ${box.n.id}`);
      for (const g of foreign) if (x > g.x && x < g.x + g.w && y > g.y && y < g.y + g.h) passed.add(`across ${g.name}`);
    }
  }

  check(passed.size === 0, `${name} runs ${[...passed].join(', ')}`);
}
const reach = ways.networks.find(n => n.name === 'shared-net').members.map(m => ways.groups.find(g => g.members.includes(m)).y);
check(new Set(reach).size > 1, 'the shared network should reach over several rows of labs');

// A line between the two halves makes no sense, but it must not stop the map.
const across = structuredClone(hybrid);
across.relations.push({ from: at('azure:vnet'), to: hybridNodes.length, kind: 'gateway' });
across.nodes.push(loose('local-gateway', 'gateway'));
check(computeLayout(across, LayoutEngine).lines[0]?.way.every(p => Number.isFinite(p.x) && Number.isFinite(p.y)),
  'a line from one half to the other has no way');

console.log(`ways out   : ${ways.lines.length} lines around ${rows} rows of labs, ${ways.loose.length} cards outside the groups`);
console.log(`one name   : ${twins.networks.map(n => `${n.name} in ${twinNodes[n.members[0]].cluster}: ${n.members.length}`).join(', ')}`);
console.log(`zones      : ${two.zones.map(z => `${z.name}(${Math.round(z.w)}x${Math.round(z.h)})`).join(', ')}`);
console.log(`groups     : ${layout.groups.map(g => `${g.name}(${Math.round(g.w)}x${Math.round(g.h)})`).join(', ')}`);
console.log(`networks   : ${layout.networks.map(n => `${n.name}:${n.members.length}`).join(', ')}`);
console.log(`bounds     : ${JSON.stringify(layout.bounds)}`);

if (failures.length > 0) {
  console.error('\nFAILED:');
  for (const f of failures) console.error('  - ' + f);
  process.exit(1);
}

console.log('\nOK: per-lab layout and packing behave.');
