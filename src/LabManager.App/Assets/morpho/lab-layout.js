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
//
// What runs in Azure gets a zone of its own to the right of this computer, so a VPN
// tunnel between the two is a line from one side to the other. An Azure resource group
// is laid out like a lab, a virtual network like a switch.
//
// A gateway in no group has a line to each network it joins. These gateways have one row
// below the groups, and the networks they lead to have the next. The lines go around the
// groups, so none runs behind another card. LabGraphLayout.cs has its own rows for that.

export const CARD = { w: 168, h: 66 };
export const SWITCH_CARD = { w: 156, h: 44 };
export const GATEWAY_CARD = { w: 156, h: 44 };
export const LAB_PAD = 30;
export const TAB_H = 28;
export const GAP = 40;
export const ZONE_PAD = 30;
export const ZONE_TITLE_H = 40;
export const ZONE_GAP = 190;

/// How far the boundary of a network is from its cards.
export const NETWORK_PAD = 14;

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

/// The corners of a card.
export function cardOutline(x, y, size) {
  const hw = size.w / 2, hh = size.h / 2;
  return [{ x: x - hw, y: y - hh }, { x: x + hw, y: y - hh }, { x: x + hw, y: y + hh }, { x: x - hw, y: y + hh }];
}

/// The lowest point of an outline at x.
function bottomAt(outline, x) {
  let y = -Infinity;
  outline.forEach((a, i) => {
    const b = outline[(i + 1) % outline.length];
    if (a.x !== b.x && x >= Math.min(a.x, b.x) && x <= Math.max(a.x, b.x)) y = Math.max(y, a.y + (x - a.x) / (b.x - a.x) * (b.y - a.y));
  });
  return y;
}

/// The way of a line from the boundary of a network down to a gateway below the groups. It goes through the gaps
/// between the groups: behind a card or across another group it would look as if it belonged to them.
///
/// shelves: the rows of groups, top down, [{bottom, groups: [{x, y, w, h}]}]. isMine says which groups the network is
/// in, cards are the centres of everything in a group. lane moves the line a little, so that the lines of two
/// gateways do not lie on each other.
export function wayDown(outline, gateway, shelves, isMine, cards, lane) {
  const own = shelves.findLastIndex(s => s.groups.some(isMine));
  const below = shelf => shelf.bottom + GAP / 2 + lane;
  const nearest = (xs, x) => xs.reduce((best, each) => Math.abs(each - x) < Math.abs(best - x) ? each : best);
  const way = [{ x: gateway.x, y: gateway.y }];
  let x = gateway.x;

  // From the gateway upwards, past each shelf that lies between.
  for (const shelf of shelves.slice(own + 1).reverse()) {
    const { groups } = shelf;
    const gaps = groups.map(g => g.x - GAP / 2 + lane);
    gaps.push(groups.at(-1).x + groups.at(-1).w + GAP / 2 + lane);
    const gap = nearest(gaps, x);
    way.unshift({ x: gap, y: below(shelf) }, { x, y: below(shelf) });
    x = gap;
  }

  // It leaves the network where nothing is in the way. A network of several labs can reach over other groups.
  const shelf = shelves[own];
  const left = Math.min(...outline.map(p => p.x)) + 24;
  const right = Math.max(...outline.map(p => p.x)) - 24;
  const exits = Array.from({ length: Math.floor((right - left) / 4) + 1 }, (_, i) => left + i * 4);
  if (x > left && x < right) exits.push(x);
  const others = shelves.flatMap(s => s.groups).filter(g => !isMine(g));
  const free = exits.filter(at => {
    const y = bottomAt(outline, at);
    return !cards.some(c => Math.abs(c.x - at) < CARD.w / 2 + 8 && c.y + CARD.h / 2 > y && c.y - CARD.h / 2 < shelf.bottom)
        && !others.some(g => at > g.x - 8 && at < g.x + g.w + 8 && g.y + g.h > y && g.y < shelf.bottom);
  });
  const exit = nearest(free.length > 0 ? free : exits, x);
  way.unshift({ x: exit, y: bottomAt(outline, exit) }, { x: exit, y: below(shelf) }, { x, y: below(shelf) });

  return withoutStops(way);
}

/// Leaves out points on the way that change nothing.
function withoutStops(way) {
  const isSame = (a, b) => Math.abs(a - b) < 0.5;
  return way.filter((p, i) => i === 0 || i === way.length - 1
    || !(isSame(way[i - 1].x, p.x) && isSame(p.x, way[i + 1].x)) && !(isSame(way[i - 1].y, p.y) && isSame(p.y, way[i + 1].y)));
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
const UNGROUPED_AZURE = '(azure)';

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

const isAzure = node => node.platform === 'azure';

/// For each switch, by node index: the machines and gateways attached to it. A machine
/// names its switches; a gateway may also be linked to one by an edge. Only nodes of the
/// same platform count, because a virtual network can have the name of a local switch.
function findNetworkMembers(data, nodes) {
  const members = new Map();
  nodes.forEach((n, i) => {
    if (n.kind !== 'switch') return;

    const name = n.label.toLowerCase();
    members.set(i, new Set(nodes.flatMap((m, mi) =>
      (m.kind === 'machine' || m.kind === 'gateway') && isAzure(m) === isAzure(n)
      && (m.switches ?? []).some(s => s.name.toLowerCase() === name) ? [mi] : [])));
  });

  (data.pinCell ?? []).forEach((cell, pin) => {
    const driver = data.netDriverCell[data.pinNet[pin]];
    for (const [network, other] of [[driver, cell], [cell, driver]]) {
      if (members.has(network) && nodes[other].kind === 'gateway') members.get(network).add(other);
    }
  });

  return members;
}

/// Computes every node's world position and the lab/network boundaries.
///
/// Returns:
///   wx, wy    Float64Array by node index (centres); labs and switches get the centre
///             of their tab / card
///   zones     [{name, x, y, w, h}] - this computer and Azure; empty without Azure
///   groups    [{key, name, nodeIndex, azure, x, y, w, h, members}] - lab rectangles
///   networks  [{nodeIndex, name, members}] - switches with at least one machine
///   loose     node indices of switches with no machine and gateways in no group
///             (drawn as cards in rows)
///   lines     [{gateway, network, way: [{x, y}]}] - from gateways in no group to their networks
///   bounds    {x, y, w, h} of everything
export function computeLayout(data, LayoutEngine) {
  const nodes = data.nodes ?? [];
  const wx = new Float64Array(nodes.length);
  const wy = new Float64Array(nodes.length);

  // By cluster, not by name: a resource group can have the name of a lab.
  const groupNode = new Map();
  nodes.forEach((n, i) => { if (n.kind === 'lab') groupNode.set(n.cluster || n.label, i); });

  const membersByKey = new Map();
  for (const key of groupNode.keys()) membersByKey.set(key, []);

  nodes.forEach((n, i) => {
    if (n.kind !== 'machine' && n.kind !== 'gateway') return;

    // A machine is drawn in exactly one lab: its primary one (the adapter's parent).
    const key = groupNode.has(n.cluster) ? n.cluster
      : n.kind === 'gateway' ? null
      : isAzure(n) ? UNGROUPED_AZURE : UNMANAGED;
    if (key === null) return;
    if (!membersByKey.has(key)) membersByKey.set(key, []);
    membersByKey.get(key).push(i);
  });

  const groups = [];
  for (const [key, members] of membersByKey) {
    const nodeIndex = groupNode.get(key) ?? -1;
    const laid = layOutGroup(members, nodes, LayoutEngine);
    groups.push({
      key,
      name: nodeIndex !== -1 ? nodes[nodeIndex].label : key === UNMANAGED ? 'Unmanaged VMs' : 'In no group',
      nodeIndex,
      azure: nodeIndex !== -1 ? isAzure(nodes[nodeIndex]) : key === UNGROUPED_AZURE,
      members,
      laid,
      w: laid.w,
      h: laid.h,
    });
  }

  // Networks: every switch with machines gets a boundary; the rest are cards.
  const networks = [];
  const loose = [];
  for (const [nodeIndex, members] of findNetworkMembers(data, nodes)) {
    // One that is only attached to a gateway outside all groups has nothing to be drawn around.
    const drawn = [...members].filter(m => groupNode.has(nodes[m].cluster) || nodes[m].kind === 'machine');
    if (drawn.length > 0) networks.push({ nodeIndex, name: nodes[nodeIndex].label, members: drawn });
    else loose.push(nodeIndex);
  }
  nodes.forEach((n, i) => { if (n.kind === 'gateway' && !groupNode.has(n.cluster)) loose.push(i); });

  const boundaries = new Map(networks.map(n => [n.nodeIndex, n.members]));
  const joins = (data.relations ?? []).filter(r => r.kind === 'gateway').map(r => ({ network: r.from, gateway: r.to }));
  const lines = [];

  // ---- One zone, or two side by side ----

  const hasAzure = nodes.some(isAzure);
  const zones = [];
  const ways = [];
  const ordered = [];
  let left = 0, right = 0, bottom = 0;

  for (const azure of [false, true]) {
    const own = groups.filter(g => g.azure === azure);
    const ownLoose = loose.filter(i => isAzure(nodes[i]) === azure);
    if (own.length === 0 && ownLoose.length === 0) continue;

    const originX = left + (hasAzure ? ZONE_PAD : 0);
    const originY = hasAzure ? ZONE_TITLE_H + ZONE_PAD : 0;
    const size = placeZone(own, ownLoose, originX, originY);
    ordered.push(...size.ordered);

    right = Math.max(right, originX + size.w);
    bottom = Math.max(bottom, originY + size.h);

    if (hasAzure) {
      zones.push({ name: azure ? 'Azure' : 'This computer', azure, x: left, y: 0, w: size.w + 2 * ZONE_PAD, h: ZONE_TITLE_H + size.h + 2 * ZONE_PAD });
      left += size.w + 2 * ZONE_PAD + ZONE_GAP;
    }
  }

  for (const zone of zones) {
    right = Math.max(right, zone.x + zone.w);
    bottom = Math.max(bottom, zone.y + zone.h);
  }

  // Zones side by side look like two halves of one picture when they are equally high.
  for (const zone of zones) zone.h = bottom;

  function placeZone(own, ownLoose, originX, originY) {
    const order = orderGroups(own.map(g => ({
      key: g.key,
      count: g.members.length,
      switches: [...new Set(g.members.flatMap(m => (nodes[m].switches ?? []).map(s => s.name)))],
    })));
    const byKey = new Map(own.map(g => [g.key, g]));
    const sorted = order.map(k => byKey.get(k));

    const items = sorted.map(g => ({ id: g.key, w: g.w, h: g.h }));
    const packed = shelfPack(items, suggestWidth(items, GAP), GAP);
    const shelves = [];
    let w = 0, h = 0;

    sorted.forEach((g, index) => {
      const slot = packed[index];
      if (index === 0 || slot.y !== packed[index - 1].y) shelves.push({ bottom: 0, groups: [] });
      shelves.at(-1).groups.push(g);
      shelves.at(-1).bottom = Math.max(shelves.at(-1).bottom, originY + slot.y + g.h);

      g.x = originX + slot.x; g.y = originY + slot.y;
      w = Math.max(w, slot.x + g.w);
      h = Math.max(h, slot.y + g.h);

      g.members.forEach((nodeIndex, i) => {
        wx[nodeIndex] = g.x + g.laid.local[i].x;
        wy[nodeIndex] = g.y + g.laid.local[i].y;
      });

      if (g.nodeIndex !== -1) {
        wx[g.nodeIndex] = g.x + 80;
        wy[g.nodeIndex] = g.y + TAB_H / 2;
      }

      delete g.laid;
    });

    // Below the groups: the gateways of no group, then the networks without machines.
    const card = { w: Math.max(SWITCH_CARD.w, GATEWAY_CARD.w), h: Math.max(SWITCH_CARD.h, GATEWAY_CARD.h) };
    const step = card.w + GAP / 2;
    let top = h + (h > 0 ? GAP * 1.5 : 0);
    let next = card.w / 2;

    const place = (nodeIndex, x) => {
      wx[nodeIndex] = originX + x;
      wy[nodeIndex] = originY + top + card.h / 2;
      w = Math.max(w, x + card.w / 2);
      h = Math.max(h, top + card.h);
      next = x + step;
    };

    // A row that is never broken. Each card goes where its lines lead, as far as its neighbours leave room.
    const placeRow = (row, leadsTo) => {
      next = card.w / 2;
      row.map(nodeIndex => {
        const xs = leadsTo(nodeIndex);
        return { nodeIndex, x: xs.length > 0 ? xs.reduce((sum, x) => sum + x, 0) / xs.length - originX : Number.MAX_VALUE };
      })
        .sort((a, b) => a.x - b.x)
        .forEach(({ nodeIndex, x }) => place(nodeIndex, x === Number.MAX_VALUE ? next : Math.max(next, x)));
    };

    const middleOf = members => (Math.min(...members.map(m => wx[m])) + Math.max(...members.map(m => wx[m]))) / 2;
    const isJoined = nodeIndex => joins.some(j => j.network === nodeIndex);
    const gateways = ownLoose.filter(i => nodes[i].kind === 'gateway');
    const empty = ownLoose.filter(i => nodes[i].kind === 'switch');

    if (gateways.length > 0) {
      placeRow(gateways, i => joins.filter(j => j.gateway === i && boundaries.has(j.network)).map(j => middleOf(boundaries.get(j.network))));
      top += card.h + GAP;
    }

    placeRow(empty.filter(isJoined), i => joins.filter(j => j.network === i).map(j => wx[j.gateway]));

    // Networks without a line follow in the same row and may need more.
    const width = Math.max(w, card.w);
    for (const nodeIndex of empty.filter(i => !isJoined(i))) {
      if (next > card.w / 2 && next + card.w / 2 > width) {
        next = card.w / 2;
        top += card.h + GAP / 2;
      }
      place(nodeIndex, next);
    }

    ways.push({ shelves, gateways, cards: sorted.flatMap(g => g.members).map(i => ({ x: wx[i], y: wy[i] })) });
    return { w, h, ordered: sorted };
  }

  // ---- Lines to the gateways of no group, when everything has its place ----

  for (const { shelves, gateways, cards } of ways) {
    gateways.sort((a, b) => wx[a] - wx[b]).forEach((gateway, i) => {
      // Each gateway has a lane of its own in the gaps.
      const lane = (i - (gateways.length - 1) / 2) * Math.min(7, 28 / gateways.length);
      const x = wx[gateway];

      for (const { network } of joins.filter(j => j.gateway === gateway)) {
        const members = boundaries.get(network) ?? [];
        const isMine = group => group.members.some(m => members.includes(m));
        const middle = wy[gateway] + GATEWAY_CARD.h / 2 + GAP / 2 + lane;

        // Not above the gateway: a network without machines, or one of the other zone.
        const way = shelves.some(s => s.groups.some(isMine))
          ? wayDown(boundaryHull(members, wx, wy, CARD, NETWORK_PAD), { x, y: wy[gateway] - GATEWAY_CARD.h / 2 }, shelves, isMine, cards, lane)
          : withoutStops([
            { x, y: wy[gateway] + GATEWAY_CARD.h / 2 }, { x, y: middle }, { x: wx[network], y: middle },
            { x: wx[network], y: wy[network] - (members.length > 0 ? 0 : SWITCH_CARD.h / 2) },
          ]);
        lines.push({ network, gateway, way });
      }
    });
  }

  // A switch with a boundary sits where the boundary's label will be, near its members.
  for (const network of networks) {
    wx[network.nodeIndex] = Math.min(...network.members.map(m => wx[m]));
    wy[network.nodeIndex] = Math.min(...network.members.map(m => wy[m])) - CARD.h;
  }

  // Network boundaries extend beyond the cards; make room in the bounds.
  const margin = 40;
  return {
    wx, wy, zones, groups: ordered, networks, loose, lines,
    bounds: { x: -margin, y: -margin - (hasAzure ? 0 : 24), w: right + 2 * margin, h: bottom + 2 * margin + (hasAzure ? 0 : 24) },
  };
}

/// A key that changes only when the picture's structure changes (which nodes, which
/// lab and switch memberships, which links). State, addresses and health are
/// excluded, so a refresh that only changes those keeps every node where it is.
export function topologyKey(data) {
  return JSON.stringify([
    (data.nodes ?? []).map(n => [n.id, n.kind, n.platform, n.cluster, n.labs, (n.switches ?? []).map(s => s.name)]),
    data.pinNet, data.pinCell, data.netDriverCell,
  ]);
}
