// Verifies the WebView-free layout logic in lab-layout.js with morpho's real engine:
// per-lab layout, shelf packing, lab rectangles that never overlap, network
// membership, and that a refresh with unchanged topology keeps positions.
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
const { computeLayout, shelfPack, suggestWidth, convexHull, orderGroups, topologyKey, CARD } = layoutModule;

const failures = [];
const check = (condition, message) => { if (!condition) failures.push(message); };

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
  { key: 'a', count: 2, switches: ['x'] },
  { key: 'b', count: 5, switches: ['y'] },
  { key: 'c', count: 1, switches: ['X'] },
]);
check(order.join() === 'b,a,c', `orderGroups should put the biggest component first and keep switch-sharing labs together, got ${order}`);

// ---- full layout on a synthetic host ----------------------------------------

const nodes = [];
const machine = (name, lab, switches, labs = [lab]) => ({
  id: `machine:${name}`, label: name, kind: 'machine', cluster: lab, labs,
  switches: switches.map(s => ({ name: s, subnets: [] })), roles: [], state: 'Running',
});

const labNames = ['alpha', 'beta', 'gamma', 'delta-backup'];
const specs = { alpha: 12, beta: 7, gamma: 3, 'delta-backup': 0 };
for (const lab of labNames) nodes.push({ id: `lab:${lab}`, label: lab, kind: 'lab', cluster: lab });
for (const sw of ['corp', 'mgmt', 'unused']) nodes.push({ id: `switch:${sw}`, label: sw, kind: 'switch', subnets: [] });

for (const [lab, count] of Object.entries(specs)) {
  for (let i = 0; i < count; i++) {
    // 'mgmt' is shared by every lab; it must not fuse them.
    nodes.push(machine(`${lab}-${i}`, lab, i % 2 ? ['corp', 'mgmt'] : ['mgmt']));
  }
}

nodes.push(machine('shared-vm', 'alpha', ['corp'], ['alpha', 'beta']));
nodes.push({ id: 'machine:stray', label: 'stray', kind: 'machine', cluster: '(unmanaged)', labs: [], switches: [], roles: [], state: 'Off' });

const data = {
  cellCapacity: nodes.length, cellCount: nodes.length,
  cellParent: nodes.map(() => -1), cellActive: nodes.map(() => 1),
  pinNet: [], pinCell: [], netDriverCell: [], nodes,
};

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
check(mgmt && mgmt.members.length === nodes.filter(n => n.kind === 'machine' && n.switches.some(s => s.name === 'mgmt')).length,
  'the mgmt network should list every machine attached to it');
check(layout.loose.length === 1 && nodes[layout.loose[0]].label === 'unused', 'a switch with no machines should be loose');

const again = computeLayout(data, LayoutEngine);
check(Array.from(layout.wx).join() === Array.from(again.wx).join()
   && Array.from(layout.wy).join() === Array.from(again.wy).join(), 'layout is not deterministic');

const changed = structuredClone(data);
changed.nodes.forEach(n => { if (n.kind === 'machine') n.state = 'Off'; });
check(topologyKey(changed) === topologyKey(data), 'a state-only change must not change the topology key');

const moved = structuredClone(data);
moved.nodes.push(machine('new-vm', 'beta', ['corp']));
check(topologyKey(moved) !== topologyKey(data), 'adding a machine must change the topology key');

// ---- Azure beside this computer ------------------------------------------------

const azure = (id, label, kind, extra) => ({ id, label, kind, platform: 'azure', switches: [], labs: [], roles: [], state: 'Running', ...extra });
const hybridNodes = [
  { id: 'lab:lab1', label: 'lab1', kind: 'lab', cluster: 'lab1', platform: 'hyperv' },
  machine('lab1-DC1', 'lab1', ['lab1']),
  machine('lab1-WEB1', 'lab1', ['lab1']),
  { id: 'switch:lab1', label: 'lab1', kind: 'switch', platform: 'hyperv', subnets: [] },
  { id: 'hybrid:router', label: 'router1', kind: 'gateway', platform: 'hyperv', cluster: 'lab1', switches: [{ name: 'lab1', subnets: [] }] },
  // The resource group, its network and one machine have the names of the lab, the switch and a machine here.
  azure('azure:rg', 'lab1', 'lab', { cluster: 'azure:rg' }),
  azure('azure:vm', 'lab1-DC1', 'machine', { cluster: 'azure:rg', switches: [{ name: 'lab1', subnets: [] }] }),
  azure('azure:vnet', 'lab1', 'switch', { subnets: ['10.20.0.0/16'] }),
  azure('azure:gw', 'vpngw-lab1', 'gateway', { cluster: 'azure:rg' }),
  azure('azure:lone', 'natgw', 'gateway', {}),
];
const at = id => hybridNodes.findIndex(n => n.id === id);
const hybrid = {
  nodes: hybridNodes,
  // The gateway is attached to its network by an edge, not by name.
  netDriverCell: [at('azure:gw')], pinNet: [0], pinCell: [at('azure:vnet')],
  relations: [{ from: at('hybrid:router'), to: at('azure:gw'), kind: 'tunnel', label: 'cn-lab1', state: 'Up' }],
};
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
