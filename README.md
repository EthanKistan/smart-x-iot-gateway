# Smart-X IoT Mesh — Ingestion Gateway, Command Stream and Network Topology

> **Solo project** by Ethan Kistan for PROG7312 at The IIE at Emeris (2026), published after final results. Portfolio: [ethankistan.github.io](https://ethankistan.github.io)


PROG7312 / AAPD7112 Portfolio of Evidence, Parts 1, 2 and 3.

Smart-X is a gateway for a distributed ESP32 mesh: a .NET 10 Minimal API and a Blazor
WebAssembly console.

- **Pillar 01 — Sensor Data Ingestion and Telemetry (Part 1).** Takes in multi-typed telemetry
  from thousands of microcontrollers; registers nodes and their configuration files; shows
  their health on the Signal Integrity Pulse Grid.
- **Pillar 02 — Real-Time Command Stream and History (Part 2).** Every packet through a FIFO
  queue with a priority lane for critical readings; manual override commands with a
  stack-based undo; device search and filtering; per-device timelines; de-duplicated alerts;
  and suggested actions learnt from what operators do.
- **Pillar 03 — Network Topology and Mesh Routing (Part 3).** The mesh as a graph: a map of
  every ESP32 and wireless link, routes to the gateway by MAC address (breadth-first search),
  failure simulation that finds cut-off nodes and single points of failure (depth-first
  search), a power-efficient backbone (Prim's minimum spanning tree, checked by Kruskal), and a
  historical telemetry log answered by range queries on a self-balancing AVL tree.

**Video walkthrough:** <https://youtu.be/WafK6G4BGlM>: the console being used step by step,
covering all three parts. (The earlier Part 1 and 2 walkthrough is at <https://youtu.be/puiaZLAHyVg>.)

The Part 3 project completion report and technology recommendations are in
[docs/PROG7312_Part3_Completion_Report.pdf](docs/PROG7312_Part3_Completion_Report.pdf).

---

## Contents

- [Part 3 — Network Topology and Mesh Routing](#part-3--network-topology-and-mesh-routing)
  - [The historical log — an AVL tree](#the-historical-log--an-avl-tree)
  - [The mesh as a graph](#the-mesh-as-a-graph)
- [Testing Part 3 by hand](#testing-part-3-by-hand)
- [Part 2 — Real-Time Command Stream](#part-2--real-time-command-stream)
- [Testing Part 2 by hand](#testing-part-2-by-hand)
- [Architecture](#architecture)
- [Prerequisites](#prerequisites)
- [Running it locally](#running-it-locally)
- [Running it with Docker](#running-it-with-docker)
- [Tests and benchmark](#tests-and-benchmark)
- [Using the console](#using-the-console)
- [The engagement strategy](#the-engagement-strategy)
- [Advanced C# requirements — where each one lives](#advanced-c-requirements--where-each-one-lives)
- [API reference](#api-reference)
- [Verifying each feature by hand](#verifying-each-feature-by-hand)
- [Project layout](#project-layout)
- [Troubleshooting](#troubleshooting)

---

## Part 3 — Network Topology and Mesh Routing

Open **Network Topology** from the sidebar (`/topology`). The page refreshes every ten
seconds and shows:

- **the mesh map**: every ESP32 drawn where it stands on the site plan, with every wireless
  link, the power-efficient backbone, the nodes that are down, and the nodes the mesh cannot
  afford to lose;
- **route by MAC**: type or paste a MAC address, or click a node, to see how its readings
  reach the gateway, by fewest hops and along the backbone;
- **failure simulation**: mark any nodes as failed and watch traffic reroute, nodes get cut
  off, and the backbone rebuild itself;
- **what the algorithms did**: links examined, totals and timings for BFS, Prim and Kruskal;
- **the historical telemetry log**: a node's readings between two times (for example 14:00
  to 16:00), found by a range query on an AVL tree, with the same window found by a linear
  scan alongside for comparison.

Simulated failures only change your own view. They are sent as a query string
(`?failed=…`), so nothing changes on the gateway and no other operator is affected. They are
kept for the browser session, along with the selected node and the history window, so
leaving the page and coming back restores the scenario.

### Data structures in Part 3 — where each one lives and why

| Structure | Where | What it does | Why this one |
|---|---|---|---|
| `AvlTree<DateTimeOffset, double>` (our own) | `Trees/AvlTree.cs`, used by `TimelineStore` | One tree per node, keyed by timestamp: up to 50,000 readings each. Answers "every reading between 14:00 and 16:00". | Insert, delete and lookup are O(log n) in the worst case, and a range query is O(log n + k). [Why AVL](#the-historical-log--an-avl-tree) is below. |
| Adjacency list, `Dictionary<string, List<MeshEdge>>` | `Graph/MeshGraph.cs` | Each node's wireless links, keyed by MAC address. | A mesh is sparse: each ESP32 hears a handful of neighbours. A list takes O(V + E) space and a traversal touches each link once. A matrix would take O(V²) for both. |
| `Queue<string>` | `MeshGraph.BreadthFirst` | The BFS frontier. | First in, first out is what makes BFS explore in rings: every node one hop away, then two hops, so the first route found to a node is a fewest-hops route. |
| `Stack<T>` | `MeshGraph.ConnectedComponents`, `MeshGraph.ArticulationPoints` | The DFS frontier, in place of recursion. | A long chain of relays cannot overflow the call stack. |
| `PriorityQueue<MeshEdge, double>` | `MeshGraph.PrimMst` | Candidate links, keyed by power. | Prim always needs the cheapest link leaving the tree. .NET's `PriorityQueue` is an array-backed four-ary min-heap, so it gives that link in O(log E). |
| `DisjointSet` (our own union-find) | `Graph/MeshGraph.SpanningTree.cs` | Which group each node is in while Kruskal runs. | "Are these two nodes already connected?" in near-constant time, with path compression and union by rank. |
| `HashSet<string>` | `MeshReport` | The nodes that are down: failed in the simulation, or silent for 30 seconds. | Every search asks "is this neighbour down?" for every link: O(1). |

---

### The historical log — an AVL tree

The brief asks for a BST, AVL or Red-Black tree so that a range query never scans the whole
log. This one is our own `AvlTree<TKey, TValue>`, not a framework collection, so every part of
it can be shown and tested.

**Why not a plain binary search tree.** Telemetry arrives almost in time order, and sorted
input is the worst case for a plain BST. Every new reading is larger than the last, so it goes
right of everything before it, and the tree becomes one long chain:

```
plain BST, readings in time order           AVL tree, same readings

 14:00                                              14:03
     \                                             /     \
     14:01                                     14:01      14:05
         \                                     /   \      /   \
         14:02                             14:00 14:02 14:04 14:06
             \
             14:03  ...   n levels deep                     log₂ n levels deep
```

A search in that chain is a linear scan: 50,000 steps for 50,000 readings. An AVL tree keeps
every node's two subtrees within one level of each other, so its height stays below about
1.44·log₂ n. In practice it is 16 levels for about 40,000 readings.

**Why AVL rather than Red-Black.** Both guarantee O(log n). A Red-Black tree allows more
imbalance (height up to 2·log₂ n) in return for fewer rotations on insert. AVL is more
strictly balanced, so its searches are shorter. This log is written once per reading but read
over and over (every chart refresh, every window an operator asks for), so shorter searches
are the better trade. AVL is also easier to verify: the tests walk the whole tree after every
operation and check the balance of every node.

**Keeping it balanced.** Every insert walks back up the path it came down, recalculating each
node's height. A node whose subtrees differ by more than one is rotated:

```csharp
// Trees/AvlTree.cs
private static Node Rebalance(Node node)
{
    Update(node);                       // Recompute height and subtree size.
    var balance = BalanceOf(node);      // Left height minus right height.

    if (balance > 1)                    // Left-heavy.
    {
        if (BalanceOf(node.Left!) < 0) node.Left = RotateLeft(node.Left!);   // Left-right case.
        return RotateRight(node);                                             // Left-left case.
    }

    if (balance < -1)                   // Right-heavy.
    {
        if (BalanceOf(node.Right!) > 0) node.Right = RotateRight(node.Right!); // Right-left case.
        return RotateLeft(node);                                                // Right-right case.
    }

    return node;
}
```

A rotation re-hangs three subtrees and changes no key order:

```
        y              x
       / \            / \
      x   C   →      A   y         RotateRight(y)
     / \                / \
    A   B              B   C
```

**The range query.** This is the part the brief cares about. It is an in-order walk (left,
node, right) that never enters a subtree which cannot hold a key in the window. One
comparison at each node rules out a whole side:

```csharp
// Trees/AvlTree.cs
private static void Collect(Node? node, TKey from, TKey to, List<KeyValuePair<TKey, TValue>> items, ref int visited)
{
    if (node is null) return;
    visited++;

    var afterFrom = node.Key.CompareTo(from); // > 0: smaller keys may still be in range.
    var beforeTo = node.Key.CompareTo(to);    // < 0: larger keys may still be in range.

    if (afterFrom > 0) Collect(node.Left, from, to, items, ref visited);
    if (afterFrom >= 0 && beforeTo <= 0)
    {
        foreach (var value in node.Values) items.Add(new(node.Key, value));
    }
    if (beforeTo < 0) Collect(node.Right, from, to, items, ref visited);
}
```

The search goes down one path to the start of the window (O(log n)), collects the k readings
inside it, and stops. Because it visits left before right, the readings come out oldest first
with no sort. It counts the nodes it visits, and the page shows that count next to how many
readings a linear scan had to check.

**Two details that real telemetry needs.**

- *Equal timestamps.* A fast burst can stamp two readings with the same time. Each node holds
  a small list of values, so both are kept, in arrival order, under one key.
- *Counting without collecting.* Each node stores how many values its subtree holds. "How many
  readings between 14:00 and 16:00?" is then two root-to-leaf walks, O(log n), without
  touching the readings:

```csharp
public int CountInRange(TKey from, TKey to) =>
    from.CompareTo(to) > 0 ? 0 : CountAtMost(to) - CountBelow(from);
```

| Operation | AVL tree | Plain BST, readings in time order | Flat list, linear scan |
|---|---|---|---|
| Add a reading | O(log n) | O(n) | O(1) at the end, O(n) out of order |
| Readings in a window | O(log n + k) | O(n) | O(n) |
| Count in a window | O(log n) | O(n) | O(n) |
| Drop the oldest (capacity) | O(log n) | O(1) | O(n) |

**Where the history comes from.** Each node's tree holds its newest 50,000 readings, about 17
hours at the simulator's rate. When it is full, the oldest is removed as each new one arrives
(`TryRemoveOldest`). At startup, `HistoryPreloader` fills the trees from the SQLite archive in
the background, so the log reaches back past the current run. About 200,000 readings load in
under a second. Rows up to a cut-off id fixed at startup come from the archive, and anything
newer arrives live, so no reading is loaded twice. The same trees draw Part 2's per-device
timeline.

**Times.** The log works in South African time (UTC+2). A time typed without an offset, such
as `2026-11-13T14:00`, means 14:00 SAST. Results come back stamped `+02:00`.

#### Benchmark — tree against linear scan

`tools/SmartX.TreeBench` builds one node's history at four sizes (a reading every 3 seconds),
then answers the same windows both ways. The tree uses its range query. The scan reads every
reading in a flat array, the fastest possible scan. Both collect their matches, so they
produce identical output. Each figure is the median of 101 runs after a warm-up, on a Release
build:

```bash
dotnet run -c Release --project tools/SmartX.TreeBench
```

| Readings stored | Window | Matches | Tree: nodes visited | Tree height | Tree (µs) | Scan: readings checked | Scan (µs) | Tree is faster by |
|---:|---|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | 5 min | 101 | 110 | 10 | 2.8 | 1,000 | 2.8 | 1× |
| 1,000 | 2 h | 1,000 | 1,000 | 10 | 15.9 | 1,000 | 13.3 | 0.8× |
| 10,000 | 5 min | 101 | 112 | 14 | 2.7 | 10,000 | 5.4 | 2× |
| 10,000 | 2 h | 2,401 | 2,416 | 14 | 35.1 | 10,000 | 31.2 | 0.9× |
| 100,000 | 5 min | 101 | 119 | 17 | 1.4 | 100,000 | 50.6 | 36.1× |
| 100,000 | 2 h | 2,401 | 2,422 | 17 | 37.5 | 100,000 | 87.8 | 2.3× |
| 1,000,000 | 5 min | 101 | 122 | 20 | 2.9 | 1,000,000 | 547.5 | 188.8× |
| 1,000,000 | 2 h | 2,401 | 2,420 | 20 | 48.4 | 1,000,000 | 570.2 | 11.8× |

**What it shows.** The tree's cost tracks the size of the *answer*, k. The scan's cost tracks
the size of the *history*, n. With a million readings, a 5-minute window costs the tree 122
node visits against the scan's million comparisons: 189× faster. The tree's time barely moves
as the history grows a thousandfold.

It is not a win everywhere. When the window holds most of the history (a 2-hour window over
only 1,000 or 10,000 readings), both have to collect nearly every reading. A flat array then
reads them faster than a tree can walk to them, because the array sits in one block of memory
and the tree's nodes are scattered across it. The tree's advantage is in skipping what is
outside the window, and it pulls ahead as the window gets narrower or the history longer.
That is the operator's normal case: a few hours out of many days. The same comparison runs
live on every query, and the page reports it in plain words, such as "The tree answered 13×
faster", or says when the scan was close or ahead, and why.

---

### The mesh as a graph

**Vertices and edges.** Every registered ESP32 is a vertex, and so is the gateway. Every
wireless link is an undirected, weighted edge. Links are not configured by hand: each node has
a position on the site plan (`Graph/SitePlan.cs`, in metres), and two nodes share a link when
they are within **45 m** of each other, as ESP32s in a real mesh would. A node registered
later is placed beside the node whose location matches its own most closely ("Facility A /
Zone 1" beats "Facility A"), at least 9 m from every other node.

**Edge weight: power.** The power a radio needs to reach a receiver grows with the square of
the distance (free-space path loss), so each link costs

```
cost (mW) = 1 mW × (distance ÷ 10 m)²
```

A 10 m hop costs 1 mW, and a 45 m hop at the edge of range costs about 20 mW. Two short hops
can therefore be cheaper than one long one, which is why the cheapest backbone is not simply
"everything links straight to the gateway".

**The seeded mesh.** Twelve nodes and the gateway have 28 links between them. The site plan
was laid out so that the mesh has the shapes worth demonstrating:

- Facility B is across the yard and reachable only through two relay masts, by two
  independent paths.
- Sub-Zone A's sensors are out of the gateway's range and reach it only through Valve 2's
  controller, so Valve 2 is a single point of failure.

The backbone (Prim's minimum spanning tree), plus the two links that give Facility B its second
path, looks like this. The other 14 links, inside Facility A, are left out to keep it readable.

```mermaid
graph LR
    GW[Gateway]
    GW === V1[Valve 1]
    V1 === BB[Bed B]
    V1 === BA[Bed A]
    GW === V2((Valve 2))
    V2 === PH[Reservoir pH]
    PH === CT[Canopy Temp]
    GW === LR[Lighting Rig]
    GW === PA[Pump A]
    PA === PB[Pump B]
    PB === RN[Relay North]
    PB === RS[Relay South]
    RS === GS[Gantry Strain]
    PA -.- RN
    RN -.- GS
```

Thick lines are the backbone (12 links, **94.9 mW**). Dotted lines are the other route into
Facility B. Valve 2 is circled because losing it cuts off Sub-Zone A. Keeping every one of the
28 links powered would cost 308.5 mW, so the backbone connects every node for 31% of that.

#### Breadth-first search — reachability and routing

BFS from the gateway answers three questions in one pass: which nodes can reach the gateway at
all, in how few hops, and by which route. A queue makes it explore in rings, so the first time
a node is reached is by a fewest-hops route, and its parent pointer records that route:

```csharp
// Graph/MeshGraph.Traversal.cs
hops[start] = 0;
parent[start] = null;
queue.Enqueue(start);

while (queue.Count > 0)
{
    var node = queue.Dequeue();
    foreach (var edge in _adjacency[node])
    {
        var next = edge.Other(node);
        if (hops.ContainsKey(next) || IsDown(down, next)) continue; // Seen, or down.

        hops[next] = hops[node] + 1;
        parent[next] = node;
        queue.Enqueue(next);
    }
}
```

**Routing by MAC** walks the parent pointers back from the node to the gateway. That gives
`GET /api/topology/{mac}/route` and the route panel. A node BFS never reached has no route:
it is **cut off**. Each node and link is handled once: O(V + E).

#### Depth-first search — islands and single points of failure

**Islands.** After a failure, DFS with an explicit stack splits the working nodes into
connected groups. A group without the gateway is an island: its nodes may be perfectly
healthy, but nothing they send can get out. The page lists each down node with the island it
is on.

**Single points of failure** are the articulation points of the graph: nodes whose removal
splits it. Tarjan's algorithm finds them all in one DFS. It numbers nodes in the order it
discovers them (`disc`) and works out, for each, the earliest-discovered node its subtree can
reach by one link back up the search tree (`low`). If a child's `low` is no earlier than its
parent's own number, that child's subtree has no way round the parent:

```csharp
// Graph/MeshGraph.Traversal.cs — on finishing a node
var parent = via.Other(node);
low[parent] = Math.Min(low[parent], low[node]);
if (parent != root && low[node] >= disc[parent]) points.Add(parent);
```

In the seeded mesh, the only single point of failure is Valve 2. The gateway is not one,
because its neighbours can still hear each other. The relays are not, because each covers for
the other. Fail Relay North, and Relay South and Pump B both become single points of failure,
because Facility B is now hanging by one path. A test confirms Tarjan's answer by brute force:
remove each node in turn and count the groups.

#### Minimum spanning tree — the power-efficient backbone

A minimum spanning tree is the cheapest set of links that still connects every node: V − 1
links, no cycles, lowest total power. Keeping only these links awake and letting the rest
sleep is the power-efficient way to run the mesh.

**Prim** grows the tree outward from the gateway. A min-heap (.NET's `PriorityQueue`, which is four-ary) holds every link leaving the
tree, and the cheapest is always taken next. A link whose far end has already joined is stale
and skipped when it comes out, rather than searched for and removed. O(E log V):

```csharp
// Graph/MeshGraph.SpanningTree.cs
Join(start);
while (heap.TryDequeue(out var edge, out _))
{
    var from = inTree.Contains(edge.From);
    var to = inTree.Contains(edge.To);
    if (from && to) continue;            // Stale: both ends already joined more cheaply.

    chosen.Add(edge);
    Join(from ? edge.To : edge.From);    // Adds the new node's links to the heap.
}
```

**Kruskal** is kept as an independent check. It sorts every working link by power and keeps
each one unless its two ends are already connected, which union-find answers almost
instantly. Two different methods must reach the same minimum total. The page shows both totals
and a check mark, and the tests assert it:

```csharp
foreach (var edge in candidates.OrderBy(e => e.CostMilliwatts))
{
    if (sets.Union(edge.From, edge.To)) chosen.Add(edge);   // False if already connected.
    if (chosen.Count == working.Count - 1) break;
}
```

When failures split the mesh, both build a spanning *forest*, one tree per part, and report
how many trees there are.

#### A worked example — Relay North fails

Every figure here is what the API returns for the seeded mesh.

| | Before | Relay North failed | Both relays failed |
|---|---|---|---|
| Gantry Strain's route (BFS) | Gantry → Relay North → Pump A → Gateway | Gantry → Relay South → Pump B → Gateway | none: cut off |
| Hops / power | 3 / 47.5 mW | 3 / 53.36 mW | — |
| Reachable | 13 of 13 | 12 of 13 | 10 of 13 |
| Islands | none | none | Gantry Strain alone |
| Single points of failure | Valve 2 | Valve 2, Pump B, Relay South | Valve 2 |
| Backbone | 12 links, one tree | 11 links, one tree | 9 links, two trees |

The route panel says it in words: *"The usual route goes through Relay North, which is down.
Traffic now goes through Relay South and Pump B Draw: 3 hops and 53.36 mW, against 3 hops and
47.5 mW usually."*

**A limit worth knowing.** The backbone minimises the power of the *whole* network, not of
each route. Gantry Strain's route along the backbone is 4 hops and 47.86 mW
(Gantry → Relay South → Pump B → Pump A → Gateway), slightly more than its 3-hop, 47.5 mW
fewest-hops route. That is why the panel shows both. Finding the cheapest single route is a
different problem: Dijkstra's shortest path, weighted by power.

---

## Testing Part 3 by hand

With the API and the client running, open **Network Topology**.

> The simulator deliberately makes a node fall silent for 30–48 seconds now and then. A
> silent node shows as **Offline** and routes change round it by themselves, which is the
> system working. If a figure below differs, check the **Down** list first.

1. **Read the map.** Thick blue lines are the backbone. Valve 2 has an amber ring (a single
   point of failure). The stat cards show 13 of 13 reachable, the backbone power against every
   link, and "Prim vs Kruskal: Agree".
2. **Trace a route by MAC.** Gantry Strain is selected by default, as the node furthest from
   the gateway. Paste `A4:CF:12:0B:11:03` (Canopy Temp) into **Route by MAC**: 2 hops, through
   Valve 2. Click **Show on map** under *Backbone* to draw the MST route instead.
3. **Fail a relay.** Under **Simulate failures**, click *Relay North*. Select Gantry Strain
   again. It is marked **Rerouted**, the amber route moves to Relay South, and Pump B and
   Relay South gain amber rings.
4. **Cut a node off.** Also click *Relay South*. Gantry Strain becomes **Cut off** on island 1,
   10 of 13 are reachable, and the MST rows report two trees.
5. **Isolate a zone.** Reset, then fail *Valve 2*. Canopy Temp and Reservoir pH are cut off
   together, on one island.
6. **Leave and come back.** Go to the Dashboard and back. The failures, the selected node and
   the history window are as you left them.
7. **Read the history.** Select a node and set **From** and **To** to 14:00 and 16:00 today,
   or use a preset. The summary gives the count, minimum, average and maximum, with nodes
   visited by the tree against readings checked by the scan. **Last 5 min** shows the tree
   well ahead. **Last 24 h** shows the two close, and the note explains why. Page with
   **Earlier** and **Later**.
8. **Reverse the window.** Set **From** after **To**: the page refuses it.

The same checks from a terminal (use today's date):

```bash
curl http://localhost:5180/api/topology
```

```bash
curl "http://localhost:5180/api/topology/A4:CF:12:0B:44:01/route?failed=A4:CF:12:0B:55:01"
```

```bash
curl "http://localhost:5180/api/topology?failed=A4:CF:12:0B:55:01,A4:CF:12:0B:55:02"
```

```bash
curl "http://localhost:5180/api/topology/A4:CF:12:0B:44:01/history?from=2026-11-13T14:00&to=2026-11-13T16:00&limit=5"
```

```bash
curl -i "http://localhost:5180/api/topology/A4:CF:12:0B:44:01/history?from=2026-11-13T16:00&to=2026-11-13T14:00"
```

The last one returns `400` with "The start of the window must be before its end." A MAC that
is not registered returns `404`, and `failed=` naming a node that is not in the mesh returns
`400`.

### Part 3 API

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/api/topology?failed=` | The whole mesh: nodes with positions, status, hops and articulation points; links with distance, power and whether they are in the backbone; islands; Prim and Kruskal results; BFS cost |
| `GET` | `/api/topology/{mac}/route?failed=` | The node's fewest-hops route, its backbone route, its usual route, whether it was rerouted, and a plain-language note |
| `GET` | `/api/topology/{mac}/history?from=&to=&offset=&limit=` | Readings in a window from the AVL tree, oldest first, with min, max and average for the whole window and the tree-against-scan comparison |

`failed` is a comma-separated list of MAC addresses. For `history`:

- **Defaults:** the window is the last two hours, and a page is 500 readings.
- **Limits:** a window can be at most 7 days, and a page at most 2,000 readings.
- **Times:** a time without an offset is read as SAST.

---

## Part 2 — Real-Time Command Stream

Open **Real-Time Command Stream** from the sidebar (`/command-stream`). The page refreshes
every two seconds. It shows:

- the ingestion pipeline's two lanes and the live packet stream;
- every device, with search, category and alert-state filters;
- a timeline for the selected device;
- manual overrides with an undo stack;
- suggested actions and automated insights;
- the active alert sets and the alert feed.

Sending commands needs an operator name, the same one as the Dashboard. Everything else is
visible without one.

The simulated mesh behaves like real hardware. Every reading is an HTTP `POST` to
`/api/telemetry/ingest`, so it goes through validation, the queues and the scorer exactly as
an ESP32's would. Switchable devices report the state they have been commanded into: a pump
that has been stopped reports no draw, and a valve reports its position.

### Data structures — where each one lives and why

| Structure | Where | What it does | Why this one |
|---|---|---|---|
| `Queue<T>` | `TelemetryPipeline` | Every ordinary packet waits here before scoring, first in, first out. | Many request threads arrive at once, but each node's rolling window must see its readings in order. One consumer drains the queue in arrival order; enqueue and dequeue are O(1). |
| `PriorityQueue<TElement, TPriority>` | `TelemetryPipeline` | A packet outside its node's envelope skips the queue. Its priority is how far outside it is (relative to the envelope), with arrival order breaking ties. | The consumer always empties the priority lane first, so the worst reading in the system is always the next one processed. It is an array-backed four-ary min-heap: O(log n) per packet. |
| `Stack<T>` | `CommandHistory` | Every manual override is pushed with each device's previous state. Undo pops the newest and restores exactly that. | Undo is last-in-first-out by definition. Push and pop are O(1), and peek shows what undo would revert next. A bulk "shut all valves" restores each valve to what it was, including any already shut. |
| `Dictionary<TKey, TValue>` | `SensorRegistry` (as `ConcurrentDictionary`, the thread-safe hash dictionary), `CommandCenter`, `ActionPredictor` | Live devices keyed by MAC address; commanded switch states; co-occurrence counts of actions per alerting node. | Every packet looks up its device, and the simulator asks "is this pump on?" for every packet. Both are O(1). |
| `AvlTree<DateTimeOffset, double>` (our own) | `TimelineStore` | Per-device history keyed by timestamp, read for the timeline chart. | Readings arrive out of order: burst samples are back-dated, and a reconnecting device flushes late. A balanced tree keeps the series sorted on insert (O(log n)), so it is never re-sorted. A time window is a range query that skips every subtree outside it: O(log n + k). Part 2 used a `SortedDictionary` here, but reading a window walked it from the oldest key, a linear scan; Part 3 replaced it. |
| `HashSet<string>` | `AlertTracker` | The nodes currently disconnected and the nodes currently faulted. | Every node is re-evaluated every two seconds, so a node that is offline is offline at every evaluation. `Add` returns false for a node already in the set, so each outage raises one alert; every repeat is counted as suppressed. The page shows the running count. |
| `PriorityQueue` as a top-k min-heap | `ActionPredictor.Suggest` | Picks the best five suggestions from every candidate. | Keeping a heap of size k and replacing its weakest is O(n log k), rather than sorting every candidate. |

### The predictive action engine

`src/SmartX.Core/Insights/ActionPredictor.cs`

Every search and every command is recorded against the set of nodes that were alerting at
that moment. Over time this builds counts such as "while Bed B Moisture was critical,
operators switched Pump A off in 3 of 4 actions." When Bed B goes critical again, that action
is suggested on the page with a **Do it** button, before anyone searches for it.

A pattern is only suggested with enough evidence. This is the support/confidence test from
association-rule mining:

- **Support:** the pattern has been seen at least twice.
- **Confidence:** the action made up at least 25% of what operators did while that node was
  alerting.

Searches are learnt only once the operator stops typing, after 700 ms, and only when they
narrow to three devices or fewer — so the engine learns which devices were wanted, not every
keystroke.

`TrendForecaster` adds **Automated Insights** that need no history:

- **Forecast.** A least-squares line through a node's last 20 readings, solved for the
  envelope bound, warns "projected to leave its envelope in about 40 s". This is only shown
  when the line explains at least 60% of the movement (R² ≥ 0.6), so noise around a flat
  mean is not mistaken for a trend.
- **Repeat faults.** A node with five critical faults in ten minutes is flagged as a likely
  hardware or calibration problem.
- **Silent.** A node that has dropped off the mesh.

### Commands do not raise false alarms

Switching a pump off takes its draw from about 800 W to zero. Scored against the old window,
that is a fifteen-sigma spike. Every command therefore re-baselines the devices it changed:
their rolling windows are cleared and the new normal builds up, while their scores and
streaks are kept.

### Navigation keeps its state

Each module keeps what the operator set up in a service that lives for the browser session,
not the page:

- `CommandStreamState`: the Command Stream's search, filters, selected device and time range.
- `IngestionState`: the Ingestion page's tab, selected tile, a half-filled registration form,
  and the diagnostics inputs and their last results.

Going from one module to another and coming back restores them exactly. The operator session is shared the same way, so the sidebar, dashboard, issue
board and command stream always agree on who is signed in.

---

## Testing Part 2 by hand

With the API running (`dotnet run --project src/SmartX.Api`):

**Simulate a high-priority alert.** This queues 300 routine packets and then one critical
reading in the same instant:

```bash
curl -X POST http://localhost:5180/api/stream/simulate-alert -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:22:01\",\"backgroundLoad\":300}"
```

Expect `standardQueuedAhead: 300` and `standardStillQueuedWhenProcessed: 300`. The critical
reading was processed while all 300 were still waiting, typically in under a millisecond.
On the page: **Ingestion pipeline → Simulate**.

**Watch the queues.** `GET /api/stream/overview` returns `pipeline`, with both lanes' depths,
processed counts and average waits, plus the 20 most recent packets and which lane each took.

**Send a command and undo it.**

```bash
curl -X POST http://localhost:5180/api/stream/commands -H "Content-Type: application/json" -d "{\"operatorName\":\"Ethan\",\"macAddress\":\"A4:CF:12:0B:22:01\",\"action\":\"SwitchOff\"}"
```

```bash
curl -X POST http://localhost:5180/api/stream/commands -H "Content-Type: application/json" -d "{\"operatorName\":\"Ethan\",\"action\":\"ShutAllValves\"}"
```

```bash
curl -X POST http://localhost:5180/api/stream/commands/undo -H "Content-Type: application/json" -d "{\"operatorName\":\"Ethan\"}"
```

Undo reverts "Shut all valves" first, because it is on top of the stack. A second undo restarts
Pump A. Within a tick, the pump's readings go back to about 800 W.

**Look a device up by MAC (dictionary), and search and filter.**

```bash
curl "http://localhost:5180/api/stream/devices?q=pump"
```

```bash
curl "http://localhost:5180/api/stream/devices?category=Actuator"
```

```bash
curl "http://localhost:5180/api/stream/devices?state=alerting"
```

**Read a timeline (AVL tree).**

```bash
curl "http://localhost:5180/api/stream/A4:CF:12:0B:11:01/timeline?minutes=15"
```

The points come back in timestamp order, along with how many points the node holds.

**See de-duplication (hash sets).** Leave the API running for a minute and check
`suppressedDuplicates` in `/api/stream/overview`. It counts every repeat observation of an
outage or fault that was *not* raised again.

**Teach the predictor.** While a node is faulted (simulate an alert on Bed B Moisture), switch
Pump A off twice, or search "Pump A" twice. Then:

```bash
curl http://localhost:5180/api/stream/overview
```

The `suggestions` entry now reads "While Bed B Moisture was alerting, operators switched
Pump A Draw off in 2 of 4 actions."

### Part 2 API

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/api/stream/overview` | Pipeline stats, actuators, command stack, alert sets, alert feed, suggestions, insights |
| `GET` | `/api/stream/devices?q=&category=&state=&operatorName=&record=` | Search and filter devices; `record=true` lets the predictor learn from the search |
| `GET` | `/api/stream/{mac}/timeline?minutes=15` | A node's history over a time window |
| `POST` | `/api/stream/commands` | `SwitchOn`, `SwitchOff`, `Toggle`, `ShutAllValves`, `StopAllPower` |
| `POST` | `/api/stream/commands/undo` | Revert the most recent command |
| `POST` | `/api/stream/simulate-alert` | The priority-queue demonstration |

`POST /api/telemetry/ingest` still answers with the scored result. It now waits for the
packet's turn in the queue first, and returns 503 if the standard queue is full (20,000
packets), so a device backs off instead of the gateway queueing without limit.

---

## Architecture

Web-first, per the PoE's "Architecture Flexibility" option 1.

```
┌──────────────────────────────┐        HTTP/JSON        ┌─────────────────────────────┐
│  SmartX.Client               │ ─────────────────────▶  │  SmartX.Api                 │
│  Blazor WebAssembly          │                         │  ASP.NET Core Minimal API   │
│  http://localhost:5080       │ ◀─────────────────────  │  http://localhost:5180      │
│                              │   multipart uploads     │                             │
│  · Dashboard + issue board   │                         │  · SensorRegistry           │
│  · Pulse grid + registry     │                         │  · TelemetryPipeline        │
│  · Command stream            │                         │  · CommandCenter            │
│  · Network topology          │                         │  · HistoryPreloader         │
│                              │                         │  · TelemetrySimulator       │
└──────────────────────────────┘                         └─────────────┬───────────────┘
                │                                                      │
                └──────────────────┬───────────────────────────────────┘
                                   ▼
                        ┌────────────────────────┐
                        │  SmartX.Core           │
                        │  shared class library  │
                        │                        │
                        │  TelemetryPacket<T>    │
                        │  SensorReading         │
                        │  TelemetryBatchBuffer  │
                        │  DeploymentValidator   │
                        │  CommandHistory        │
                        │  AvlTree               │
                        │  TimelineStore         │
                        │  MeshGraph, MeshReport │
                        └────────────────────────┘
```

`SmartX.Core` is referenced by both ends, so contracts and validation rules are written once
and the client never re-implements a rule the API already enforces.

### Why only some of it is in the database

There is a SQLite database, but deliberately not everything goes in it.

**Persisted:** device registrations, attachment metadata, a growing archive of every
telemetry reading, each node's integrity score and streaks, the history of scored anomalies,
operator issues, and operator records (visit streak, points, last shift). These are the things
a restart should not destroy. The archive is what lets the data volume build up across runs,
and the scores and operator records are what let someone who comes back tomorrow find the
record they left.

**In memory:** the live working set — the device lookup, the rolling windows, the scoring
engine, the issue board's `List<OperatorIssue>`, and in Part 2 the queues, stacks and sets. Part 2 of the brief is explicit that a
`Dictionary<TKey, TValue>` stores the live registered devices for O(1) lookups, that a
`SortedDictionary` organises the historical logs (Part 3 swapped this for our own AVL tree, which
answers time windows without a scan), and that a `HashSet<T>` tracks active error states. Those marks are for the structures doing the work, so moving that work into SQL would
hollow them out.

The two meet at startup: registrations are read out of the database and replayed into the
in-memory dictionary, which then serves every request. The database is the durability layer
either side of the hot path, not a participant in it.

Telemetry is buffered and flushed in batches every two seconds by `TelemetryArchiveWriter`,
with a final flush on shutdown — at roughly nine readings a second, a per-row transaction
would put disk latency in front of every packet. The same writer saves every node's score
every ten seconds and again on shutdown. At startup the scores are restored along with each
node's last 60 archived readings, so the rolling statistics have a baseline immediately.

New tables are added to an existing database on startup. `EnsureCreated` does nothing once a
database exists, so the gateway runs the model's own create script with `IF NOT EXISTS`, which
creates exactly what is missing and leaves existing rows alone.

### Deregistering a device

Deleting a sensor has to take everything it owns with it, and four things can go wrong if
that is done casually. The attachment and telemetry tables carry real foreign keys with
`ON DELETE CASCADE`, so the child rows are removed by the database in the same statement
rather than by three separate deletes that a crash could interrupt half-way. The delete runs
in one transaction. Any reading for that device still sitting in the flush buffer is
discarded first, because with the key in place a late flush would otherwise fail outright.
And the encrypted files on disk — which the database knows nothing about — are removed by
`AttachmentStore.PurgeDevice`, after the rows are gone, so a failure there leaves a stray
file rather than a row pointing at nothing.

The response itemises what was removed, so the deletion is verifiable from the client
instead of the caller trusting a bare 204. `GET /api/archive/stats` reports
`foreignKeysEnforced`, read from the connection's own `PRAGMA foreign_keys` — SQLite treats
the constraints as advisory unless that is on, so a schema that declares a cascade is not
proof that one happens.

A database created before the keys existed is rebuilt in place on the next start, keeping
its rows. SQLite cannot add a constraint to an existing table, so the tables are renamed,
recreated from the model, and the rows copied across inside one transaction.

---

## Prerequisites

| Requirement | Version | Check with |
|---|---|---|
| .NET SDK | 10.0 or later | `dotnet --version` |
| Docker Desktop | optional | `docker --version` |

The client has no npm dependencies and no CDN links. Charts are inline SVG generated in C#.

The database is SQLite, created as a file on first run. There is no server to install and no
migration tooling to set up.

---

## Running it locally

The API and the client are two processes. Open **two terminals** at the repository root.

### 1. Restore and build

```bash
dotnet restore
```

```bash
dotnet build
```

### 2. Terminal one — boot the backend API

```bash
dotnet run --project src/SmartX.Api
```

Wait for `Now listening on: http://localhost:5180`. On a first run the log reads
`Restored 0 device registrations` and `12 nodes registered`; on later runs it restores what
the database already holds. Confirm it is alive:

```bash
curl http://localhost:5180/api/health
```

### 3. Terminal two — run the client console

```bash
dotnet run --project src/SmartX.Client
```

Open <http://localhost:5080>. The sidebar shows **Gateway online** with a live packet
counter once the client reaches the API.

> **Start the API first.** The client polls `/api/health` every five seconds, so it will
> recover on its own if you start them the other way round — it just shows
> "Gateway unreachable" until the API answers.

### Changing the ports

The client reads the gateway address from `src/SmartX.Client/wwwroot/appsettings.json`:

```json
{ "ApiBaseUrl": "http://localhost:5180" }
```

If you change the API port, change it here too, and add the client's origin to
`AllowedClientOrigins` in `src/SmartX.Api/appsettings.json` so CORS allows it.

---

## Running it with Docker

```bash
docker compose up --build
```

| Service | URL |
|---|---|
| Console | <http://localhost:8080> |
| API | <http://localhost:5180> |

The client is published to static files and served by nginx; it needs no .NET runtime at
all. The API's whole `App_Data` folder — the SQLite database, the attachment master key and
the encrypted attachments — lives in the named `gateway-data` volume, so all three survive a
`docker compose up --build` together. Keeping the files without the key would leave every
attachment undecryptable.

The runtime image has no `curl` or `wget`, so the API's healthcheck is the API itself:
`dotnet SmartX.Api.dll --healthcheck` requests `/api/health` and exits 0 or 1. The client
container waits for it to pass before starting.

Tear everything down, including the volume, with:

```bash
docker compose down -v
```

---

## Tests and benchmark

The data structures are covered by xUnit tests in `tests/SmartX.Core.Tests`:

```bash
dotnet test
```

All 52 should pass. They cover:

- **The AVL tree** (`AvlTreeTests`). Thousands of random inserts and deletes are checked
  against a reference `SortedDictionary`. Every 250 steps, a full walk checks key order, the
  balance of every node, and the stored heights and sizes. Also covered: sorted input (the
  plain BST worst case), each rotation case, equal keys, windows at the edges, counting, and
  trimming to capacity.
- **The history log** (`HistoryQueryTests`, `TimelineStoreTests`). A 14:00–16:00 window
  returns exactly its readings, with the right summary. Paging, capacity, preload merged with
  live readings, the tree and the scan agreeing, and SAST parsing are all checked.
- **The mesh graph** (`MeshGraphTests`):
  - links only within range;
  - BFS hop counts and routes;
  - rerouting round a failed relay;
  - islands;
  - articulation points, checked by brute force;
  - Prim against Kruskal;
  - a spanning forest when the mesh splits;
  - union-find;
  - the route report's reroute note.

The tree-against-scan benchmark (results in [Part 3](#benchmark--tree-against-linear-scan)):

```bash
dotnet run -c Release --project tools/SmartX.TreeBench
```

Neither project is part of the Docker images, which build only the API and the client.

---

## Using the console

The sidebar splits into **Console** (Home, Dashboard, Issue Board, About) and
**Architectural pillars** (Sensor Data Ingestion and Real-Time Command Stream live, Network
Topology locked until the final PoE). On a phone the sidebar collapses to a bar of links.

### Home
The landing page and startup interface. It explains what Smart-X does in three lines, shows
live fleet statistics, offers the three architectural pillars (pillars 01 and 02 live,
pillar 03 locked until the final PoE), and asks who is on shift. The name is remembered in the browser, so a returning operator goes
straight to the dashboard.

### Dashboard
The central navigation point and the first page of every shift.

- **While you were away** — anomalies and envelope breaches since the operator's last shift,
  the nodes that misbehaved most, the fleet score then and now, and the issues the team raised
  and resolved in the meantime.
- **Your progress** — points, rank and progress to the next one, daily visit streak, and how
  points are earned.
- **The fleet right now** — live counters and the three worst nodes, each with a Report link.
- **Open issues** — the top of the issue board, with take-ownership and resolve buttons.
- **Leaderboard** — every operator by points.
- **Go to** — cards for each feature: the grid, the registry, diagnostics, the issue board, and
  the two locked pillars.

### Issue Board
Operators report problems against a node, with a severity and details. Each issue moves from
Open → Acknowledged (someone has taken ownership) → Resolved (with a note of what fixed it).
The board filters by status and lists open work first, worst first. Every Report link on the
grid and the dashboard opens this page with that node already selected.

### About
The project's context: the problem, who it is for, the engagement strategy, how it is built,
and the roadmap for Part 2 and the final PoE.

### Sensor Data Ingestion — three tabs

**Signal Integrity Grid** — the live view, refreshed every three seconds. Fleet counters, a
triage feed ranked by severity, and one tile per node. Click a tile to open its detail panel:
rolling statistics, its deployment path resolved recursively, its last readings, and a button
to report an issue against it. The dashboard can link straight to any tab with
`/ingestion?tab=registry` or `?tab=diagnostics`.

**Node Registry** — register, edit and deregister nodes, and attach files to them. The
MAC address is validated against `AA:BB:CC:DD:EE:FF` on both sides of the wire.

One form serves both registering and editing. Click **Edit** on a row and the form loads
that node: the MAC, metric and unit lock, because the MAC is the node's identity and the
rolling window is built around the unit; name, location, category, envelope and notes
change in place, so the node keeps its history and score. The optional **Device image**
field in the form takes a photo of the node and uploads it after the profile is saved, for
both registering and editing. The newest image becomes the node's thumbnail in the table
and at the top of the edit form — served through the download endpoint, so what is on
screen was decrypted for that request. Under each node's typed location the table also
shows the path the recursive deployment walk actually resolved for it.

**Pipeline Diagnostics** — the three language-feature demonstrations you can drive by hand:
a jagged-array burst uplink, meter aggregation through the overloaded operators, and a
recursive walk of the whole deployment profile.

### The simulator

`TelemetrySimulator` seeds twelve nodes across two facilities and then emits a reading per
node every 1.2 seconds, with three injected fault modes so every state the grid can render
actually occurs during a demo:

| Fault | Rate | What it shows |
|---|---|---|
| Slow calibration drift | continuous | Drifting state, which a fixed threshold would miss |
| Sharp excursion | ~0.4% of ticks (about one every 4–5 minutes per node) | Anomalous and Critical states, and the triage ranking |
| Total uplink loss | ~0.4% of ticks, 24–40 ticks long | Offline detection after 25 s of silence |

Set `Simulator:InjectFaults` to `false` (for example with the environment variable
`Simulator__InjectFaults=false`) to run the mesh without random faults. Every node then reports
steadily, and the only failures are the ones an operator simulates on the topology page, which
keeps a scripted demonstration repeatable.

Real ESP32 hardware can POST to `/api/telemetry/ingest` directly. The simulator and a
physical device use the same code path.

---

## The engagement strategy

The Part 1 research picked pre-attentive anomaly encoding, backed by a lightweight
reliability score. That is what the Signal Integrity Pulse Grid implements.

Each tile carries its node's condition in two channels the eye resolves without being
pointed at them. Colour says which kind of fault. A sweep along the tile's head rule says
how bad it is: the traverse takes 2.4 s on a settled node and 450 ms on a critical one, and
a nominal node holds the rule still rather than animating at all. The point is that an
operator working on one node notices a second node degrade without looking directly at it.
Tiles honour `prefers-reduced-motion` and fall back to the static rule.

The score is the other half. Every node has a Signal Integrity Score out of 100, a streak of
consecutive in-envelope readings, and a tier badge from Bronze to Platinum. Damage outruns
recovery by a wide margin — an envelope breach costs 9 points, a clean reading returns 0.35 —
so a flaky node has to earn its rating back rather than being restored by the next good
sample. That gives a reason to actually clear faults instead of dismissing them, which is the
behaviour alert fatigue erodes first.

Above the grid, anything not nominal is ranked by severity, so the worst problem is the first
thing on screen rather than something to go looking for.

A spike is a single reading, about a second long. To make sure it is still on screen when
someone looks, an anomaly holds its tile raised for 20 seconds — "Spike at 4.1σ, 8s ago" —
unless the node has since gone silent, which takes priority. The grid refreshes every three
seconds, so every spike is seen several times instead of most falling between refreshes.

Scoring is in `src/SmartX.Core/Engagement/SignalIntegrityEngine.cs`, rendering in
`src/SmartX.Client/Components/PulseTile.razor`.

### Bringing people back

The grid works in the moment. The second loop is what brings an operator back the next
shift, and the next day, instead of only when an alarm goes off.

| Mechanism | What it gives the operator | Where it lives |
|---|---|---|
| **While you were away** | Each shift opens with what changed since the last one: anomalies per node, the fleet score then and now, and what the team raised and fixed. Reason to check in at the start of every shift. | `ShiftSummaryService` |
| **Issue board** | Open work that is waiting for someone. An issue someone reported yesterday is still on the dashboard today until it is owned and resolved. | `IssueTracker`, `List<OperatorIssue>` |
| **Visit streak** | Consecutive days with a shift. Missing a day resets it. | `OperatorProgress.NextVisitStreak` |
| **Points and ranks** | Daily check-in +5, report +10, take ownership +5, resolve +20. Ranks run from Observer to Mesh Warden, with a progress bar to the next one. | `OperatorProgress`, `OperatorLedger` |
| **Leaderboard** | Everyone's points side by side, for a team on rotating shifts. | `/api/operators/leaderboard` |
| **Saved node scores** | A node's score, streak and tier survive restarts, so the record built up over days is still there. | `SensorRegistry.RestoreScoresAsync` |

Two rules keep the points honest. Daily points are awarded once per calendar day, so
reopening the tab does not farm them. And resolving is worth four times as much as taking
ownership and twice as much as reporting, so the most rewarding thing to do is close the loop,
not raise alarms.

A "shift" is a run of activity with no gap longer than 30 minutes. The summary's "since" is
fixed when a shift starts, so refreshing the dashboard mid-shift does not shrink it to the last
few seconds.

---

## Advanced C# requirements — where each one lives

### Generics — `TelemetryPacket<T>`
`src/SmartX.Core/Telemetry/TelemetryPacket.cs`

```csharp
public sealed class TelemetryPacket<T> : ITelemetryPacket where T : struct
{
    public T Payload { get; }   // real float / int / bool, stored inline
}
```

`T` is constrained to `struct` and stored in a field of type `T`. The runtime specialises
generic code over value types, so `TelemetryPacket<float>` holds an actual `float`: reading
`Payload` copies four bytes and allocates nothing. An `object Payload` would box every one
of the thousands of readings per second and hand the gateway's GC a continuous stream of
garbage. `FormatPayload()` goes through `IFormattable` on the constrained value type so the
display path does not undo the saving either.

`TelemetryPacket.Aggregate<T>` and `Delta<T>` add the generic-math constraint
`where T : struct, INumber<T>`, giving unboxed arithmetic over `int` wattage and `float`
moisture alike.

### Operator overloading — `SensorReading`
`src/SmartX.Core/Telemetry/SensorReading.cs`

```csharp
var siteLoad = meterA + meterB;     // aggregate draw of two smart meters
var drift    = meterA - meterB;     // delta comparison
if (meterA > meterB) { … }          // direct comparison
```

`+`, `-`, `*`, `/`, `>`, `<`, `>=`, `<=`, `==` and `!=` are overloaded, plus an explicit
conversion to `double`. Each arithmetic operator checks units first and throws on a mismatch, so adding watts to a
percentage fails loudly instead of producing a plausible wrong number. To see it, aggregate
a pump against a moisture sensor in Pipeline Diagnostics.

### Advanced arrays — `TelemetryBatchBuffer`
`src/SmartX.Core/Telemetry/TelemetryBatchBuffer.cs`

An ESP32 flushes whatever it buffered since its last uplink, so burst sizes differ between
uplinks. That is the shape a **jagged array** models well:

```csharp
private readonly double[][] _batches;   // each row independently sized
```

The buffer keeps the last 16 bursts per node as a rolling history, oldest first, so rows of
different lengths really do sit side by side — send bursts of 3, 6 and 1 samples and the
response reports `rowLengths: [3, 6, 1]`. A 4-sample burst costs 4 slots instead of being
padded to the widest burst ever seen. Once
the data is aligned, the rectangular form earns its place — `BuildAlignedWindow` projects
recent bursts into a true **multi-dimensional array**:

```csharp
public double[,] BuildAlignedWindow(int rows, int columns)
```

whose contiguous row-major layout lets the statistics pass walk slot by slot across bursts
without chasing a pointer per row. The window is as wide as the longest recent burst, and
shorter rows are padded with their own mean. `PromoteLatest()` then moves the new burst's raw
samples into `List<SensorReading>`, which is what the rest of the pipeline uses; the raw row
stays in the jagged history so later windows can still align against it.

### Collections — `TelemetryRingBuffer<T>`
`src/SmartX.Core/Collections/TelemetryRingBuffer.cs`

A fixed-capacity circular buffer implementing `IReadOnlyCollection<T>`. A plain `List<T>`
would grow without bound as packets arrive, and pay an O(n) copy every time the oldest
reading was trimmed off the front. This one allocates its array once: appends are O(1), the
oldest entry is overwritten when the window fills, and steady-state allocation is zero. It
holds the 60-reading window behind every sparkline.

### Recursion — `DeploymentValidator`
`src/SmartX.Core/Topology/DeploymentValidator.cs`

Every sensor on screen shows where the walk found it. Each pulse-grid tile and each row of
the registry table carries the resolved path root to leaf — `Smart-X Gateway → Facility A →
Zone 1 → Sub-Zone B → Bed A Moisture` — and the tile adds the depth the search descended
to. That is the output of `FindPathToDevice`, not the location string the operator typed:
the tree is built once per grid refresh and searched once per device, and renaming a node
re-resolves its leaf on the next refresh.

Deployment profiles are trees of unbounded depth
(`Facility A → Zone 1 → Sub-Zone B → Node`), so validation is expressed recursively. Each
call validates one node against state inherited from its ancestors, then delegates to its
children.

- **Base case** — a node with no children returns after its leaf checks.
- **Depth guard** — `MaxDepth = 32` aborts rather than overflowing the stack of a gateway
  thread on a malformed profile.
- **Cycle guard** — the ancestor set on the current path is carried down, so a profile that
  points back at itself is reported instead of recursing forever.

Rules enforced: tiers must strictly deepen, a branch may never allocate more power than its
parent holds, sibling names must be unique, and every leaf must carry a MAC address.
`FindPathToDevice` and `CountDevices` are recursive as well.

---

## API reference

Base URL `http://localhost:5180`.

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/api/health` | Liveness, device count, lifetime packet count |
| `GET` | `/api/sensors` | All registered node profiles |
| `GET` | `/api/sensors/{mac}` | One profile with its attachments |
| `POST` | `/api/sensors` | Register a node |
| `PUT` | `/api/sensors/{mac}` | Edit a node in place. Metric and unit are fixed; everything else changes without resetting its history |
| `DELETE` | `/api/sensors/{mac}` | Deregister a node; cascades to its attachments, telemetry and files, and reports what was removed |
| `POST` | `/api/sensors/{mac}/attachments` | Multipart upload, encrypted at rest |
| `GET` | `/api/sensors/attachments/{id}` | Verify, decrypt and download an attachment |
| `DELETE` | `/api/sensors/{mac}/attachments/{id}` | Remove an attachment |
| `POST` | `/api/telemetry/ingest` | One reading — float, int or bool |
| `POST` | `/api/telemetry/batch` | A burst of raw samples through the jagged buffer |
| `GET` | `/api/telemetry/pulse-grid` | Everything the grid renders, in one round trip |
| `GET` | `/api/archive/stats` | Archived row count, overall and per device |
| `GET` | `/api/telemetry/{mac}/recent?take=40` | Recent readings, newest first |
| `GET` | `/api/telemetry/aggregate?left=&right=` | Operator-overload aggregation of two nodes |
| `GET` | `/api/topology/validate` | Recursive walk of the whole deployment profile |
| `GET` | `/api/topology/path/{mac}` | Recursive path lookup for one MAC address |
| `GET` | `/api/topology?failed=` | The mesh graph: nodes, links, backbone, islands, single points of failure ([Part 3](#part-3-api)) |
| `GET` | `/api/topology/{mac}/route?failed=` | A node's fewest-hops and backbone routes to the gateway |
| `GET` | `/api/topology/{mac}/history?from=&to=&offset=&limit=` | The historical telemetry log: an AVL-tree range query |
| `POST` | `/api/operators/visit` | Start or continue a shift; returns the "while you were away" summary |
| `GET` | `/api/operators/{name}` | One operator's points, rank, streak and counts |
| `GET` | `/api/operators/leaderboard?take=5` | Operators by points |
| `GET` | `/api/issues?status=&mac=` | The issue board, optionally filtered by status or node |
| `POST` | `/api/issues` | Report an issue against a node |
| `POST` | `/api/issues/{id}/acknowledge` | Take ownership of an open issue |
| `POST` | `/api/issues/{id}/resolve` | Resolve an issue with a note of what fixed it |

### Errors and async

Every endpoint that touches the database or the disk is `async` and awaits that work, so a
caller that gets a success response knows it actually happened. Registering a node waits for
its row before returning 201, and deleting an attachment waits for its row before reporting
it gone. Nothing is fired and forgotten.

Failures come back in one shape, `{ "error": "…" }`, which the client shows on the panel that
made the request:

| Status | When |
|---|---|
| 400 | Validation failed, or a reading the domain types refuse (a blank unit, a value outside ±1,000,000,000) |
| 404 | The node, issue or attachment does not exist |
| 409 | The MAC is already registered, or the issue is already in that state |
| 422 | A stored attachment failed its integrity check |
| 503 | The database or disk refused the write; the change was not applied |
| 500 | Anything unexpected, caught by the global exception handler and logged |

Each endpoint catches the exceptions it can explain (`DbUpdateException`, `IOException`,
`CryptographicException`, `ArgumentException`, `InvalidOperationException`). `UseExceptionHandler`
catches anything else. On the client, `SmartXApiClient` turns every network failure into an
`ApiResult` rather than throwing, and `OperatorSession` catches `JSException` when browser
storage is blocked, so the console still works in a private window.

Uploads are capped at 25 MB and limited to config, log, image and firmware extensions. The
endpoint reads the request with `MultipartReader` rather than binding `IFormFile`, because an
`IFormFile` parameter makes ASP.NET buffer the whole upload first — to a plaintext temp file
once it passes 64 KB. Instead, each file section streams off the socket, through the cipher
and onto disk, encrypted and hashed on the way past, and the size cap is enforced while it
streams. The stored content type comes from the allowed extension, never from the client.

### Attachment encryption

`src/SmartX.Api/Services/AttachmentCipher.cs`

Device configs carry WiFi credentials and node identifiers, so they are encrypted at rest
rather than merely fingerprinted. Each attachment is stored as:

```
[16-byte IV][AES-256-CBC ciphertext][32-byte HMAC-SHA256]
```

The tag covers the IV and the ciphertext together, in **encrypt-then-MAC** order. On the way
back out the tag is verified before a single byte reaches the cipher, and the comparison runs
in constant time via `CryptographicOperations.FixedTimeEquals`. A tampered file is refused
with HTTP 422 rather than being decrypted into garbage.

The encryption key and the MAC key are derived separately from one master key through HKDF —
reusing a single key for both jobs is what breaks otherwise sound constructions. Both
directions stream in 80 KB chunks, so a 25 MB log is never held in memory whole.

The SHA-256 shown in the UI is taken over the *plaintext* during the same pass. It is an
integrity fingerprint for the operator, not the security boundary; the HMAC is.

> **Key management.** With no `Attachments:MasterKey` in configuration the gateway generates
> one and writes it to `App_Data/attachment-key.bin` so uploads survive a restart. That is a
> development convenience, not a production posture — a real deployment supplies the key
> through configuration or a secret store. `App_Data/` is git-ignored.

Verify it yourself: upload a file, then look at what actually landed on disk.

```bash
curl -X POST "http://localhost:5180/api/sensors/A4:CF:12:0B:11:01/attachments" -F "file=@./node-config.json"
```

```bash
strings src/SmartX.Api/App_Data/attachments/*.enc
```

Nothing readable comes back. Downloading the attachment returns the original bytes exactly.

---

## Verifying each feature by hand

With the API running:

**Health**

```bash
curl http://localhost:5180/api/health
```

**Register a node**

```bash
curl -X POST http://localhost:5180/api/sensors -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:99:01\",\"displayName\":\"Bed D Moisture\",\"location\":\"Facility A / Zone 3 / Sub-Zone D\",\"category\":\"Environmental\",\"metric\":\"soil_moisture\",\"unit\":\"%\",\"expectedMin\":35,\"expectedMax\":65}"
```

**Reject a malformed MAC** — expect HTTP 400 and a field-level message

```bash
curl -i -X POST http://localhost:5180/api/sensors -H "Content-Type: application/json" -d "{\"macAddress\":\"not-a-mac\",\"displayName\":\"Bad\",\"location\":\"X\",\"metric\":\"m\",\"expectedMin\":0,\"expectedMax\":10}"
```

**Cascade delete** — attach a file and push a few readings to the node registered above,
then remove it. The response itemises what went with it.

```bash
curl -X POST "http://localhost:5180/api/sensors/A4:CF:12:0B:99:01/attachments" -F "file=@./node-config.json"
```

```bash
curl -X POST http://localhost:5180/api/telemetry/ingest -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:99:01\",\"kind\":\"Float\",\"numericValue\":48.2}"
```

```bash
curl -X DELETE http://localhost:5180/api/sensors/A4:CF:12:0B:99:01
```

Expect `attachmentsRemoved`, `telemetryRowsRemoved` and `bufferedReadingsDiscarded` in the
body. Afterwards the device returns 404, the attachment download returns 404, its `.enc`
file is gone from `App_Data/attachments/`, and `/api/archive/stats` lists no rows for it —
including after the next flush cycle, which is what the buffered-readings purge is for.
That same endpoint reports `foreignKeysEnforced: true`, confirming the cascade is done by
the database and not by the application remembering to.

> **If an upload returns nothing and curl reports `(26) Failed to open/read local data`**,
> you are almost certainly in Git Bash on Windows with a `;type=` or `;filename=` suffix on
> the `-F` argument — that curl build fails to open the file before sending anything, so the
> API is never reached. Drop the suffix: curl infers the content type from the extension,
> and the API records `image/png` for a `.png` on its own.

**Generics — push a float, an int and a bool through one endpoint**

```bash
curl -X POST http://localhost:5180/api/telemetry/ingest -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:11:01\",\"kind\":\"Float\",\"numericValue\":47.4}"
```

```bash
curl -X POST http://localhost:5180/api/telemetry/ingest -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:22:01\",\"kind\":\"Integer\",\"numericValue\":845}"
```

```bash
curl -X POST http://localhost:5180/api/telemetry/ingest -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:33:01\",\"kind\":\"Boolean\",\"booleanValue\":true}"
```

Each response reports `payloadTypeName` as `Single`, `Int32` and `Boolean` respectively —
the same endpoint, three concrete generic instantiations.

**Trip an anomaly** — push a value far outside the envelope, then watch that node's tile
turn critical and jump to the top of the triage feed

```bash
curl -X POST http://localhost:5180/api/telemetry/ingest -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:11:01\",\"kind\":\"Float\",\"numericValue\":140}"
```

**Jagged-array burst**

```bash
curl -X POST http://localhost:5180/api/telemetry/batch -H "Content-Type: application/json" -d "{\"macAddress\":\"A4:CF:12:0B:11:01\",\"samples\":[48.1,47.9,48.4,49.0,61.2]}"
```

The response reports how many jagged rows were staged, the dimensions of the aligned
`double[,]` window, its column means, and how many readings were promoted into `List<T>`.

**Operator overloading — two meters in the same unit**

```bash
curl "http://localhost:5180/api/telemetry/aggregate?left=A4:CF:12:0B:22:01&right=A4:CF:12:0B:22:02"
```

**Operator overloading — mismatched units are refused**

```bash
curl "http://localhost:5180/api/telemetry/aggregate?left=A4:CF:12:0B:22:01&right=A4:CF:12:0B:11:01"
```

**Recursion — validate and render the deployment tree**

```bash
curl http://localhost:5180/api/topology/validate
```

**Recursion — resolve one device's path**

```bash
curl "http://localhost:5180/api/topology/path/A4:CF:12:0B:22:01"
```

**File attachment**

```bash
curl -X POST "http://localhost:5180/api/sensors/A4:CF:12:0B:11:01/attachments" -F "file=@./node-config.json"
```

---

## Project layout

```
SmartX-PoE/
├── SmartX.slnx
├── docker-compose.yml
├── README.md
├── src/
│   ├── SmartX.Core/                    shared domain, referenced by both ends
│   │   ├── Collections/
│   │   │   └── TelemetryRingBuffer.cs      custom O(1) fixed window
│   │   ├── Commands/
│   │   │   └── CommandHistory.cs           undo stack
│   │   ├── Contracts/                      DTOs and validation attributes
│   │   │   └── TopologyContracts.cs        mesh, route and history DTOs (and four more files)
│   │   ├── Engagement/                     integrity scoring, issues, operator progress
│   │   ├── Graph/                          Part 3: the mesh as a graph
│   │   │   ├── SitePlan.cs                 node positions and radio range
│   │   │   ├── MeshGraph.cs                adjacency list and link costs
│   │   │   ├── MeshGraph.Traversal.cs      BFS, DFS components, Tarjan
│   │   │   ├── MeshGraph.SpanningTree.cs   Prim, Kruskal, union-find
│   │   │   └── MeshReport.cs               runs them all for one view of the mesh
│   │   ├── Insights/
│   │   │   ├── ActionPredictor.cs          suggested actions
│   │   │   └── TrendForecaster.cs
│   │   ├── Models/
│   │   ├── Streaming/
│   │   │   ├── AlertTracker.cs             hash sets of active alerts
│   │   │   ├── OperatorTime.cs             SAST parsing for the history log
│   │   │   └── TimelineStore.cs            one AVL tree per node
│   │   ├── Telemetry/
│   │   │   ├── SensorReading.cs            operator overloading
│   │   │   ├── TelemetryBatchBuffer.cs     jagged and multi-dimensional arrays
│   │   │   └── TelemetryPacket.cs          generics
│   │   ├── Topology/
│   │   │   └── DeploymentValidator.cs      recursion over the deployment profile
│   │   └── Trees/
│   │       └── AvlTree.cs                  Part 3: self-balancing tree, range queries
│   ├── SmartX.Api/                     ASP.NET Core Minimal API
│   │   ├── Program.cs                      endpoint definitions
│   │   ├── Dockerfile
│   │   ├── Data/
│   │   │   ├── GatewayDbContext.cs         SQLite schema
│   │   │   ├── GatewayStore.cs
│   │   │   ├── HistoryPreloader.cs         fills the trees from the archive at startup
│   │   │   └── TelemetryArchiveWriter.cs   batched archive writes
│   │   └── Services/
│   │       ├── SensorRegistry.cs           live devices, keyed by MAC
│   │       ├── TelemetryPipeline.cs        FIFO and priority queues
│   │       ├── CommandCenter.cs            manual overrides
│   │       ├── StreamHub.cs                timelines and alerts
│   │       ├── TelemetrySimulator.cs       the simulated mesh, with fault injection
│   │       └── …                           attachments, issues, operators, shift summary
│   └── SmartX.Client/                  Blazor WebAssembly console
│       ├── Dockerfile
│       ├── nginx.conf
│       ├── Components/                     tiles, charts, chips, RouteBlock
│       ├── Layout/                         shell, navigation, module colours
│       ├── Pages/
│       │   ├── Home.razor
│       │   ├── Dashboard.razor
│       │   ├── Ingestion.razor             Pillar 01
│       │   ├── CommandStream.razor         Pillar 02
│       │   ├── Topology.razor              Pillar 03
│       │   ├── Issues.razor
│       │   └── About.razor
│       ├── Services/                       API client and per-page session state
│       └── wwwroot/
├── tests/
│   └── SmartX.Core.Tests/              xUnit: AVL tree, history log, mesh graph
├── tools/
│   └── SmartX.TreeBench/               tree against linear scan benchmark
├── docs/                               Part 1 research report and figures
└── video/                              Remotion project for the walkthrough video
```

---

## Troubleshooting

**"Gateway unreachable" in the sidebar**
The API is not running or is on a different port. Check `curl http://localhost:5180/api/health`,
then confirm `ApiBaseUrl` in `src/SmartX.Client/wwwroot/appsettings.json` matches.

**Browser console shows a CORS error**
The client's origin is not in `AllowedClientOrigins` in `src/SmartX.Api/appsettings.json`.
Add it and restart the API.

**`dotnet build` fails with "file is locked by SmartX.Api"**
A previous `dotnet run` is still holding the output. Stop it with Ctrl-C in its terminal,
then rebuild.

**Every tile reads Offline**
The simulator marks a node offline after 25 seconds of silence. If the whole fleet is
offline, the API restarted and the grid has not received a fresh tick yet — wait a couple of
seconds, or check the API's terminal for `Seeded 12 simulated Smart-X nodes.`

**The history log says "Still loading archived history"**
The trees are filled from the archive in the background after startup. The page works
meanwhile with the readings loaded so far. It takes about a second for 200,000 readings.

**A node shows Offline on the topology map, or a route changed by itself**
The simulator makes a node fall silent for 30–48 seconds now and then, and the mesh treats a
node with no reading for 30 seconds as down. Wait a few seconds and it comes back.

**Upload rejected**
Attachments are capped at 25 MB and limited to config, log, image and firmware extensions.
The error message names the extension it refused.
