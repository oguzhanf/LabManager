// Verifies that morpho's real layout engine accepts the graph MorphoGraphAdapter
// produces, and settles it into usable positions.
//
// Run from the morpho asset folder so force_layout.js finds graphs_engine/main.wasm:
//   node tools/verify-morpho-layout.mjs <graph.json>
//
// Exits non-zero with an explanation if the layout is unusable.

import { readFileSync } from 'fs';
import { pathToFileURL } from 'url';
import { resolve } from 'path';

const graphPath = process.argv[2];
if (!graphPath) {
  console.error('usage: node verify-morpho-layout.mjs <graph.json>');
  process.exit(2);
}

const engineUrl = pathToFileURL(resolve('vendor/force_layout.js')).href;
const { LayoutEngine } = await import(engineUrl);

const data = JSON.parse(readFileSync(graphPath, 'utf8'));

const graph = {
  cell: {
    capacity: Math.max(data.cellCapacity, 1),
    count: data.cellCount,
    parent: Int32Array.from(data.cellParent),
    active: Uint8Array.from(data.cellActive),
  },
  pin: {
    count: data.pinNet.length,
    net: Int32Array.from(data.pinNet),
    cell: Int32Array.from(data.pinCell),
  },
  net: {
    driverCell: Int32Array.from(data.netDriverCell),
  },
};

const engine = new LayoutEngine(graph, 1337, 0.06, 1.0, 0.12, 0.5, 64, 10, 2.4, 80.0, 1.0, 0.16);

const started = Date.now();
engine.relax(320);
const elapsed = Date.now() - started;

const x = engine.node.x;
const y = engine.node.y;
const count = data.cellCount;

const failures = [];

for (let i = 0; i < count; i++) {
  if (!Number.isFinite(x[i]) || !Number.isFinite(y[i])) {
    failures.push(`cell ${i} (${data.nodes[i]?.label}) has a non-finite position`);
  }
}

// All nodes piling onto one point means the simulation never ran.
const distinct = new Set();
for (let i = 0; i < count; i++) distinct.add(`${x[i].toFixed(2)},${y[i].toFixed(2)}`);

if (distinct.size < count * 0.9) {
  failures.push(`layout collapsed: ${distinct.size} distinct positions for ${count} cells`);
}

let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
for (let i = 0; i < count; i++) {
  minX = Math.min(minX, x[i]); maxX = Math.max(maxX, x[i]);
  minY = Math.min(minY, y[i]); maxY = Math.max(maxY, y[i]);
}

console.log(`cells      : ${count}`);
console.log(`links      : ${data.pinNet.length}`);
console.log(`relax(320) : ${elapsed} ms`);
console.log(`distinct   : ${distinct.size}`);
console.log(`extent     : x [${minX.toFixed(2)}, ${maxX.toFixed(2)}]  y [${minY.toFixed(2)}, ${maxY.toFixed(2)}]`);

// Nodes must be far enough apart that their cards do not sit on top of each other.
let minSeparation = Infinity;
for (let i = 0; i < count; i++) {
  for (let j = i + 1; j < count; j++) {
    minSeparation = Math.min(minSeparation, Math.hypot(x[i] - x[j], y[i] - y[j]));
  }
}

const span = Math.max(maxX - minX, maxY - minY);
console.log(`min gap    : ${minSeparation.toFixed(3)} (${(minSeparation / span * 100).toFixed(2)}% of span)`);

if (minSeparation < 1e-3) {
  failures.push('two cells occupy the same point, so their cards would overlap exactly');
}

// A machine should settle nearest the lab that owns it. Machines claimed by
// several labs are excluded: they are linked to every claiming lab and settle
// between them, so "nearest its own lab" is not meaningful for them. On this host
// that is most machines, because the lab1-backup-* directories redefine lab1's.
const labIndex = new Map();
data.nodes.forEach((n, i) => { if (n.kind === 'lab') labIndex.set(n.label, i); });

const labLinkCount = new Map();
for (let p = 0; p < data.pinNet.length; p++) {
  const source = data.netDriverCell[data.pinNet[p]];
  const target = data.pinCell[p];
  if (data.nodes[source]?.kind !== 'lab') continue;
  labLinkCount.set(target, (labLinkCount.get(target) ?? 0) + 1);
}

let checked = 0;
let closerToOwnLab = 0;
let shared = 0;

data.nodes.forEach((node, i) => {
  if (node.kind !== 'machine' || !labIndex.has(node.cluster)) return;

  if ((labLinkCount.get(i) ?? 0) > 1) { shared++; return; }

  const own = labIndex.get(node.cluster);
  const ownDistance = Math.hypot(x[i] - x[own], y[i] - y[own]);

  let nearest = Infinity;
  for (const [label, li] of labIndex) {
    if (label === node.cluster) continue;
    nearest = Math.min(nearest, Math.hypot(x[i] - x[li], y[i] - y[li]));
  }

  checked++;
  if (ownDistance <= nearest) closerToOwnLab++;
});

console.log(`shared     : ${shared} machines claimed by more than one lab (excluded)`);

if (checked > 0) {
  const ratio = closerToOwnLab / checked;
  console.log(`clustering : ${closerToOwnLab}/${checked} single-lab machines nearest their own lab (${(ratio * 100).toFixed(0)}%)`);

  if (ratio < 0.75) {
    failures.push(`weak clustering: only ${(ratio * 100).toFixed(0)}% of single-lab machines sit nearest their own lab`);
  }
}

if (failures.length > 0) {
  console.error('\nFAILED:');
  for (const failure of failures) console.error('  - ' + failure);
  process.exit(1);
}

console.log('\nOK: morpho laid the lab graph out successfully.');
