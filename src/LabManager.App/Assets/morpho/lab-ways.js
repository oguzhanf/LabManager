// Finds ways for the lines on the map. Pure geometry without a browser, like lab-layout.js: it knows rectangles and
// outlines, but no labs and networks.
//
// A way is made of level and upright pieces on a grid of possible lines. The cheapest one wins: short, with few corners,
// not across another line, and never so close to one that the two look joined. Nothing leads through what is blocked.

/// Closer together, two lines look like one.
export const LINE_GAP = 10;

// What a way costs besides its length, as the length of a detour that is worth avoiding it.
const CORNER = 80;
const CORNER_AT_END = 300;
const CROSSING = 150;
const TOO_NEAR = 600;

/// The cheapest way as [{x, y}], or null when there is none.
///
/// xs, ys    the possible upright and level lines: [{at, weight}]. A weight above 1 makes a line less welcome.
/// blocked   rectangles that nothing leads through: [{x0, y0, x1, y1}]
/// slow      rectangles that a way should leave soon: a step in them costs half as much again
/// from, to  {outline, around, cost(x, y, isUpright)}: an area, and what it costs to leave or enter it at a point in this
///           direction, Infinity where that is not possible. The way begins and ends at the outline. It does not turn
///           inside, and only turns between there and the outline around it when it has to. An end without an outline can
///           be at any point that has a cost.
/// used      the ways that are already there: [{net, way}]. Lines of one net lead to the same place and may join.
export function findWay({ xs, ys, blocked, slow = [], from, to, used = [], net }) {
  const columns = inOrder(xs), rows = inOrder(ys);
  const width = columns.length;
  const { level, upright } = piecesOf(used);

  const levelSides = r => ({ start: r.x0, end: r.x1, low: r.y0, high: r.y1 }), uprightSides = r => ({ start: r.y0, end: r.y1, low: r.x0, high: r.x1 });
  const across = costsOf(rows, columns, blocked.map(levelSides), slow.map(levelSides), level, upright, net);
  const down = costsOf(columns, rows, blocked.map(uprightSides), slow.map(uprightSides), upright, level, net);

  // A state is a point and the direction in which the way arrived there: 0 level, 1 upright.
  const costs = new Float64Array(2 * width * rows.length).fill(Infinity);
  const before = new Int32Array(costs.length).fill(-1);
  const queue = new Queue();
  const reach = (state, cost, previous) => {
    if (cost >= costs[state]) return;
    costs[state] = cost;
    before[state] = previous;
    queue.push(cost, state);
  };

  const [start, goal] = [from, to].map(end => areaOf(end.outline, columns, rows));
  const [startEdge, goalEdge] = [from, to].map(end => areaOf(end.around, columns, rows));

  // Where it leaves the area. What is before that costs nothing.
  rows.forEach((row, r) => columns.forEach((column, c) => {
    if (!start[r][c] || blocked.some(b => isIn(b, column.at, row.at))) return;
    if (!start[r][c - 1] || !start[r][c + 1]) reach(2 * (r * width + c), from.cost(column.at, row.at, false), -1);
    if (!start[r - 1]?.[c] || !start[r + 1]?.[c]) reach(2 * (r * width + c) + 1, from.cost(column.at, row.at, true), -1);
  }));

  let best = Infinity, last = -1;
  while (queue.size > 0) {
    const cost = queue.least;
    if (cost >= best) break;
    const state = queue.pop();
    if (cost > costs[state]) continue;

    const direction = state % 2, point = state >> 1, c = point % width, r = (point - c) / width;
    const total = to.outline && !goal[r][c] ? Infinity : cost + to.cost(columns[c].at, rows[r].at, direction === 1);
    if (total < best) { best = total; last = state; }
    if (goal[r][c]) continue;

    const corner = start[r][c] ? Infinity : startEdge[r][c] || goalEdge[r][c] ? CORNER_AT_END : CORNER;
    const go = (column, row, towards, price) =>
      reach(2 * (row * width + column) + towards, cost + price + (towards === direction ? 0 : corner), state);
    if (c > 0) go(c - 1, r, 0, across[r * width + c - 1]);
    if (c + 1 < width) go(c + 1, r, 0, across[r * width + c]);
    if (r > 0) go(c, r - 1, 1, down[c * rows.length + r - 1]);
    if (r + 1 < rows.length) go(c, r + 1, 1, down[c * rows.length + r]);
  }
  if (last === -1) return null;

  const way = [];
  for (let state = last; state !== -1; state = before[state]) {
    const point = state >> 1;
    way.unshift({ x: columns[point % width].at, y: rows[Math.floor(point / width)].at });
  }

  const clean = withoutStops(way);
  return cutOff(cutOff(clean, from.outline).reverse(), to.outline).reverse();
}

/// Which points of the grid are inside an outline, by row and column.
function areaOf(outline = [], columns, rows) {
  const [left, right, top, bottom] = ['x', 'x', 'y', 'y'].map((side, i) => (i % 2 ? Math.max : Math.min)(...outline.map(p => p[side])));
  return rows.map(row => row.at < top || row.at > bottom ? [] : columns.map(column =>
    column.at >= left && column.at <= right && contains(outline, column.at, row.at)));
}

/// Leaves out points on the way that change nothing.
export function withoutStops(way) {
  const isSame = (a, b) => Math.abs(a - b) < 0.5;
  const kept = way.filter((p, i) => i === 0 || !(isSame(p.x, way[i - 1].x) && isSame(p.y, way[i - 1].y)));
  return kept.filter((p, i) => i === 0 || i === kept.length - 1
    || !(isSame(kept[i - 1].x, p.x) && isSame(p.x, kept[i + 1].x)) && !(isSame(kept[i - 1].y, p.y) && isSame(p.y, kept[i + 1].y)));
}

/// Whether an outline goes around a point.
function contains(outline, x, y) {
  let inside = false;
  outline.forEach((a, i) => {
    const b = outline[(i + 1) % outline.length];
    if ((a.y > y) !== (b.y > y) && x < (b.x - a.x) * (y - a.y) / (b.y - a.y) + a.x) inside = !inside;
  });
  return inside;
}

const isIn = (rect, x, y) => x > rect.x0 && x < rect.x1 && y > rect.y0 && y < rect.y1;

/// An order for lines beside each other with few crossings. crossings(a, b) counts them when a is before b.
export function orderOf(count, crossings) {
  const order = [];
  for (let item = 0; item < count; item++) {
    const costs = Array.from({ length: order.length + 1 }, (_, place) =>
      order.reduce((sum, other, i) => sum + (i < place ? crossings(other, item) : crossings(item, other)), 0));
    order.splice(costs.indexOf(Math.min(...costs)), 0, item);
  }
  return order;
}

/// Sorted, and each only once with its lowest weight.
function inOrder(lines) {
  const sorted = [...lines].sort((a, b) => a.at - b.at || a.weight - b.weight);
  return sorted.reduce((kept, line) => {
    const last = kept.at(-1);
    if (last && line.at - last.at < 0.5) last.weight = Math.min(last.weight, line.weight);
    else kept.push({ ...line });
    return kept;
  }, []);
}

/// The level and the upright pieces of ways: [{at, start, end, net}].
function piecesOf(used) {
  const level = [], upright = [];
  for (const { net, way } of used) {
    for (let i = 1; i < way.length; i++) {
      const [a, b] = [way[i - 1], way[i]];
      if (Math.abs(a.y - b.y) < 0.5) level.push({ at: a.y, start: Math.min(a.x, b.x), end: Math.max(a.x, b.x), net });
      else upright.push({ at: a.x, start: Math.min(a.y, b.y), end: Math.max(a.y, b.y), net });
    }
  }
  return { level, upright };
}

/// What each piece between two neighbouring stops costs, for all lines of one direction.
function costsOf(lines, stops, blocked, slow, parallel, crossing, net) {
  const costs = new Float64Array(lines.length * stops.length).fill(Infinity);

  lines.forEach(({ at, weight }, l) => {
    const isAround = r => at > r.low && at < r.high;
    const [inTheWay, around] = [blocked.filter(isAround), slow.filter(isAround)];
    const joined = parallel.filter(p => p.net === net && Math.abs(p.at - at) < 0.5);
    const beside = parallel.filter(p => p.net !== net && Math.abs(p.at - at) < LINE_GAP);
    // One that ends just before this line would look as if it met it.
    const passing = crossing.filter(p => p.net !== net && at > p.start - LINE_GAP && at < p.end + LINE_GAP);

    for (let s = 0; s + 1 < stops.length; s++) {
      const start = stops[s].at, end = stops[s + 1].at;
      if (inTheWay.some(r => start < r.end && end > r.start)) continue;

      let cost = (end - start) * weight;
      if (around.some(r => start < r.end && end > r.start)) cost *= 1.5;
      if (joined.some(p => p.start <= start + 0.5 && p.end >= end - 0.5)) cost *= 0.3;
      for (const p of beside) if (start < p.end + LINE_GAP && end > p.start - LINE_GAP) cost += TOO_NEAR;
      for (const p of passing) if (p.at >= start && p.at < end) cost += CROSSING;
      costs[l * stops.length + s] = cost;
    }
  });
  return costs;
}

/// Lets a way begin where it leaves the outline.
function cutOff(way, outline) {
  if (!outline || way.length < 2) return way;

  const [inside, next] = way;
  const [along, side] = Math.abs(inside.x - next.x) < 0.5 ? ['y', 'x'] : ['x', 'y'];
  const forward = Math.sign(next[along] - inside[along]);
  let exit = null;

  outline.forEach((a, i) => {
    const b = outline[(i + 1) % outline.length], at = inside[side];
    if (a[side] === b[side] || at < Math.min(a[side], b[side]) || at > Math.max(a[side], b[side])) return;
    const value = a[along] + (at - a[side]) / (b[side] - a[side]) * (b[along] - a[along]);
    if ((value - inside[along]) * forward >= 0 && (exit === null || (value - exit) * forward > 0)) exit = value;
  });

  return exit === null ? way : [{ [side]: inside[side], [along]: exit }, ...way.slice(1)];
}

/// Hands out the cheapest state first.
class Queue {
  #costs = [];
  #states = [];

  get size() { return this.#states.length; }
  get least() { return this.#costs[0]; }

  push(cost, state) {
    let i = this.#states.length;
    for (let up = (i - 1) >> 1; i > 0 && this.#costs[up] > cost; i = up, up = (i - 1) >> 1) this.#move(up, i);
    this.#costs[i] = cost;
    this.#states[i] = state;
  }

  pop() {
    const first = this.#states[0], cost = this.#costs.pop(), state = this.#states.pop(), size = this.#states.length;
    if (size === 0) return first;

    let i = 0;
    for (let child = 1; child < size; child = 2 * i + 1) {
      if (child + 1 < size && this.#costs[child + 1] < this.#costs[child]) child++;
      if (this.#costs[child] >= cost) break;
      this.#move(child, i);
      i = child;
    }
    this.#costs[i] = cost;
    this.#states[i] = state;
    return first;
  }

  #move(from, to) {
    this.#costs[to] = this.#costs[from];
    this.#states[to] = this.#states[from];
  }
}
