# Changelog

All notable changes to `Glacier.Graph` are documented here.

## v1.4.0 (2026-12-30)

- **Pillar 23 `CodeGraph` v2 (`PR #17`, `PR #19`):** Incremental delta indexing (direct `.git/HEAD` resolution + parallel `FileSystemEnumerable` stat scan: 52 PolarsPlus repos in `111 ms`, `0` `git.exe` spawns), cross-repo `.csproj` manifest scanner (`depends_on_repo` / `references_assembly`), opt-in isolated Roslyn C# semantic disambiguation sidecar (`glacier-codegraph-roslyn`), and compact MCP schemas/projections.
- Added local multi-language `CodeGraph` subsystem (`Glacier.Graph.CodeGraph`): `CodeLanguageScanner` (C#, Python, TS/JS, Rust, C/C++/CUDA/HIP with comment/string masking), `CodeGraphIndexer` (two-pass cross-file imports, inheritance, call, and type-reference graph builder with symlink containment), and `CodeGraphQuery` (`FindSymbols`, `FindCallers`, `FindImpact`, `GetFileOutline`).
- Added 5 zero-reflection MCP tools to `GraphMcpServer`: `index_codebase`, `find_symbol`, `find_callers`, `find_impact`, and `get_file_outline`, confined via `GLACIER_GRAPH_CODE_DIR` (falling back to `GLACIER_GRAPH_DATA_DIR`).

## v1.3.0

- Added cross-platform `OsPagePrefetch` (`PrefetchVirtualMemory` on Windows, `madvise(MADV_WILLNEED)` on Linux, safe no-op elsewhere) for memory-mapped CSR graph files.
- Added `prefetchOnOpen` constructor option and coarse range/section prefetch APIs (`PrefetchTopology()`, `PrefetchWeights()`, `PrefetchAll()`, `PrefetchFileRange()`, `PrefetchNode()`, `PrefetchNodes()`) to `CsrGraphStore` (bounds-clamped and safe in non-MMF LRU mode), accelerating cold 3-hop traversal (`2.59x–5.88x`) and cold Dijkstra (`1.86x–1.95x`).
- Empirical R&D gate: Evaluated and reverted per-frontier inner-loop prefetch inside `CsrGraphSearch` due to syscall overhead regressions (`0.46x–0.71x` cold, `13.8x` slower warm).

## v1.2.1

- Added `GLACIER_GRAPH_DATA_DIR` path-jailing (`ResolveSafePath`) in `GraphMcpServer` and `Glacier.Graph.Host` to block directory traversal (`..`) and out-of-root `save_graph` / `load_graph` paths.
- Added `FlagNeighborsSorted` (`GCSR` v3 header flag), sorted CSR adjacency tracking (`IsSorted`), `TryFindNeighborIndex`, `IntersectCommonNeighbors`, and `PersonalizedPageRank` kernels in `CsrKernels`.
- Updated `GraphMcpServer` server info reporting to read the assembly version dynamically.

## v1.1.0

- **Weighted CSR v2 Format & CSR Dijkstra:** `CsrGraphCompiler` and `CsrGraphStore` persist, memory-map, and page per-edge `float` weights (`GCSR` v2 while preserving `v1` compatibility), enabling weighted `CsrGraphSearch.FindShortestPathDijkstra` including `0.0f` edges.
- **Concurrency Safety & Compact Serialization:** Synchronized read/write scopes (`GraphStore : IDisposable`) across `Array.Resize`, added atomic `EdgeEnumerator` snapshots, and eliminated pre-allocated capacity bloat in `.bin` and `.csr` files.
- **CSR Bounds & File Validation:** Enforced strict header/offset/byte-length checks (`InvalidDataException`), safe out-of-bounds internal ID checks, partial EOF page zeroing, and 64-bit `long` LRU access counters.
- **Native AOT MCP Server (`GraphMcpServer`):** Replaced dynamic JSON serialization with source-generated `GraphMcpJsonContext`, atomic store swaps on `load_graph`, and opt-in `stderr` tracing (`GLACIER_GRAPH_MCP_DEBUG=1`).
