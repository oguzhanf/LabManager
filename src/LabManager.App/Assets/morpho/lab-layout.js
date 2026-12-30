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
// below the groups, and the networks they lead to have the next. LabGraphLayout.cs has its
// own rows for that. Tunnels and these lines run through the gaps between the groups: behind
// a card or across another group they would look as if they belonged to it.

import { LINE_GAP, findWay, orderOf, withoutStops } from './lab-ways.js';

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

/// The name of a network.
export const NAME_H = 20;

/// The label of a tunnel. Between this computer and Azure each one has a row of its own.
export const LABEL_H = 26;
const LABEL_STEP = LABEL_H + 10;

/// How far lines side by side are from each other.
const LANE = 14;

/// Between two networks of a lab that have nothing in common.
const PART_GAP = 24;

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
export const cardOutline = (x, y, { w, h }) => cornersOf({ x0: x - w / 2, y0: y - h / 2, x1: x + w / 2, y1: y + h / 2 });

const cornersOf = ({ x0, y0, x1, y1 }) => [{ x: x0, y: y0 }, { x: x1, y: y0 }, { x: x1, y: y1 }, { x: x0, y: y1 }];

/// Where the name of a network begins: above the left end of its upper edge.
export function nameSpot(hull) {
  const top = hull.reduce((best, p) => p.y < best.y || (p.y === best.y && p.x < best.x) ? p : best);
  return { x: top.x + 14, y: top.y - NAME_H - 2 };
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

/// Orders lab groups so labs that share a network sit next to each other (its
/// boundary then spans neighbours rather than the whole canvas). Components of
/// the shares-a-network relation come largest first; inside one, bigger labs first.
/// groups: [{key, count, networks: number[]}] -> keys in order. Deterministic.
export function orderGroups(groups) {
  const parent = new Map(groups.map(g => [g.key, g.key]));
  const find = k => {
    while (parent.get(k) !== k) { parent.set(k, parent.get(parent.get(k))); k = parent.get(k); }
    return k;
  };

  const owner = new Map();
  for (const g of groups) {
    for (const network of g.networks) {
      if (owner.has(network)) parent.set(find(g.key), find(owner.get(network)));
      else owner.set(network, g.key);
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

/// Lays one lab's machines out. Returns centre coordinates relative to the group's own origin, plus the group size.
///
/// Networks that have no machine in common, also not through others, are laid out one by one and packed on shelves.
/// In one simulation they push each other into opposite corners, and most of the lab is empty.
function layOutGroup(machines, nodes, LayoutEngine) {
  if (machines.length === 0) return { local: [], w: CARD.w + 2 * LAB_PAD, h: TAB_H + 2 * LAB_PAD };

  // Around the cards of each part is the boundary of its networks, and above it the name of one.
  const name = NAME_H + 2;
  const parts = connectedParts(machines, nodes).map((members, id) => {
    const { xs, ys } = relax(members, nodes, LayoutEngine);
    const [left, top] = [Math.min(...xs), Math.min(...ys)];
    return {
      id, members, xs: xs.map(x => x - left), ys: ys.map(y => y - top),
      w: Math.max(...xs) - left + CARD.w + 2 * NETWORK_PAD, h: Math.max(...ys) - top + CARD.h + 2 * NETWORK_PAD + name,
    };
  });

  const slots = packWide(parts);
  const at = new Map();
  parts.forEach(({ members, xs, ys }, p) => members.forEach((machine, i) => at.set(machine, {
    x: LAB_PAD + slots[p].x + xs[i] + CARD.w / 2,
    y: TAB_H + LAB_PAD + slots[p].y + ys[i] + CARD.h / 2,
  })));

  return {
    local: machines.map(m => at.get(m)),
    w: Math.max(...slots.map(s => s.x + s.w)) + 2 * (LAB_PAD - NETWORK_PAD),
    h: Math.max(...slots.map(s => s.y + s.h)) + TAB_H + 2 * (LAB_PAD - NETWORK_PAD) - name,
  };
}

/// Shelves that are about twice as wide as high together, so that two parts stand side by side.
function packWide(parts) {
  const widest = Math.max(...parts.map(p => p.w));
  const wide = slots => Math.max(...slots.map(s => s.x + s.w), 2 * Math.max(...slots.map(s => s.y + s.h)));
  let width = -PART_GAP;
  return parts.map(p => shelfPack(parts, Math.max(widest, width += p.w + PART_GAP), PART_GAP)).reduce((best, slots) => wide(slots) < wide(best) ? slots : best);
}

/// The machines that are in the same networks, directly or through others. The largest part first.
function connectedParts(machines, nodes) {
  const partOf = new Map();
  let parts = [];

  for (const machine of machines) {
    const networks = nodes[machine].networks ?? [];
    const joined = [...new Set(networks.map(n => partOf.get(n)).filter(part => part))];
    const part = { members: [...joined.flatMap(p => p.members), machine], networks: [...joined.flatMap(p => p.networks), ...networks] };
    parts = [...parts.filter(p => !joined.includes(p)), part];
    part.networks.forEach(n => partOf.set(n, part));
  }

  return parts.map(p => p.members.sort((a, b) => a - b)).sort((a, b) => b.length - a.length || a[0] - b[0]);
}

/// Lets morpho place machines, without any overlapping.
function relax(machines, nodes, LayoutEngine) {
  const count = machines.length;
  const xs = new Array(count).fill(0);
  const ys = new Array(count).fill(0);

  if (count > 1) {
    // Machines in a common network are linked (a star per network), so morpho pulls
    // them together. Networks themselves are not cells.
    const byNetwork = new Map();
    machines.forEach((nodeIndex, local) => {
      for (const network of nodes[nodeIndex].networks ?? []) {
        if (!byNetwork.has(network)) byNetwork.set(network, []);
        byNetwork.get(network).push(local);
      }
    });

    const pinNet = [], pinCell = [], netDriver = [];
    for (const members of byNetwork.values()) {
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

  return { xs, ys };
}

const isAzure = node => node.platform === 'azure';

export const cardSize = node => node.kind === 'machine' ? CARD : node.kind === 'gateway' ? GATEWAY_CARD : SWITCH_CARD;

/// The tunnels to draw, in the order of the ways that computeLayout finds for them.
export const tunnelsOf = data => (data.relations ?? []).filter(r => r.kind === 'tunnel' && r.from !== r.to);

/// For each network, by node index: the machines and gateways in it. Which those are was decided
/// before (LabGraph.FindNetworks), never by name: two networks can have the same one.
function findNetworkMembers(nodes) {
  const members = new Map(nodes.flatMap((n, i) => n.kind === 'switch' ? [[i, []]] : []));
  nodes.forEach((n, i) => (n.networks ?? []).forEach(network => members.get(network).push(i)));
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
///   tunnels   [{way: [{x, y}], label: {x, y}}] - one for each of tunnelsOf(data), with the middle of its label
///   bounds    {x, y, w, h} of everything
///
/// widthOf says how wide the label of a tunnel and the name of a network are, because this file cannot measure text.
export function computeLayout(data, LayoutEngine, widthOf = { tunnel: () => 160, network: () => 120 }) {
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
  for (const [nodeIndex, members] of findNetworkMembers(nodes)) {
    // One that is only attached to a gateway outside all groups has nothing to be drawn around.
    const drawn = members.filter(m => groupNode.has(nodes[m].cluster) || nodes[m].kind === 'machine');
    if (drawn.length > 0) networks.push({ nodeIndex, name: nodes[nodeIndex].label, members: drawn });
    else loose.push(nodeIndex);
  }
  nodes.forEach((n, i) => { if (n.kind === 'gateway' && !groupNode.has(n.cluster)) loose.push(i); });

  const boundaries = new Map(networks.map(n => [n.nodeIndex, n.members]));
  const joins = (data.relations ?? []).filter(r => r.kind === 'gateway').map(r => ({ network: r.from, gateway: r.to }));
  const tunnels = tunnelsOf(data);

  // ---- One zone, or two side by side ----

  const hasAzure = nodes.some(isAzure);
  const zones = [];
  const rooms = [];
  let left = 0, right = 0, bottom = 0;

  // Between the zones there is room for the widest label, and on both sides of it for a lane of each tunnel.
  const between = tunnels.filter(t => isAzure(nodes[t.from]) !== isAzure(nodes[t.to]));
  const gap = Math.max(ZONE_GAP, ...between.map(t => widthOf.tunnel(t) + 2 * LANE * (between.length + 1)));

  for (const azure of [false, true]) {
    const own = groups.filter(g => g.azure === azure);
    const ownLoose = loose.filter(i => isAzure(nodes[i]) === azure);
    if (own.length === 0 && ownLoose.length === 0) continue;

    const originX = left + (hasAzure ? ZONE_PAD : 0);
    const originY = hasAzure ? ZONE_TITLE_H + ZONE_PAD : 0;
    const size = placeZone(own, ownLoose, originX, originY);
    const room = { azure, groups: size.ordered, loose: ownLoose, zone: null };
    rooms.push(room);

    right = Math.max(right, originX + size.w);
    bottom = Math.max(bottom, originY + size.h);

    if (hasAzure) {
      room.zone = { name: azure ? 'Azure' : 'This computer', azure, x: left, y: 0, w: size.w + 2 * ZONE_PAD, h: ZONE_TITLE_H + size.h + 2 * ZONE_PAD };
      zones.push(room.zone);
      left += size.w + 2 * ZONE_PAD + gap;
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
      networks: [...new Set(g.members.flatMap(m => nodes[m].networks ?? []))],
    })));
    const byKey = new Map(own.map(g => [g.key, g]));
    const sorted = order.map(k => byKey.get(k));

    const items = sorted.map(g => ({ id: g.key, w: g.w, h: g.h }));
    const packed = shelfPack(items, suggestWidth(items, GAP), GAP);
    let w = 0, h = 0;

    sorted.forEach((g, index) => {
      const slot = packed[index];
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

    return { w, h, ordered: sorted };
  }

  const { lines, tunnels: tunnelWays } = findLines({ nodes, wx, wy, rooms, networks, joins, tunnels, widthOf });

  // A switch with a boundary sits where the boundary's label will be, near its members.
  for (const network of networks) {
    wx[network.nodeIndex] = Math.min(...network.members.map(m => wx[m]));
    wy[network.nodeIndex] = Math.min(...network.members.map(m => wy[m])) - CARD.h;
  }

  // Network boundaries extend beyond the cards; make room in the bounds.
  const margin = 40;
  return {
    wx, wy, zones, groups: rooms.flatMap(r => r.groups), networks, loose, lines, tunnels: tunnelWays,
    bounds: { x: -margin, y: -margin - (hasAzure ? 0 : 24), w: right + 2 * margin, h: bottom + 2 * margin + (hasAzure ? 0 : 24) },
  };
}

/// The ways of all lines, when everything has its place.
function findLines({ nodes, wx, wy, rooms, networks, joins, tunnels, widthOf }) {
  const groups = rooms.flatMap(r => r.groups);
  const groupOf = new Map(groups.flatMap(g => g.members.map(m => [m, g])));
  const membersOf = new Map(networks.map(n => [n.nodeIndex, n.members]));
  const roomOf = index => rooms.find(r => r.azure === isAzure(nodes[index]));
  const used = [];

  const rect = (x, y, { w, h }, more = 0) => ({ x0: x - w / 2 - more, y0: y - h / 2 - more, x1: x + w / 2 + more, y1: y + h / 2 + more });
  const cardRect = (index, more) => rect(wx[index], wy[index], cardSize(nodes[index]), more);
  const groupRect = (g, more) => rect(g.x + g.w / 2, g.y + g.h / 2, g, more);
  const nameRects = networks.map(({ nodeIndex, members }) => {
    const { x, y } = nameSpot(boundaryHull(members, wx, wy, CARD, NETWORK_PAD));
    return { groups: members.map(m => groupOf.get(m)), rect: { x0: x, y0: y, x1: x + widthOf.network(nodes[nodeIndex]), y1: y + NAME_H } };
  });

  /// What a line ends at: the boundary of a network, the rectangle of a group, or a card.
  /// sides says how far from the middle of a side a line may leave a card.
  function endOf(index, sides) {
    const members = membersOf.get(index);
    const group = groups.find(g => g.nodeIndex === index);

    if (!members && !group) {
      const [x, y] = [wx[index], wy[index]];
      return {
        x, y, card: index, groups: groupOf.has(index) ? [groupOf.get(index)] : [], outline: cardOutline(x, y, cardSize(nodes[index])), around: cornersOf(cardRect(index, LANE)),
        xs: [0, ...sides.x].flatMap(d => [x - d, x + d]), ys: [0, ...sides.y].flatMap(d => [y - d, y + d]),
        cost: (atX, atY, isUpright) => {
          const beside = isUpright ? Math.abs(atX - x) : Math.abs(atY - y);
          return beside <= Math.max(1, ...isUpright ? sides.x : sides.y) ? beside : Infinity;
        },
      };
    }

    const [outline, around] = [0, LANE].map(more => members ? boundaryHull(members, wx, wy, CARD, NETWORK_PAD + more) : cornersOf(groupRect(group, more)));
    const box = { x0: Math.min(...outline.map(p => p.x)), x1: Math.max(...outline.map(p => p.x)), y0: Math.min(...outline.map(p => p.y)), y1: Math.max(...outline.map(p => p.y)) };
    // Along each side, and on both sides between the cards and the boundary.
    const every = (from, to) => {
      const step = Math.max(LANE, (to - from) / 20);
      return [from + NETWORK_PAD / 2, to - NETWORK_PAD / 2, ...Array.from({ length: Math.max(1, Math.floor((to - from) / step) - 1) }, (_, i) => from + (i + 1) * step)];
    };
    // Not at a corner, which is round.
    const isOnSide = (at, from, to) => at > from + LANE - 1 && at < to - LANE + 1;
    return {
      x: (box.x0 + box.x1) / 2, y: (box.y0 + box.y1) / 2, groups: members ? members.map(m => groupOf.get(m)) : [group], outline, around,
      xs: every(box.x0, box.x1), ys: every(box.y0, box.y1),
      cost: (x, y, isUpright) => (isUpright ? isOnSide(x, box.x0, box.x1) : isOnSide(y, box.y0, box.y1)) ? 0 : Infinity,
    };
  }

  /// The way from one end to another in the same zone, or to a point at the edge of the zone.
  function wayIn(room, from, to, net) {
    const { zone } = room;
    const own = new Set([...from.groups, ...to.groups ?? []]);
    const cards = [...own].flatMap(g => g.members).concat(room.loose).filter(i => i !== from.card && i !== to.card);

    // Lines are possible through both ends, in the gaps between the groups, beside the cards, and beside other lines.
    const xs = [...from.xs, ...to.xs ?? []].map(at => ({ at, weight: 1 }));
    const ys = [...from.ys, ...to.ys ?? []].map(at => ({ at, weight: 1 }));
    const beside = ({ x0, y0, x1, y1 }, distances) => {
      for (const [distance, weight] of distances) {
        xs.push({ at: x0 - distance, weight }, { at: x1 + distance, weight });
        ys.push({ at: y0 - distance, weight }, { at: y1 + distance, weight });
      }
    };
    room.groups.forEach(g => beside(groupRect(g), [[GAP / 2, 1]]));
    // Not on the boundary of a network, which is NETWORK_PAD away from its cards.
    cards.forEach(i => beside(cardRect(i), [[NETWORK_PAD + 8, 1.05], [NETWORK_PAD / 2, 1.3]]));
    for (const other of used) {
      if (other.net !== net) other.way.forEach(p => beside({ x0: p.x, y0: p.y, x1: p.x, y1: p.y }, [[LINE_GAP + 2, 1.1]]));
    }

    const blocked = [
      ...room.groups.filter(g => !own.has(g)).map(g => groupRect(g, 4)),
      ...cards.map(i => cardRect(i, 6)),
      // Titles and names.
      ...[...own].map(g => ({ x0: g.x, y0: g.y, x1: g.x + Math.min(g.w / 2, 200), y1: g.y + TAB_H })),
      ...nameRects.filter(name => name.groups.some(g => own.has(g))).map(name => name.rect),
      ...zone ? [{ x0: zone.x, y0: zone.y, x1: zone.x + 180, y1: zone.y + ZONE_TITLE_H }] : [],
    ];

    const isInside = (at, start, length) => !zone || at > start + 6 && at < start + length - 6;
    const way = findWay({
      xs: [...xs.filter(l => isInside(l.at, zone?.x, zone?.w)), ...to.edge === undefined ? [] : [{ at: to.edge, weight: 1 }]],
      ys: ys.filter(l => isInside(l.at, zone?.y, zone?.h)),
      blocked, slow: [...own].map(g => groupRect(g)), from, to, used, net,
    }) ?? withoutStops([{ x: from.x, y: from.y }, { x: to.x, y: from.y }, { x: to.x, y: to.y }]);

    used.push({ net, way });
    return way;
  }

  const wide = { x: [28, 56], y: [12] };
  const ways = new Map([...between(), ...inside()]);

  /// The tunnels between this computer and Azure. Each leaves its half, runs through its label, and enters the other half.
  function between() {
    const parts = tunnels.filter(t => isAzure(nodes[t.from]) !== isAzure(nodes[t.to])).map(tunnel => {
      const [here, there] = isAzure(nodes[tunnel.from]) ? [tunnel.to, tunnel.from] : [tunnel.from, tunnel.to];
      return { tunnel, here: endOf(here, wide), there: endOf(there, wide) };
    });
    if (parts.length === 0) return [];

    const [start, end] = [rooms[0].zone.x + rooms[0].zone.w, rooms[1].zone.x];
    // Straight over the edge, and not along it. At another height than the other half, it turns twice between them.
    const toEdge = (edge, y) => ({
      edge, x: edge, y, ys: [y],
      cost: (atX, atY, isUpright) => isUpright || Math.abs(atX - edge) >= 1 ? Infinity : Math.abs(atY - y) < 1 ? 0 : 100 + Math.abs(atY - y) * 0.5,
    });

    parts.sort((a, b) => a.here.y - b.here.y || a.here.x - b.here.x);
    for (const part of parts) {
      part.out = wayIn(rooms[0], part.here, toEdge(start, part.there.y), part.tunnel);
      part.in = wayIn(rooms[1], part.there, toEdge(end, part.out.at(-1).y), part.tunnel).reverse();
      part.leaves = part.out.at(-1).y;
      part.arrives = part.in[0].y;
    }

    // One label below the other, each where its tunnel leaves this computer or as little below as possible.
    parts.sort((a, b) => a.leaves - b.leaves);
    parts.forEach((part, i) => { part.row = Math.max(part.leaves, i > 0 ? parts[i - 1].row + LABEL_STEP : -Infinity); });

    // To the left of the labels all lines go down, so the upper ones turn last. To the right they can go anywhere.
    const isBetween = (at, a, b) => at > Math.min(a, b) && at < Math.max(a, b);
    const lanes = orderOf(parts.length, (a, b) =>
      isBetween(parts[b].row, parts[a].row, parts[a].arrives) + isBetween(parts[a].arrives, parts[b].row, parts[b].arrives));

    return parts.map((part, i) => {
      const x = start + LANE * (parts.length - i), afterwards = end - LANE * (parts.length - lanes.indexOf(i));
      const way = withoutStops([
        ...part.out, { x, y: part.leaves }, { x, y: part.row }, { x: afterwards, y: part.row }, { x: afterwards, y: part.arrives }, ...part.in,
      ]);
      return [part.tunnel, { way, label: { x: (start + end) / 2, y: part.row } }];
    });
  }

  /// The tunnels that stay in their half, such as the peering of two networks.
  function inside() {
    const labels = [];
    return tunnels.filter(t => isAzure(nodes[t.from]) === isAzure(nodes[t.to])).map(tunnel => {
      const way = wayIn(roomOf(tunnel.from), endOf(tunnel.from, wide), endOf(tunnel.to, wide), tunnel);
      const label = labelSpot(way, { w: widthOf.tunnel(tunnel), h: LABEL_H }, labels);
      labels.push(label.rect);
      return [tunnel, { way, label }];
    });
  }

  /// Where a label covers the least: best on a long piece in a gap between groups, and never on another label or an end
  /// of the way if there is a choice.
  function labelSpot(way, size, labels) {
    const spots = [];
    for (let i = 1; i < way.length; i++) {
      const [a, b] = [way[i - 1], way[i]];
      const along = Math.abs(a.x - b.x) < 0.5 ? 'y' : 'x', side = along === 'y' ? 'x' : 'y';
      const [low, high] = [Math.min(a[along], b[along]), Math.max(a[along], b[along])];

      // The parts of this piece that are in no group, and the whole piece.
      const walls = groups.map(g => groupRect(g)).filter(r => a[side] > r[side + '0'] && a[side] < r[side + '1'])
        .map(r => [r[along + '0'], r[along + '1']]).filter(([from, to]) => to > low && from < high).sort((one, other) => one[0] - other[0]);
      let free = low;
      for (const [from, to] of [...walls, [high, high]]) {
        if (from > free) spots.push({ [side]: a[side], [along]: (free + from) / 2, length: from - free });
        free = Math.max(free, to);
      }
      spots.push({ [side]: a[side], [along]: (low + high) / 2, length: high - low });
    }

    const overlap = (a, b) => Math.max(0, Math.min(a.x1, b.x1) - Math.max(a.x0, b.x0)) * Math.max(0, Math.min(a.y1, b.y1) - Math.max(a.y0, b.y0));
    const covered = [...labels.map(r => [r, 9]), ...[way[0], way.at(-1)].map(p => [rect(p.x, p.y, { w: 20, h: 20 }), 9]), ...nameRects.map(name => [name.rect, 3]), ...nodes.flatMap((n, i) => groupOf.has(i) || n.kind === 'gateway' ? [[cardRect(i), 3]] : []), ...groups.map(g => [groupRect(g), 1])];
    const scored = spots.map(spot => {
      const own = rect(spot.x, spot.y, size);
      return { x: spot.x, y: spot.y, rect: own, cost: covered.reduce((sum, [r, weight]) => sum + overlap(own, r) * weight, -spot.length) };
    });
    return scored.reduce((best, each) => each.cost < best.cost ? each : best);
  }

  // Last, because they are thin: they can go around the tunnels. The networks near their gateway come first, so the
  // others go around them. Of one network, the line to the farthest gateway is first and gets the place at the outside.
  const narrow = { x: [], y: [] };
  const lengthOf = ({ network, gateway }) => {
    const { x, y } = endOf(network, narrow);
    return Math.hypot(x - wx[gateway], y - wy[gateway]);
  };
  const shortest = new Map();
  for (const join of joins) shortest.set(join.network, Math.min(lengthOf(join), shortest.get(join.network) ?? Infinity));

  const lines = [...joins].sort((a, b) => shortest.get(a.network) - shortest.get(b.network) || a.network - b.network || lengthOf(b) - lengthOf(a))
    .map(({ network, gateway }) => {
      const [from, to] = [endOf(network, { x: [14, 28], y: [] }), endOf(gateway, narrow)];
      // A line from one half to the other makes no sense, but it must not stop the map.
      const way = roomOf(network) === roomOf(gateway) ? wayIn(roomOf(gateway), from, to, `gateway ${gateway}`)
        : withoutStops([{ x: from.x, y: from.y }, { x: to.x, y: from.y }, { x: to.x, y: to.y }]);
      return { network, gateway, way };
    });

  return { lines, tunnels: tunnels.map(t => ways.get(t)) };
}

/// A key that changes only when the picture's structure changes (which nodes, which
/// lab and network memberships, which links and tunnels). State, addresses and health are
/// excluded, so a refresh that only changes those keeps every node where it is.
export function topologyKey(data) {
  return JSON.stringify([
    (data.nodes ?? []).map(n => [n.id, n.kind, n.platform, n.cluster, n.labs, n.networks]),
    data.pinNet, data.pinCell, data.netDriverCell,
    tunnelsOf(data).map(t => [t.from, t.to, t.label]),
  ]);
}
