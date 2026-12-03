// Lab Manager's renderer for the lab topology graph.
//
// The layout is morpho's: LayoutEngine runs a Barnes-Hut multibody simulation in
// WebAssembly. lab-layout.js runs it once per lab and shelf-packs the lab rectangles
// (so lab boundaries never interleave); this file draws the result with lab
// boundaries, dashed network boundaries per switch, and machine cards.
//
// morpho is Copyright 2026 Google LLC, Apache License 2.0. See NOTICE.md.

import { LayoutEngine } from './vendor/force_layout.js';
import {
  CARD, SWITCH_CARD, TAB_H, boundaryHull, computeLayout, makeEngineGraph, topologyKey,
} from './lab-layout.js';

const STATE_COLOURS = {
  Running: '#2ca05a',
  Off: '#828282',
  Paused: '#dcaa28',
  Saved: '#dcaa28',
  Unknown: '#6f6f6f',
};

const TRANSITION_COLOUR = '#3c82dc';
const MISSING_COLOUR = '#ff4500';
const LAB_COLOUR = '#3a6ea5';
const BACKUP_COLOUR = '#7d7d85';

// Network boundaries use a second family of hues, distinct from the lab blue.
const NETWORK_HUES = ['#8a5cc2', '#2f9e8f', '#c24d7a', '#a88a1f', '#4f8fb8', '#b5651d'];
const NETWORK_PAD = 14;

const HEALTH_SUFFIX = {
  DuplicateOfAnotherLab: 'backup copy',
  Unknown: 'state unknown',
  NotDeployed: 'not deployed',
  PartiallyDeployed: 'partly deployed',
  NoMachinesDefined: 'no machines',
  Unreadable: 'unreadable',
};

let canvas;
let context;
let pixelRatio = 1;
let data;
let nodes = [];
let layout = null;
let lastKey = '';
let networkShapes = [];
let tethers = [];

// View transform: screen = world * scale + offset.
let scale = 1;
let offsetX = 0;
let offsetY = 0;
let viewPlaced = false;

// True until the user pans or zooms. While it holds, the view is refitted whenever the
// canvas is resized or the topology changes, so a graph first laid out while the page was
// still being measured (or while a side pane was closing) is never left tiny in a corner.
let autoFit = true;

let hoverIndex = -1;
let hoverBoundary = null;
let selectedId = '';
let animationHandle = 0;

// Screen-space card centres, kept for hit testing and the read-only inspector.
const drawX = [];
const drawY = [];

/// Boots the renderer. Rejects if morpho's WASM engine is unavailable, which the
/// host treats as a reason to fall back to its native graph.
export async function start() {
  canvas = document.getElementById('surface');
  context = canvas.getContext('2d');

  resize();
  window.addEventListener('resize', resize);

  // The window does not resize when the page's own container does (a detail pane opening,
  // the WebView getting its first real size), so watch the canvas itself.
  if (typeof ResizeObserver !== 'undefined') new ResizeObserver(() => resize()).observe(canvas);

  attachPointerHandlers();
  document.getElementById('settle').addEventListener('click', () => relayout(true));
  document.getElementById('fit').addEventListener('click', fitToView);

  // Constructing an engine over a trivial graph proves the WASM module loaded.
  // force_layout.js only logs on failure, so this is how we detect it.
  const probe = makeEngineGraph({
    cellCapacity: 1, cellCount: 1,
    cellParent: [-1], cellActive: [1],
    pinNet: [], pinCell: [], netDriverCell: [],
  });

  const probeEngine = new LayoutEngine(probe);
  probeEngine.relax(1);

  if (!Number.isFinite(probeEngine.node.x[0])) {
    throw new Error('morpho layout engine did not produce a finite position');
  }

  requestFrame();
}

/// Shows a graph. When only state, addresses or health changed, nodes stay where
/// they are and the view is untouched; a changed topology is laid out again but
/// keeps the user's zoom and pan.
export function setGraph(next) {
  data = next;
  nodes = next.nodes ?? [];

  const key = topologyKey(next);

  if (layout && key === lastKey) {
    updateStats();
    requestFrame();
    return;
  }

  lastKey = key;
  relayout(false);
}

function relayout(forceFit) {
  if (!data) return;

  layout = computeLayout(data, LayoutEngine);
  buildOverlays();

  if (!viewPlaced || forceFit || autoFit) fitToView();

  updateStats();
  requestFrame();
}

// ---------------------------------------------------------------- overlays

function hash(text) {
  let h = 0;
  for (let i = 0; i < text.length; i++) h = (h * 31 + text.charCodeAt(i)) >>> 0;
  return h;
}

function networkLabel(node) {
  const subnets = node.subnets ?? [];
  return subnets.length > 0 ? `${node.label}  ${subnets.join(', ')}` : node.label;
}

/// Hulls, tab positions and tethers depend only on the layout, so compute them once.
function buildOverlays() {
  networkShapes = layout.networks.map((net, index) => {
    const hull = boundaryHull(net.members, layout.wx, layout.wy, CARD, NETWORK_PAD);
    const top = hull.reduce((best, p) => (p.y < best.y || (p.y === best.y && p.x < best.x)) ? p : best, hull[0]);
    return {
      net,
      hull,
      colour: NETWORK_HUES[index % NETWORK_HUES.length],
      tab: { x: top.x + 14, y: top.y - 22, w: 0, h: 20 },
      id: nodes[net.nodeIndex].id,
    };
  });

  // Tab widths need a context; lab-layout is DOM-free, so measure here and then
  // stack any tabs that landed on top of each other.
  context.font = '600 11px "Segoe UI", system-ui, sans-serif';
  for (const shape of networkShapes) {
    shape.tab.w = context.measureText(networkLabel(nodes[shape.net.nodeIndex])).width + 20;
  }

  const placed = [];
  for (const shape of networkShapes) {
    let guard = 0;
    while (guard++ < 40 && placed.some(t => overlaps(t, shape.tab))) shape.tab.y -= shape.tab.h + 4;
    placed.push(shape.tab);
  }

  // A machine drawn in one lab but defined by others is tethered to each of them.
  tethers = [];
  nodes.forEach((node, index) => {
    if (node.kind !== 'machine') return;

    for (const other of (node.labs ?? []).slice(1)) {
      const group = layout.groups.find(g => g.key === other);
      if (group) tethers.push({ from: index, group });
    }
  });
}

function overlaps(a, b) {
  return a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
}

// ---------------------------------------------------------------- view

function resize() {
  pixelRatio = window.devicePixelRatio || 1;
  canvas.width = Math.floor(canvas.clientWidth * pixelRatio);
  canvas.height = Math.floor(canvas.clientHeight * pixelRatio);

  // Until the user takes the view over, the whole graph stays fitted and centred.
  if (autoFit || !viewPlaced) fitToView(false);

  requestFrame();
}

/// Scales and centres the whole graph in the canvas. A canvas that has no real size yet (the
/// WebView before its first layout) cannot be fitted: that would clamp the scale to its
/// minimum and leave the graph tiny in the top-left corner. The fit is skipped, and the next
/// resize does it. `userRequested` is the Fit button, which also takes back an earlier pan or zoom.
function fitToView(userRequested = true) {
  if (!layout || nodes.length === 0) return;

  const { x, y, w, h } = layout.bounds;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;

  if (width < 40 || height < 40) {
    viewPlaced = false;
    return;
  }

  scale = Math.max(0.05, Math.min(width / w, height / h, 1.2));
  offsetX = width / 2 - (x + w / 2) * scale;
  offsetY = height / 2 - (y + h / 2) * scale;
  viewPlaced = true;
  if (userRequested) autoFit = true;

  requestFrame();
}

const toWorldX = sx => (sx - offsetX) / scale;
const toWorldY = sy => (sy - offsetY) / scale;

// ---------------------------------------------------------------- hit testing

function nodeSize(node) {
  return node.kind === 'switch' ? SWITCH_CARD : CARD;
}

function isCard(node, index) {
  return node.kind === 'machine' || (node.kind === 'switch' && layout.loose.includes(index));
}

/// Index of the card under a client point, or -1. Boundaries are tested separately.
function hitNode(clientX, clientY) {
  if (!layout) return -1;

  const px = toWorldX(clientX);
  const py = toWorldY(clientY);

  for (let i = nodes.length - 1; i >= 0; i--) {
    if (!isCard(nodes[i], i)) continue;

    const size = nodeSize(nodes[i]);
    if (Math.abs(px - layout.wx[i]) <= size.w / 2 && Math.abs(py - layout.wy[i]) <= size.h / 2) return i;
  }

  return -1;
}

function distanceToSegment(px, py, a, b) {
  const dx = b.x - a.x, dy = b.y - a.y;
  const len2 = dx * dx + dy * dy;
  const t = len2 === 0 ? 0 : Math.max(0, Math.min(1, ((px - a.x) * dx + (py - a.y) * dy) / len2));
  return Math.hypot(px - (a.x + t * dx), py - (a.y + t * dy));
}

/// The boundary under a client point: a network tab or edge first (they are thin and
/// would otherwise be unreachable inside a lab), then a lab rectangle.
/// Returns {id, kind} or null.
function hitBoundary(clientX, clientY) {
  if (!layout) return null;

  const px = toWorldX(clientX);
  const py = toWorldY(clientY);
  const slop = 7 / scale;

  for (const shape of networkShapes) {
    const tab = shape.tab;
    if (px >= tab.x && px <= tab.x + tab.w && py >= tab.y && py <= tab.y + tab.h) {
      return { id: shape.id, kind: 'switch' };
    }

    for (let i = 0; i < shape.hull.length; i++) {
      const a = shape.hull[i];
      const b = shape.hull[(i + 1) % shape.hull.length];
      if (distanceToSegment(px, py, a, b) <= slop) return { id: shape.id, kind: 'switch' };
    }
  }

  for (const group of layout.groups) {
    if (group.nodeIndex === -1) continue;

    if (px >= group.x && px <= group.x + group.w && py >= group.y && py <= group.y + group.h) {
      return { id: nodes[group.nodeIndex].id, kind: 'lab' };
    }
  }

  return null;
}

function attachPointerHandlers() {
  let dragging = false;
  let lastX = 0;
  let lastY = 0;
  let moved = 0;
  let pressedIndex = -1;
  let pressedBoundary = null;

  canvas.addEventListener('pointerdown', event => {
    // Only the canvas pans. The HUD chips are separate elements and must keep
    // their own clicks.
    if (event.target !== canvas) return;

    pressedIndex = hitNode(event.clientX, event.clientY);
    pressedBoundary = pressedIndex === -1 ? hitBoundary(event.clientX, event.clientY) : null;
    moved = 0;
    lastX = event.clientX;
    lastY = event.clientY;

    // Pressing a card selects it; it must not drag the whole view underneath.
    if (pressedIndex !== -1) return;

    // A boundary press is a click or a pan, decided by how far the pointer travels.
    dragging = true;
    canvas.classList.add('dragging');
    canvas.setPointerCapture(event.pointerId);
  });

  canvas.addEventListener('pointermove', event => {
    const dx = event.clientX - lastX;
    const dy = event.clientY - lastY;

    // Tracked whether or not we are panning, so a press that starts on a node and
    // wanders far before returning is not mistaken for a click.
    if (dragging || pressedIndex !== -1) moved += Math.abs(dx) + Math.abs(dy);

    if (dragging) {
      // A press that has not travelled yet is still a click; only a real drag takes the view over.
      if (moved >= 4) autoFit = false;
      offsetX += dx;
      offsetY += dy;
      lastX = event.clientX;
      lastY = event.clientY;
      requestFrame();
      return;
    }

    lastX = event.clientX;
    lastY = event.clientY;

    const onCanvas = event.target === canvas;
    const index = onCanvas ? hitNode(event.clientX, event.clientY) : -1;
    const boundary = onCanvas && index === -1 ? hitBoundary(event.clientX, event.clientY) : null;

    if (index !== hoverIndex || boundary?.id !== hoverBoundary?.id) {
      hoverIndex = index;
      hoverBoundary = boundary;
      canvas.style.cursor = index !== -1 || boundary ? 'pointer' : 'grab';
      requestFrame();
    }
  });

  canvas.addEventListener('pointerup', event => {
    if (dragging) {
      dragging = false;
      canvas.classList.remove('dragging');

      if (canvas.hasPointerCapture(event.pointerId))
        canvas.releasePointerCapture(event.pointerId);
    }

    // Select only when the press and the release were on the same target, and the
    // pointer did not travel far enough to count as a drag.
    if (moved < 4) {
      let id = '';

      if (pressedIndex !== -1 && hitNode(event.clientX, event.clientY) === pressedIndex) {
        id = nodes[pressedIndex].id;
      } else if (pressedBoundary && hitBoundary(event.clientX, event.clientY)?.id === pressedBoundary.id) {
        id = pressedBoundary.id;
      }

      if (id) {
        selectedId = id;
        requestFrame();
        window.chrome?.webview?.postMessage(JSON.stringify({ type: 'nodeSelected', id }));
      }
    }

    pressedIndex = -1;
    pressedBoundary = null;
  });

  // A cancelled pointer (window losing focus mid-drag) must not leave the canvas
  // stuck in the panning state.
  canvas.addEventListener('pointercancel', () => {
    dragging = false;
    pressedIndex = -1;
    pressedBoundary = null;
    canvas.classList.remove('dragging');
  });

  canvas.addEventListener('pointerleave', () => {
    if (hoverIndex === -1 && !hoverBoundary) return;
    hoverIndex = -1;
    hoverBoundary = null;
    requestFrame();
  });

  canvas.addEventListener('wheel', event => {
    event.preventDefault();

    const factor = Math.exp(-event.deltaY * 0.0015);
    const next = Math.max(0.05, Math.min(scale * factor, 3));

    // Zoom about the pointer so the graph does not slide away under the cursor.
    const gx = (event.clientX - offsetX) / scale;
    const gy = (event.clientY - offsetY) / scale;

    autoFit = false;
    scale = next;
    offsetX = event.clientX - gx * scale;
    offsetY = event.clientY - gy * scale;

    requestFrame();
  }, { passive: false });
}

// ---------------------------------------------------------------- drawing

function requestFrame() {
  if (animationHandle) return;
  animationHandle = requestAnimationFrame(frame);
}

function frame() {
  animationHandle = 0;
  draw();
}

function roundedRect(x, y, w, h, r) {
  context.beginPath();
  context.moveTo(x + r, y);
  context.arcTo(x + w, y, x + w, y + h, r);
  context.arcTo(x + w, y + h, x, y + h, r);
  context.arcTo(x, y + h, x, y, r);
  context.arcTo(x, y, x + w, y, r);
  context.closePath();
}

/// A closed path through the hull's corners, each rounded.
function roundedPolygon(points, radius) {
  const n = points.length;
  context.beginPath();

  if (n < 3) {
    for (let i = 0; i < n; i++) i === 0 ? context.moveTo(points[i].x, points[i].y) : context.lineTo(points[i].x, points[i].y);
    context.closePath();
    return;
  }

  const mid = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });
  const start = mid(points[n - 1], points[0]);
  context.moveTo(start.x, start.y);

  for (let i = 0; i < n; i++) {
    const next = mid(points[i], points[(i + 1) % n]);
    context.arcTo(points[i].x, points[i].y, next.x, next.y, radius);
  }

  context.closePath();
}

function alpha(hex, a) {
  const value = parseInt(hex.slice(1), 16);
  return `rgba(${value >> 16 & 255}, ${value >> 8 & 255}, ${value & 255}, ${a})`;
}

function draw() {
  if (!context) return;

  context.setTransform(pixelRatio, 0, 0, pixelRatio, 0, 0);
  context.clearRect(0, 0, canvas.clientWidth, canvas.clientHeight);

  if (!layout || nodes.length === 0) return;

  const dark = matchMedia('(prefers-color-scheme: dark)').matches;
  const colours = {
    dark,
    text: dark ? '#f0f0f0' : '#1a1a1a',
    muted: dark ? 'rgba(240,240,240,0.62)' : 'rgba(26,26,26,0.6)',
    cardFill: dark ? 'rgba(58,58,60,0.97)' : 'rgba(255,255,255,0.98)',
    cardStroke: dark ? 'rgba(255,255,255,0.16)' : 'rgba(0,0,0,0.14)',
  };

  for (let i = 0; i < nodes.length; i++) {
    drawX[i] = layout.wx[i] * scale + offsetX;
    drawY[i] = layout.wy[i] * scale + offsetY;
  }

  context.save();
  context.translate(offsetX, offsetY);
  context.scale(scale, scale);

  drawLabBoundaries(colours);
  drawNetworkBoundaries(colours);
  drawRelations(colours);
  drawTethers(colours);

  for (let i = 0; i < nodes.length; i++) {
    if (nodes[i].kind === 'machine') drawMachine(i, colours);
    else if (nodes[i].kind === 'switch' && layout.loose.includes(i)) drawLooseSwitch(i, colours);
  }

  context.restore();
}

/// Line widths and dashes are given in screen pixels and converted, so boundaries
/// stay crisp at any zoom.
const px = value => value / scale;

function drawLabBoundaries(colours) {
  for (const group of layout.groups) {
    const node = group.nodeIndex === -1 ? null : nodes[group.nodeIndex];
    const backup = node?.health === 'DuplicateOfAnotherLab';
    const colour = backup ? BACKUP_COLOUR : LAB_COLOUR;
    const selected = node && node.id === selectedId;
    const hovered = node && hoverBoundary?.id === node.id;

    roundedRect(group.x, group.y, group.w, group.h, 14);
    context.fillStyle = alpha(colour, colours.dark ? 0.14 : 0.07);
    context.fill();
    context.strokeStyle = alpha(colour, selected || hovered ? 1 : 0.6);
    context.lineWidth = px(selected ? 3 : 1.5);
    context.stroke();

    // The tab carries the lab name, plus the health word when it is not healthy.
    const suffix = node && HEALTH_SUFFIX[node.health] ? `  ·  ${HEALTH_SUFFIX[node.health]}` : '';
    const label = `${group.name}${suffix}`;

    context.font = '600 13px "Segoe UI", system-ui, sans-serif';
    const tabW = Math.min(context.measureText(label).width + 22, Math.max(group.w - 8, 60));

    roundedRect(group.x + 0.5, group.y + 0.5, tabW, TAB_H - 4, 10);
    context.fillStyle = group.nodeIndex === -1 ? '#5b5b63' : colour;
    context.fill();

    context.fillStyle = '#ffffff';
    context.textAlign = 'left';
    context.textBaseline = 'middle';
    context.fillText(clip(label, tabW - 16), group.x + 11, group.y + (TAB_H - 4) / 2 + 1);
  }
}

function drawNetworkBoundaries(colours) {
  for (const shape of networkShapes) {
    const selected = shape.id === selectedId;
    const hovered = hoverBoundary?.id === shape.id;

    roundedPolygon(shape.hull, 16);
    context.fillStyle = alpha(shape.colour, colours.dark ? 0.1 : 0.06);
    context.fill();

    context.setLineDash([px(8), px(5)]);
    context.strokeStyle = alpha(shape.colour, selected || hovered ? 1 : 0.85);
    context.lineWidth = px(selected ? 3 : 1.6);
    context.stroke();
    context.setLineDash([]);

    const { tab } = shape;
    const node = nodes[shape.net.nodeIndex];

    roundedRect(tab.x, tab.y, tab.w, tab.h, 10);
    context.fillStyle = colours.dark ? 'rgba(40,40,44,0.96)' : 'rgba(255,255,255,0.96)';
    context.fill();
    context.setLineDash([px(4), px(3)]);
    context.strokeStyle = shape.colour;
    context.lineWidth = px(1.2);
    context.stroke();
    context.setLineDash([]);

    context.fillStyle = shape.colour;
    context.font = '600 11px "Segoe UI", system-ui, sans-serif';
    context.textAlign = 'left';
    context.textBaseline = 'middle';
    context.fillText(networkLabel(node), tab.x + 10, tab.y + tab.h / 2 + 0.5);
  }
}

/// One colour per domain, stable across redraws and shared by the lines, the card text and the legend.
function domainColour(name, dark) {
  const hue = (hash(name.toLowerCase()) * 7) % 360;
  return dark ? `hsl(${hue}, 65%, 66%)` : `hsl(${hue}, 60%, 38%)`;
}

/// Relationships between machines, drawn under the cards: a domain controller to each machine in
/// its domain (solid), and a parent domain's controller to a child domain's (dashed). Each line ends
/// in an arrowhead at the member's card edge.
function drawRelations(colours) {
  const relations = data?.relations ?? [];

  for (const relation of relations) {
    const a = relation.from;
    const b = relation.to;
    if (a == null || b == null || a === b) continue;

    const x1 = layout.wx[a], y1 = layout.wy[a];
    const x2 = layout.wx[b], y2 = layout.wy[b];
    const dx = x2 - x1, dy = y2 - y1;
    if (dx === 0 && dy === 0) continue;

    // Where the line enters the target card, so the arrowhead sits on its edge.
    const k = Math.min((CARD.w / 2 + 3) / Math.abs(dx || 1e-9), (CARD.h / 2 + 3) / Math.abs(dy || 1e-9));
    const tipX = x2 - dx * Math.min(k, 1);
    const tipY = y2 - dy * Math.min(k, 1);

    const colour = domainColour(relation.label || 'domain', colours.dark);

    context.save();
    context.strokeStyle = colour;
    context.fillStyle = colour;
    context.lineWidth = px(relation.kind === 'parent' ? 2.2 : 1.4);
    context.globalAlpha = 0.85;
    if (relation.kind === 'parent') context.setLineDash([px(7), px(4)]);

    context.beginPath();
    context.moveTo(x1, y1);
    context.lineTo(tipX, tipY);
    context.stroke();
    context.setLineDash([]);

    const angle = Math.atan2(tipY - y1, tipX - x1);
    const head = 9 / scale;
    context.beginPath();
    context.moveTo(tipX, tipY);
    context.lineTo(tipX - head * Math.cos(angle - 0.4), tipY - head * Math.sin(angle - 0.4));
    context.lineTo(tipX - head * Math.cos(angle + 0.4), tipY - head * Math.sin(angle + 0.4));
    context.closePath();
    context.fill();
    context.restore();
  }
}

function drawTethers(colours) {
  if (tethers.length === 0) return;

  context.setLineDash([px(3), px(4)]);
  context.strokeStyle = alpha(LAB_COLOUR, colours.dark ? 0.7 : 0.55);
  context.lineWidth = px(1.2);

  for (const { from, group } of tethers) {
    const x = Math.max(group.x + 24, Math.min(layout.wx[from], group.x + group.w - 24));
    const y = layout.wy[from] > group.y + group.h ? group.y + group.h : group.y;

    context.beginPath();
    context.moveTo(layout.wx[from], layout.wy[from]);
    context.lineTo(x, y);
    context.stroke();

    context.beginPath();
    context.arc(x, y, px(3), 0, Math.PI * 2);
    context.fillStyle = alpha(LAB_COLOUR, 0.8);
    context.fill();
  }

  context.setLineDash([]);
}

function stateColour(node) {
  if (node.missing) return MISSING_COLOUR;
  return STATE_COLOURS[node.state] ?? (node.state && node.state !== 'Unknown' ? TRANSITION_COLOUR : STATE_COLOURS.Unknown);
}

/// Power-state icon: colour plus a glyph, so state does not rest on colour alone.
function drawStateIcon(cx, cy, r, node) {
  const colour = stateColour(node);

  context.beginPath();
  context.arc(cx, cy, r, 0, Math.PI * 2);

  if (node.missing || node.state === 'Unknown') {
    context.fillStyle = node.missing ? colour : 'rgba(130,130,130,0.25)';
    context.fill();

    context.fillStyle = node.missing ? '#ffffff' : '#8a8a8a';
    context.font = `700 ${Math.round(r * 1.5)}px "Segoe UI", sans-serif`;
    context.textAlign = 'center';
    context.textBaseline = 'middle';
    context.fillText(node.missing ? '!' : '?', cx, cy + 0.5);
    return;
  }

  context.fillStyle = colour;
  context.fill();

  context.strokeStyle = '#ffffff';
  context.fillStyle = '#ffffff';
  context.lineWidth = 1.5;
  context.lineCap = 'round';

  if (node.state === 'Running') {
    context.beginPath();
    context.moveTo(cx - r * 0.25, cy - r * 0.45);
    context.lineTo(cx + r * 0.5, cy);
    context.lineTo(cx - r * 0.25, cy + r * 0.45);
    context.closePath();
    context.fill();
  } else if (node.state === 'Off') {
    context.beginPath();
    context.arc(cx, cy + 0.5, r * 0.45, -Math.PI / 2 + 0.7, -Math.PI / 2 - 0.7 + Math.PI * 2);
    context.stroke();
    context.beginPath();
    context.moveTo(cx, cy - r * 0.6);
    context.lineTo(cx, cy - r * 0.05);
    context.stroke();
  } else if (node.state === 'Paused' || node.state === 'Saved') {
    context.fillRect(cx - r * 0.4, cy - r * 0.42, r * 0.28, r * 0.84);
    context.fillRect(cx + r * 0.12, cy - r * 0.42, r * 0.28, r * 0.84);
  } else {
    // Transitional states: an open arc, read as "in progress".
    context.beginPath();
    context.arc(cx, cy, r * 0.5, 0.4, Math.PI * 1.6);
    context.stroke();
  }

  context.lineCap = 'butt';
}

function roleColours(role, dark) {
  const hue = hash(role) % 360;
  return {
    fill: dark ? `hsl(${hue}, 35%, 30%)` : `hsl(${hue}, 55%, 90%)`,
    text: dark ? `hsl(${hue}, 60%, 85%)` : `hsl(${hue}, 55%, 25%)`,
  };
}

/// Role badges as pills, "+N" for those that do not fit.
function drawRoleBadges(roles, x, y, maxRight, colours) {
  context.font = '600 10px "Segoe UI", system-ui, sans-serif';
  context.textAlign = 'left';
  context.textBaseline = 'middle';

  if (!roles || roles.length === 0) {
    context.fillStyle = colours.muted;
    context.font = '10px "Segoe UI", system-ui, sans-serif';
    context.fillText('no roles', x, y + 7);
    return;
  }

  let cursor = x;

  for (let i = 0; i < roles.length; i++) {
    const remaining = roles.length - i;
    const text = clip(roles[i], 90);
    const width = context.measureText(text).width + 12;
    const moreWidth = remaining > 1 ? context.measureText(`+${remaining - 1}`).width + 12 : 0;

    if (cursor + width + (remaining > 1 ? moreWidth + 4 : 0) > maxRight && i > 0) {
      const rest = `+${remaining}`;
      const w = context.measureText(rest).width + 12;
      roundedRect(cursor, y, w, 14, 7);
      context.fillStyle = colours.dark ? 'rgba(255,255,255,0.14)' : 'rgba(0,0,0,0.08)';
      context.fill();
      context.fillStyle = colours.text;
      context.fillText(rest, cursor + 6, y + 7.5);
      return;
    }

    const tone = roleColours(roles[i], colours.dark);
    roundedRect(cursor, y, width, 14, 7);
    context.fillStyle = tone.fill;
    context.fill();
    context.fillStyle = tone.text;
    context.fillText(text, cursor + 6, y + 7.5);
    cursor += width + 4;
  }
}

function drawMachine(index, colours) {
  const node = nodes[index];
  const cx = layout.wx[index];
  const cy = layout.wy[index];

  const x = cx - CARD.w / 2;
  const y = cy - CARD.h / 2;
  const hovered = index === hoverIndex;
  const selected = node.id === selectedId;

  context.save();

  roundedRect(x, y, CARD.w, CARD.h, 8);
  context.fillStyle = colours.cardFill;
  context.globalAlpha = node.missing ? 0.72 : 1;
  context.fill();

  context.strokeStyle = node.missing ? MISSING_COLOUR : (selected || hovered ? LAB_COLOUR : colours.cardStroke);
  context.lineWidth = px(node.missing || selected || hovered ? 2 : 1);
  if (node.unmanaged) context.setLineDash([px(4), px(3)]);
  context.stroke();
  context.setLineDash([]);

  // Power-state accent bar down the left edge.
  context.save();
  roundedRect(x, y, CARD.w, CARD.h, 8);
  context.clip();
  context.fillStyle = stateColour(node);
  context.fillRect(x, y, 4, CARD.h);
  context.restore();

  context.globalAlpha = 1;

  drawStateIcon(x + 19, y + 17, 8, node);

  context.textAlign = 'left';
  context.textBaseline = 'middle';

  context.fillStyle = colours.text;
  context.font = '600 12px "Segoe UI", system-ui, sans-serif';
  const sharedMark = (node.labs?.length ?? 0) > 1 ? `  ×${node.labs.length}` : '';
  // Domains are shown only where relationships are drawn (a lab's own view), not on the overview.
  const showDomains = (data?.relations?.length ?? 0) > 0;
  context.fillText(clip(node.label, CARD.w - 46 - (sharedMark ? 22 : 0) - (node.dc && showDomains ? 28 : 0)), x + 34, y + 17);

  // Domain controllers carry a "DC" tag in their domain's colour.
  if (showDomains && node.dc && node.domain && !sharedMark) {
    const tone = domainColour(node.domain, colours.dark);
    roundedRect(x + CARD.w - 34, y + 9, 26, 15, 7);
    context.fillStyle = tone;
    context.fill();
    context.fillStyle = colours.dark ? '#1a1a1a' : '#ffffff';
    context.font = '700 10px "Segoe UI", system-ui, sans-serif';
    context.textAlign = 'center';
    context.fillText('DC', x + CARD.w - 21, y + 17);
    context.textAlign = 'left';
  }

  if (sharedMark) {
    context.fillStyle = LAB_COLOUR;
    context.font = '600 10px "Segoe UI", system-ui, sans-serif';
    context.textAlign = 'right';
    context.fillText(`×${node.labs.length}`, x + CARD.w - 8, y + 17);
    context.textAlign = 'left';
  }

  context.fillStyle = colours.muted;
  context.font = '11px Consolas, ui-monospace, monospace';
  context.fillText(clip(node.ip ?? 'no address', CARD.w - 24), x + 12, y + 37);

  if (showDomains && node.domain) {
    context.font = '600 10px "Segoe UI", system-ui, sans-serif';
    context.fillStyle = domainColour(node.domain, colours.dark);
    context.textAlign = 'right';
    context.fillText(clip(node.domain, 60), x + CARD.w - 8, y + 37);
    context.textAlign = 'left';
  }

  drawRoleBadges(node.roles, x + 12, y + 47, x + CARD.w - 10, colours);

  context.restore();
}

function drawLooseSwitch(index, colours) {
  const node = nodes[index];
  const x = layout.wx[index] - SWITCH_CARD.w / 2;
  const y = layout.wy[index] - SWITCH_CARD.h / 2;
  const selected = node.id === selectedId;

  roundedRect(x, y, SWITCH_CARD.w, SWITCH_CARD.h, 15);
  context.fillStyle = colours.cardFill;
  context.fill();
  context.setLineDash([px(5), px(3)]);
  context.strokeStyle = selected || index === hoverIndex ? LAB_COLOUR : colours.cardStroke;
  context.lineWidth = px(selected ? 2 : 1);
  context.stroke();
  context.setLineDash([]);

  context.fillStyle = colours.text;
  context.font = '12px "Segoe UI", system-ui, sans-serif';
  context.textAlign = 'center';
  context.textBaseline = 'middle';
  context.fillText(clip(networkLabel(node), SWITCH_CARD.w - 20), layout.wx[index], layout.wy[index]);
}

/// Trims text to fit, since long role lists and names overflow easily.
function clip(text, maxWidth) {
  if (context.measureText(text).width <= maxWidth) return text;

  let result = text;
  while (result.length > 1 && context.measureText(result + '…').width > maxWidth) {
    result = result.slice(0, -1);
  }

  return result + '…';
}

/// Read-only view of the pan/zoom transform and hit testing.
///
/// Exists so the pointer behaviour can be verified by driving real events in a
/// browser rather than by reading the code. It exposes no way to mutate state.
export const inspect = {
  view: () => ({ scale, offsetX, offsetY }),
  nodeAt: (x, y) => hitNode(x, y),
  boundaryAt: (x, y) => hitBoundary(x, y),
  nodeCount: () => nodes.length,
  nodeCentre: index => ({ x: drawX[index], y: drawY[index] }),
  labRects: () => (layout?.groups ?? []).map(g => ({ name: g.name, x: g.x, y: g.y, w: g.w, h: g.h })),
  selected: () => selectedId,
};

function updateStats() {
  const counts = { lab: 0, machine: 0, switch: 0 };
  for (const node of nodes) counts[node.kind] = (counts[node.kind] ?? 0) + 1;

  document.getElementById('stats').textContent =
    `${counts.lab} labs · ${counts.machine} machines · ${counts.switch} switches · morpho layout`;

  updateDomainLegend();
}

/// A legend for the domain lines: one coloured dot per domain. Hidden when nothing is related.
function updateDomainLegend() {
  const legend = document.getElementById('domains');
  if (!legend) return;

  const names = [...new Set((data?.relations ?? []).map(r => r.label).filter(Boolean))];
  legend.hidden = names.length === 0;
  if (names.length === 0) return;

  const dark = matchMedia('(prefers-color-scheme: dark)').matches;
  legend.replaceChildren(document.createTextNode('Domain controller → member: '));

  for (const name of names) {
    const dot = document.createElement('span');
    dot.style.cssText = `display:inline-block;width:9px;height:9px;border-radius:50%;margin:0 4px 0 8px;background:${domainColour(name, dark)}`;
    legend.append(dot, document.createTextNode(name));
  }
}
