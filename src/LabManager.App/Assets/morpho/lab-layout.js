// Pure layout logic for the lab topology graph: no DOM, no canvas, no WebView.
//
// Kept apart from lab-renderer.js so it can be loaded and checked under node
// (tools/verify-lab-layout.mjs). morpho's LayoutEngine is passed in rather than
// imported, for the same reason.
//
// Strategy: lay out each lab's machines on their own with morpho, then shelf-pack
// the lab rectangles. One simulation over the whole host lets labs sprawl into each
// other, and a switch shared by two labs pulls them together. Per-lab layout plus
// packing gives each lab a rectangle that no other lab enters, so lab boundaries
// cannot interleave. Switches are not simulated: their boundary is drawn around the
// machines attached to them. ShelfPacker.cs mirrors shelfPack/suggestWidth.

export const CARD = { w: 168, h: 66 };
export const SWITCH_CARD = { w: 150, h: 34 };
export const LAB_PAD = 30;
export const TAB_H = 28;
export const GAP = 40;

/// Places items left to right in the order given, starting a new shelf when the next
/// would pass maxWidth. Returns [{id, x, y, w, h}] in the same order.
export function shelfPack(items, maxWidth, gap) {
  const placed = [];
  let x = 0, y = 0, shelf = 0;

  for (const item of items) {
    if (x > 0 && x + item.w > maxWidth) {
      y += shelf + gap;
      x = 0;
      shelf = 0;
    }

    placed.push({ id: item.id, x, y, w: item.w, h: item.h });
    x += item.w + gap;
    shelf = Math.max(shelf, item.h);
  }

  return placed;
}

/// A shelf width giving a roughly 16:10 arrangement, never narrower than the widest item.
export function suggestWidth(items, gap) {
  if (items.length === 0) return 0;

  let area = 0, widest = 0;
  for (const i of items) {
    area += (i.w + gap) * (i.h + gap);
    widest = Math.max(widest, i.w);
  }

  return Math.max(widest, Math.sqrt(area * 1.6));
}

/// Andrew's monotone chain. Returns the hull counter-clockwise (in screen terms:
/// clockwise on a y-down canvas), without repeating the first point.
export function convexHull(points) {
  const pts = points
    .map(p => ({ x: p.x, y: p.y }))
    .sort((a, b) => a.x - b.x || a.y - b.y);

  if (pts.length <= 2) return pts;

  const cross = (o, a, b) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

  const lower = [];
  for (const p of pts) {
    while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], p) <= 0) lower.pop();
    lower.push(p);
  }

  const upper = [];
  for (let i = pts.length - 1; i >= 0; i--) {
    const p = pts[i];
    while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], p) <= 0) upper.pop();
    upper.push(p);
  }

  lower.pop();
  upper.pop();
  return lower.concat(upper);
}

/// The hull around a set of cards, padded by pad on every side.
export function boundaryHull(indices, wx, wy, size, pad) {
  const corners = [];
  const hw = size.w / 2 + pad;
  const hh = size.h / 2 + pad;

  for (const i of indices) {
    corners.push({ x: wx[i] - hw, y: wy[i] - hh }, { x: wx[i] + hw, y: wy[i] - hh },
                 { x: wx[i] + hw, y: wy[i] + hh }, { x: wx[i] - hw, y: wy[i] + hh });
  }

  return convexHull(corners);
}

/// Pushes cards apart until none overlap. morpho lays out points, not rectangles.
/// xs/ys are card centres and are modified in place.
export function separateCards(xs, ys, size, padding = 14, maxPasses = 400) {
  const needX = size.w + padding;
  const needY = size.h + padding;
  const n = xs.length;

  for (let pass = 0; pass < maxPasses; pass++) {
    let worst = 0;

    for (let i = 0; i < n; i++) {
      for (let j = i + 1; j < n; j++) {
        let dx = xs[j] - xs[i];
        let dy = ys[j] - ys[i];

        const overlapX = needX - Math.abs(dx);
        const overlapY = needY - Math.abs(dy);
        if (overlapX <= 0 || overlapY <= 0) continue;

        // Coincident cards have no direction to separate along; pick one deterministically.
        if (dx === 0 && dy === 0) { dx = 1; dy = 0.5; }

        // Push along whichever axis needs the least movement, damped so opposing
        // corrections in a dense cluster settle instead of oscillating.
        if (overlapX / needX < overlapY / needY) {
          const push = (dx >= 0 ? 1 : -1) * overlapX * 0.55 / 2;
          xs[i] -= push; xs[j] += push;
          worst = Math.max(worst, overlapX);
        } else {
          const push = (dy >= 0 ? 1 : -1) * overlapY * 0.55 / 2;
          ys[i] -= push; ys[j] += push;
          worst = Math.max(worst, overlapY);
        }
      }
    }

    if (worst < 0.5) break;
  }
}

/// Orders lab groups so labs that share a switch sit next to each other (their
/// network boundary then spans neighbours rather than the whole canvas). Components
/// of the shares-a-switch relation come largest first; inside one, bigger labs first.
/// groups: [{key, count, switches: string[]}] -> keys in order. Deterministic.
export function orderGroups(groups) {
  const parent = new Map(groups.map(g => [g.key, g.key]));
  const find = k => {
    while (parent.get(k) !== k) { parent.set(k, parent.get(parent.get(k))); k = parent.get(k); }
    return k;
  };

  const owner = new Map();
  for (const g of groups) {
    for (const s of g.switches) {
      const name = s.toLowerCase();
      if (owner.has(name)) parent.set(find(g.key), find(owner.get(name)));
      else owner.set(name, g.key);
    }
  }

  const components = new Map();
  for (const g of groups) {
    const root = find(g.key);
    if (!components.has(root)) components.set(root, []);
    components.get(root).push(g);
  }

  const byBigger = (a, b) => b.count - a.count || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0);
  const list = [...components.values()].map(members => ({
    members: members.sort(byBigger),
    total: members.reduce((sum, m) => sum + m.count, 0),
  }));

  list.sort((a, b) => b.total - a.total || byBigger(a.members[0], b.members[0]));
  return list.flatMap(c => c.members.map(m => m.key));
}

/// Shapes the adapter's payload into the struct-of-arrays object LayoutEngine reads.
export function makeEngineGraph(data) {
  return {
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
}

const UNMANAGED = '(unmanaged)';

/// Lays one lab's machines out with morpho. Returns centre coordinates relative to
/// the group's own origin, plus the group size.
function layOutGroup(machines, nodes, LayoutEngine) {
  const count = machines.length;
  const xs = new Array(count).fill(0);
  const ys = new Array(count).fill(0);

  if (count > 1) {
    // Machines on a common switch are linked (a star per switch), so morpho pulls
    // each network's machines together. Switches themselves are not cells.
    const bySwitch = new Map();
    machines.forEach((nodeIndex, local) => {
      for (const s of nodes[nodeIndex].switches ?? []) {
        const key = s.name.toLowerCase();
        if (!bySwitch.has(key)) bySwitch.set(key, []);
        bySwitch.get(key).push(local);
      }
    });

    const pinNet = [], pinCell = [], netDriver = [];
    for (const members of bySwitch.values()) {
      for (let m = 1; m < members.length; m++) {
        pinNet.push(netDriver.length);
        pinCell.push(members[m]);
        netDriver.push(members[0]);
      }
    }

    const engine = new LayoutEngine(
      makeEngineGraph({
        cellCapacity: count, cellCount: count,
        cellParent: new Array(count).fill(-1), cellActive: new Array(count).fill(1),
        pinNet, pinCell, netDriverCell: netDriver,
      }),
      1337,      // fixed seed: the same topology lays out the same way every time
      0.25,      // repulsion
      1.0,       // wire force
      0.08,      // velocity decay
      0.5,       // theta
      64, 10,
      3.0,       // link distance, widened for card-shaped nodes
      80.0, 1.0,
      0.04);     // gravity, just enough to keep unlinked machines together

    engine.relax(320);

    const rawX = Array.from(engine.node.x).slice(0, count);
    const rawY = Array.from(engine.node.y).slice(0, count);

    // Scale so a typical pair of neighbours ends up about a card apart.
    const nearest = [];
    for (let i = 0; i < count; i++) {
      let best = Infinity;
      for (let j = 0; j < count; j++) {
        if (i !== j) best = Math.min(best, Math.hypot(rawX[i] - rawX[j], rawY[i] - rawY[j]));
      }
      if (Number.isFinite(best)) nearest.push(best);
    }

    nearest.sort((a, b) => a - b);
    const median = nearest[Math.floor(nearest.length / 2)] || 1;
    const k = Math.max(30, Math.min(CARD.w * 1.2 / median, 200));

    for (let i = 0; i < count; i++) {
      xs[i] = Number.isFinite(rawX[i]) ? rawX[i] * k : i * (CARD.w + 20);
      ys[i] = Number.isFinite(rawY[i]) ? rawY[i] * k : 0;
    }

    separateCards(xs, ys, CARD);
  }

  let minX = 0, maxX = 0, minY = 0, maxY = 0;
  if (count > 0) {
    minX = Math.min(...xs); maxX = Math.max(...xs);
    minY = Math.min(...ys); maxY = Math.max(...ys);
  }

  const local = machines.map((_, i) => ({
    x: LAB_PAD + CARD.w / 2 + (xs[i] - minX),
    y: TAB_H + LAB_PAD + CARD.h / 2 + (ys[i] - minY),
  }));

  return {
    local,
    w: count === 0 ? CARD.w + 2 * LAB_PAD : (maxX - minX) + CARD.w + 2 * LAB_PAD,
    h: count === 0 ? TAB_H + 2 * LAB_PAD : (maxY - minY) + CARD.h + 2 * LAB_PAD + TAB_H,
  };
}

/// Computes every node's world position and the lab/network boundaries.
///
/// Returns:
///   wx, wy    Float64Array by node index (centres); labs and switches get the centre
///             of their tab / card
///   groups    [{key, name, nodeIndex, x, y, w, h, members}] - lab rectangles
///   networks  [{nodeIndex, name, members}] - switches with at least one machine
///   loose     node indices of switches with no machine (drawn as cards in a row)
///   bounds    {x, y, w, h} of everything
export function computeLayout(data, LayoutEngine) {
  const nodes = data.nodes ?? [];
  const wx = new Float64Array(nodes.length);
  const wy = new Float64Array(nodes.length);

  const labIndexByName = new Map();
  nodes.forEach((n, i) => { if (n.kind === 'lab') labIndexByName.set(n.label, i); });

  const membersByKey = new Map();
  for (const [name] of labIndexByName) membersByKey.set(name, []);

  nodes.forEach((n, i) => {
    if (n.kind !== 'machine') return;

    // A machine is drawn in exactly one lab: its primary one (the adapter's parent).
    const key = labIndexByName.has(n.cluster) ? n.cluster : UNMANAGED;
    if (!membersByKey.has(key)) membersByKey.set(key, []);
    membersByKey.get(key).push(i);
  });

  const groups = [];
  for (const [key, members] of membersByKey) {
    const laid = layOutGroup(members, nodes, LayoutEngine);
    groups.push({
      key,
      name: key === UNMANAGED ? 'Unmanaged VMs' : key,
      nodeIndex: labIndexByName.has(key) ? labIndexByName.get(key) : -1,
      members,
      laid,
      w: laid.w,
      h: laid.h,
    });
  }

  const order = orderGroups(groups.map(g => ({
    key: g.key,
    count: g.members.length,
    switches: [...new Set(g.members.flatMap(m => (nodes[m].switches ?? []).map(s => s.name)))],
  })));

  const byKey = new Map(groups.map(g => [g.key, g]));
  const ordered = order.map(k => byKey.get(k));

  const items = ordered.map(g => ({ id: g.key, w: g.w, h: g.h }));
  const packed = shelfPack(items, suggestWidth(items, GAP), GAP);

  let right = 0, bottom = 0;

  ordered.forEach((g, index) => {
    const slot = packed[index];
    g.x = slot.x; g.y = slot.y;
    right = Math.max(right, slot.x + g.w);
    bottom = Math.max(bottom, slot.y + g.h);

    g.members.forEach((nodeIndex, i) => {
      wx[nodeIndex] = slot.x + g.laid.local[i].x;
      wy[nodeIndex] = slot.y + g.laid.local[i].y;
    });

    if (g.nodeIndex !== -1) {
      wx[g.nodeIndex] = slot.x + 80;
      wy[g.nodeIndex] = slot.y + TAB_H / 2;
    }

    delete g.laid;
  });

  // Networks: every switch with machines gets a boundary; the rest sit in a row below.
  const networks = [];
  const loose = [];

  nodes.forEach((n, i) => {
    if (n.kind !== 'switch') return;

    const name = n.label.toLowerCase();
    const members = [];
    nodes.forEach((m, mi) => {
      if (m.kind === 'machine' && (m.switches ?? []).some(s => s.name.toLowerCase() === name)) members.push(mi);
    });

    if (members.length > 0) networks.push({ nodeIndex: i, name: n.label, members });
    else loose.push(i);
  });

  const perRow = Math.max(1, Math.floor(Math.max(right, SWITCH_CARD.w) / (SWITCH_CARD.w + GAP / 2)));
  const rowTop = bottom + (bottom > 0 ? GAP * 1.5 : 0);

  loose.forEach((nodeIndex, i) => {
    wx[nodeIndex] = SWITCH_CARD.w / 2 + (i % perRow) * (SWITCH_CARD.w + GAP / 2);
    wy[nodeIndex] = rowTop + SWITCH_CARD.h / 2 + Math.floor(i / perRow) * (SWITCH_CARD.h + GAP / 2);
    right = Math.max(right, wx[nodeIndex] + SWITCH_CARD.w / 2);
    bottom = Math.max(bottom, wy[nodeIndex] + SWITCH_CARD.h / 2);
  });

  // Network boundaries extend beyond the cards; make room in the bounds.
  const margin = 40;
  return {
    wx, wy, groups: ordered, networks, loose,
    bounds: { x: -margin, y: -margin - 24, w: right + 2 * margin, h: bottom + 2 * margin + 24 },
  };
}

/// A key that changes only when the picture's structure changes (which nodes, which
/// lab and switch memberships, which links). State, addresses and health are
/// excluded, so a refresh that only changes those keeps every node where it is.
export function topologyKey(data) {
  return JSON.stringify([
    (data.nodes ?? []).map(n => [n.id, n.kind, n.cluster, n.labs, (n.switches ?? []).map(s => s.name)]),
    data.pinNet, data.pinCell, data.netDriverCell,
  ]);
}
