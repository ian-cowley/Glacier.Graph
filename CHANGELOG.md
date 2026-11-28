# Changelog

All notable changes to `Glacier.Graph` are documented here.

## v1.2.1

- Added `GLACIER_GRAPH_DATA_DIR` path-jailing (`ResolveSafePath`) in `GraphMcpServer` and `Glacier.Graph.Host` to block directory traversal (`..`) and out-of-root `save_graph` / `load_graph` paths.
- Added `FlagNeighborsSorted` (`GCSR` v3 header flag), sorted CSR adjacency tracking (`IsSorted`), `TryFindNeighborIndex`, `IntersectCommonNeighbors`, and `PersonalizedPageRank` kernels in `CsrKernels`.
- Updated `GraphMcpServer` server info reporting to read the assembly version dynamically.

## v1.1.0

- **Weighted CSR v2 Format & CSR Dijkstra:** `CsrGraphCompiler` and `CsrGraphStore` persist, memory-map, and page per-edge `float` weights (`GCSR` v2 while preserving `v1` compatibility), enabling weighted `CsrGraphSearch.FindShortestPathDijkstra` including `0.0f` edges.
- **Concurrency Safety & Compact Serialization:** Synchronized read/write scopes (`GraphStore : IDisposable`) across `Array.Resize`, added atomic `EdgeEnumerator` snapshots, and eliminated pre-allocated capacity bloat in `.bin` and `.csr` files.
- **CSR Bounds & File Validation:** Enforced strict header/offset/byte-length checks (`InvalidDataException`), safe out-of-bounds internal ID checks, partial EOF page zeroing, and 64-bit `long` LRU access counters.
- **Native AOT MCP Server (`GraphMcpServer`):** Replaced dynamic JSON serialization with source-generated `GraphMcpJsonContext`, atomic store swaps on `load_graph`, and opt-in `stderr` tracing (`GLACIER_GRAPH_MCP_DEBUG=1`).
