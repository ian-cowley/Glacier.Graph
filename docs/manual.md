# Glacier.Graph User Manual

## 1. Dynamic In-Memory Graphs (`GraphStore`)

`GraphStore` (`Glacier.Graph.Storage`) stores nodes and directed weighted edges in contiguous primitive arrays backed by a `ReaderWriterLockSlim`. Dispose it when finished.

```csharp
using Glacier.Graph.Storage;

using var store = new GraphStore(initialNodeCapacity: 100_000, initialEdgeCapacity: 500_000);

int idA = store.AddNode("Alice", "{\"role\":\"engineer\"}");
store.AddEdge("Alice", "Bob", "MENTORS", weight: 1.0f); // Creates "Bob" automatically
store.AddEdge("Bob", "Carol", "REVIEWS", weight: 0.5f);

var edges = store.GetOutwardEdges("Alice");
while (edges.MoveNext())
{
    string target = store.GetExternalId(edges.CurrentTargetNodeId);
    string rel = store.GetRelationType(edges.CurrentRelationId);
    edges.Advance();
}
```

### Saving & Reloading (`GLGR` v2 `.bin`)

`SaveToDisk` serializes only populated node and edge slots atomically through a temp file and throws `InvalidDataException` if a loaded file fails header or bounds checks:

```csharp
store.SaveToDisk("graph_database.bin");
using GraphStore revived = GraphStore.LoadFromDisk("graph_database.bin");
```

---

## 2. Traversals (`GraphSearch` & `TraversalScratchWorkspace`)

`GraphSearch` wraps read-locked queries over a `GraphStore`:

```csharp
using Glacier.Graph.Traversal;

var search = new GraphSearch(store);

// Convenience string APIs
List<string> bfs = search.FindShortestPath("Alice", "Carol");
List<string> dfs = search.FindPathDfs("Alice", "Carol");
List<string> dij = search.FindShortestPathDijkstra("Alice", "Carol");
List<string> neighbors = search.FindNeighborhood("Alice", maxHops: 2);
List<GraphTriplet> triplets = search.FindNeighborhoodTriplets("Alice", maxHops: 2, maxEdgesPerNode: 32);

// Zero-allocation Span<int> APIs
Span<int> buffer = stackalloc int[256];
int pathLen = search.FindShortestPathDijkstra(startInternalId, targetInternalId, buffer);
```

To share scratch buffers explicitly across repeated queries instead of relying on `[ThreadStatic]` buffers, rent a `TraversalScratchWorkspace`:

```csharp
using var ws = TraversalScratchWorkspace.Rent(initialCapacity: store.NodeCount + 1);
int hops = search.FindShortestPath(1, 42, buffer, ws);
```

---

## 3. Static CSR Storage & Search (`CsrGraphCompiler`, `CsrGraphStore`, `CsrGraphSearch`)

Compile a `GraphStore` into a compact static `GCSR` v3 file (per-node neighbor slices sorted by `(TargetNodeId, RelationId, Weight)`):

```csharp
CsrGraphCompiler.CompileFromForwardStar(store, "graph.csr");
```

Open `CsrGraphStore` in either memory-mapped mode or bounded software LRU page-cache mode:

```csharp
// Mode A: Direct Memory-Mapped File (zero-copy Span<int> / Span<float> slices)
using var mmfStore = new CsrGraphStore("graph.csr", useMemoryMapping: true);

// Mode A2: Memory-mapped with automatic OS page prefetch on open
using var prefetchedStore = new CsrGraphStore(
    "graph.csr",
    maxMemoryBytes: 256 * 1024,
    useMemoryMapping: true,
    prefetchOnOpen: true);

// Or issue targeted coarse section / node prefetches before cold queries
if (CsrGraphStore.IsOsPagePrefetchSupported)
{
    mmfStore.PrefetchTopology(); // rowOffsets + columnIndices
    mmfStore.PrefetchWeights();  // edgeWeights
    mmfStore.PrefetchAll(includeWeights: true);
}

// Mode B: Fixed 256 KB 4 KB software LRU page cache (out-of-core execution)
using var pagedStore = new CsrGraphStore("graph.csr", maxMemoryBytes: 256 * 1024, useMemoryMapping: false);

var csrSearch = new CsrGraphSearch(mmfStore);
List<string> shortest = csrSearch.FindShortestPathDijkstra("Alice", "Carol");
```

`CsrGraphStore` also exposes `TryGetNeighbors`, `TryGetNeighborsAndWeights`, `CountCommonNeighbors`, `GetOutwardEdges`, `IsSorted`, `PrefetchFileRange(offset, byteLength)`, `PrefetchNode(internalId, includeWeights)`, and `PrefetchNodes(internalIds, includeWeights)`. All `Prefetch*` methods clamp ranges to the mapped file bounds and act as safe no-ops in non-MMF LRU mode.

---

## 4. SIMD Adjacency Kernels (`CsrKernels`)

`Glacier.Graph.Kernels.CsrKernels` exposes vectorized kernels operating over contiguous `ReadOnlySpan<int>` adjacency slices:

- `ContainsNeighbor(neighbors, targetId)` / `TryFindNeighborIndex` / `IndexOfNeighbor`
- `ComputeDegrees(rowOffsets, startNode, destination)`
- `CountCommonNeighbors(a, b, isSorted)` / `IntersectCommonNeighbors(a, b, destination, isSorted)`
- `PersonalizedPageRank(...)` for seed-biased random-walk scoring over CSR offsets and target indices

---

## 5. MCP Server Host

For configuring `Glacier.Graph.Host` (`glacier-graph`) with Claude Desktop, Antigravity, or any stdio JSON-RPC 2.0 client, see [docs/mcp.md](mcp.md).
