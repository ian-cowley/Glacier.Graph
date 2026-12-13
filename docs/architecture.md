# Glacier.Graph Architecture (`v1.3.0`)

`Glacier.Graph` splits dynamic write workloads from read-heavy analytical traversals across two binary representations: a mutable Forward-Star array store (`GraphStore`) and a read-only Compressed Sparse Row store (`CsrGraphStore`).

## 1. Storage & Compilation Pipeline

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
flowchart LR
    Mut["AddNode / AddEdge(weight)"] --> FS["GraphStore\n(Forward Star Arrays + RWLock)"]
    FS -- "SaveToDisk (.bin)\nGLGR v2 Compact" --> Bin["GLGR Binary Snapshot"]
    Bin -- "LoadFromDisk" --> FS
    FS -- "CsrGraphCompiler\n(.csr / .gcsr v3)" --> CSR["GCSR Image\nSorted Offsets + Cols + Rels + Weights"]
    CSR -- "useMemoryMapping: true" --> MMF["MemoryMappedFile View\nZero-Copy Spans"]
    CSR -- "useMemoryMapping: false" --> LRU["4 KB LRU Page Cache\nBounded maxMemoryBytes"]
```

### Forward-Star Store (`GraphStore`)
Instead of allocating `Node` and `Edge` reference objects, `GraphStore` stores graph topology in 1-based primitive arrays (`1 .. NodeCount`, `1 .. EdgeCount`):
- `_head[nodeId]`: Head edge slot index for outward edges (`0` when degree is zero).
- `_to[edgeIdx]`: Target internal node ID.
- `_relation[edgeIdx]`: Interned relation predicate ID.
- `_next[edgeIdx]`: Next outward edge index for the source node (`0` marks the end of the list).
- `_weights[edgeIdx]`: Finite non-negative `float` weight (rejects `NaN`, `Infinity`, and negative weights).
- `_nodeMetadata[nodeId]`: Optional node metadata string.

`ReaderWriterLockSlim` protects array growth (`Array.Resize`) during concurrent reads. Internal enumerators (`RawEdgeEnumerator`) hold the store read lock without allocating, while public `GetOutwardEdges` calls copy outward slices under lock into an `EdgeEnumerator` snapshot so callers cannot observe torn arrays. `SaveToDisk` serializes only active `[0 .. Count]` slices (`GLGR` v2) through atomic temp-file writes.

### Static CSR (`CsrGraphCompiler` & `CsrGraphStore`)
`CsrGraphCompiler.CompileFromForwardStar` holds the read lock on `GraphStore`, sorts each node's outward edges by `(TargetNodeId, RelationId, Weight)` using pooled scratch chunks (`ArrayPool<T>.Shared`, keeping buffers below the 85 KB LOH threshold), and writes **`GCSR` v3**:

| Section | Layout | Notes |
| :--- | :--- | :--- |
| Header | `"GCSR"`, `int32` version (`3`), `NodeCount`, `EdgeCount`, `Flags` | Sets `FlagNeighborsSorted` (`1 << 0`); v1/v2 readers remain supported |
| Relation Dictionary | `(string, int32)` x `RelCount` | Interned edge predicate IDs |
| Node ID & Metadata | `(string, int32)` map + active `string[NodeCount + 1]` | Bijective external <-> internal ID mapping |
| `rowOffsets` | `int32[NodeCount + 2]` | Contiguous slice offsets per 1-based node |
| `columnIndices` | `int32[EdgeCount]` | Sorted target internal node IDs |
| `edgeRelations` | `int32[EdgeCount]` | Parallel relation type IDs |
| `edgeWeights` | `float32[EdgeCount]` | Parallel non-negative edge weights (`v2+`) |

`CsrGraphStore` validates magic bytes, version bounds, counts, and total stream byte length before creating a `MemoryMappedFile` or initializing a fixed-size 4 KB LRU page cache with 64-bit monotonic access timestamps (`_accessCounter`) and partial EOF byte zeroing.

### OS Lookahead Page Prefetching (`OsPagePrefetch`)
`OsPagePrefetch` resolves `PrefetchVirtualMemory` (`kernel32.dll`) on Windows and `madvise(..., MADV_WILLNEED)` (`libc.so.6`, page-aligned to 4 KB boundaries) on Linux via unmanaged function pointers, falling back to a safe no-op on other platforms or in non-MMF LRU mode. `CsrGraphStore` exposes coarse single-syscall section APIs (`prefetchOnOpen`, `PrefetchTopology()`, `PrefetchWeights()`, `PrefetchAll()`, `PrefetchFileRange()`, `PrefetchNode()`, and `PrefetchNodes()`) clamped to the mapped view bounds. Per-frontier `OsPagePrefetch` calls inside `CsrGraphSearch` inner BFS/Dijkstra loops were tested and rejected because per-hop syscall transitions regressed cold (`0.46x–0.71x`) and warm (`13.8x` slower) traversal latency.

## 2. Generation-Tagged Scratch Workspaces & Kernels

`TraversalScratchWorkspace` rents visited tags, parent pointers, queue/stack buffers, and binary min-heap arrays from `ArrayPool<int>.Shared` / `ArrayPool<float>.Shared`. Calling `NextGeneration` advances an integer generation tag in $O(1)$ without zeroing the full visited array except on `int.MaxValue` wraparound, eliminating heap allocations across `GraphSearch` and `CsrGraphSearch`.

`CsrKernels` selects `Vector512<int>` (AVX-512), `Vector256<int>` (AVX2), `Vector128<int>` (SSE/AdvSIMD), or scalar loops for membership scans (`BitOperations.TrailingZeroCount`), batched degree subtraction, sorted/SIMD set intersection, and Personalized PageRank.

## 3. Native AOT MCP Server (`GraphMcpServer`)

`GraphMcpServer` communicates over UTF-8 (no BOM) `stdin`/`stdout` JSON-RPC 2.0 (`2024-11-05`) with source-generated DTOs (`GraphMcpJsonContext`). A `ReaderWriterLockSlim` coordinates concurrent `add_node`/`add_edge`/traversal requests and atomic store disposal/replacement during `load_graph`. `ResolveSafePath` locks `save_graph` and `load_graph` inside `GLACIER_GRAPH_DATA_DIR`, rejecting `..` segments and out-of-root paths.
