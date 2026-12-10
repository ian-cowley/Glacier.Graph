![Glacier.Graph Banner](assets/banner.jpg)

# Glacier.Graph

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet](https://img.shields.io/nuget/v/Glacier.Graph.svg)](https://www.nuget.org/packages/Glacier.Graph/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Graph` is a pure C# in-memory and memory-mapped graph database and traversal library for .NET 10+. It stores vertices and directed weighted edges in flat primitive arrays and static Compressed Sparse Row (`GCSR`) files instead of per-node managed heap objects.

It fits knowledge graphs, code dependency indices, and agent memory stores that need sub-millisecond BFS, DFS, Dijkstra, k-hop neighborhoods, or personalized PageRank without GC pressure. A companion `Glacier.Graph.Host` stdio server exposes graph operations to MCP clients with Native AOT JSON serialization.

## Install

```powershell
dotnet add package Glacier.Graph
```

## Quick Start

```csharp
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;

using var store = new GraphStore(initialNodeCapacity: 10_000, initialEdgeCapacity: 50_000);
store.AddEdge("ServiceA", "ServiceB", "DEPENDS_ON", weight: 5.0f);
store.AddEdge("ServiceA", "Cache", "USES", weight: 0.2f);
store.AddEdge("Cache", "ServiceB", "BACKED_BY", weight: 0.2f);

var search = new GraphSearch(store);
List<string> fewestHops = search.FindShortestPath("ServiceA", "ServiceB");
List<string> lowestCost = search.FindShortestPathDijkstra("ServiceA", "ServiceB");

CsrGraphCompiler.CompileFromForwardStar(store, "deps.csr");
using var csr = new CsrGraphStore("deps.csr", useMemoryMapping: true);
var csrSearch = new CsrGraphSearch(csr);

Span<int> path = stackalloc int[64];
int len = csrSearch.FindShortestPathDijkstra(1, 2, path);
```

## What You Can Do

- **Mutate and snapshot Forward-Star graphs (`GraphStore`):** Add nodes with optional metadata, link weighted directed edges (`weight >= 0.0f`), enumerate edges safely under `ReaderWriterLockSlim`, and serialize compact active arrays to disk (`GLGR` v2 `.bin`).
- **Compile and query static CSR graphs (`CsrGraphCompiler`, `CsrGraphStore`, `OsPagePrefetch`):** Compile `.bin`/in-memory graphs into `GCSR` v3 files with sorted adjacency lists, and read via zero-copy `MemoryMappedFile` spans (with cross-platform `OsPagePrefetch` lookahead via `PrefetchVirtualMemory` on Windows / `madvise(MADV_WILLNEED)` on Linux: `prefetchOnOpen`, `PrefetchTopology()`, `PrefetchWeights()`, `PrefetchAll()`, `PrefetchFileRange()`, `PrefetchNode()`, `PrefetchNodes()`) or a strictly bounded 4 KB software LRU page cache.
- **Run zero-allocation traversals (`GraphSearch` & `CsrGraphSearch`):** Execute unweighted BFS, DFS, weighted Dijkstra, k-hop neighborhoods, and triplet queries (`FindNeighborhoodTriplets`) using pooled generation-tagged buffers in `TraversalScratchWorkspace`.
- **Vectorize neighbor operations (`CsrKernels`):** Run AVX-512, AVX2, and SSE/AdvSIMD `ContainsNeighbor`, `IndexOfNeighbor`, `ComputeDegrees`, `CountCommonNeighbors`, `IntersectCommonNeighbors`, and `PersonalizedPageRank`.
- **Serve graphs over stdio MCP (`Glacier.Graph.Host`):** Run `GraphMcpServer` for `add_node`, `add_edge`, `find_shortest_path`, `find_neighborhood`, `save_graph`, `load_graph`, and `ping` inside a `GLACIER_GRAPH_DATA_DIR` path jail.

## Platform & Compatibility

`Glacier.Graph` targets `.NET 10` (`net10.0`) with Native AOT compatibility (`<IsAotCompatible>true</IsAotCompatible>`). `CsrKernels` selects AVX-512, AVX2, SSE/AdvSIMD, or scalar code paths automatically on x86-64 and ARM64.

## Benchmarks

Measured on this workstation (`.NET 10.0.15` Release x64, `AMD Ryzen AI 9 HX 370`, 50,000-node graph):

| Operation | Throughput | Latency | Steady Alloc | Notes |
| :--- | ---: | ---: | ---: | :--- |
| BFS (string baseline) | 7,919 ops/s | 126.28 us | 4,192 B/op | Managed list output |
| BFS (`Span<int>` scratch) | 7,294 ops/s | 137.09 us | 0 B/op | Pooled `TraversalScratchWorkspace` |
| DFS (`Span<int>` scratch) | 10,194 ops/s | 98.10 us | 0 B/op | Forward-Star array |
| CSR MMF BFS (`Span<int>`) | 9,147 ops/s | 109.33 us | 0 B/op | Memory-mapped `GCSR` |
| CSR MMF Dijkstra (`Span<int>`) | 601 ops/s | 1,662.53 us | 0 B/op | Weighted shortest path |
| Cold Out-of-Core 3-Hop (500K / 12M edges, 139 MB) | — | 69.23 ms -> **11.78 ms** | 0 B/op | **`5.88x` faster** with `PrefetchTopology()` |
| Cold Out-of-Core Dijkstra (500K / 12M edges, 139 MB) | — | 387.83 ms -> **198.43 ms** | 0 B/op | **`1.95x` faster** with `PrefetchWeights()` |
| `CsrKernels.ContainsNeighbor` (64) | 887.3 MOps/s | — | 0 B | `114.3x` vs `7.8 MOps/s` scalar |

See [docs/benchmarks.md](docs/benchmarks.md) for all kernel sizes and reproduction commands.

## Documentation

- [User Manual](docs/manual.md) — `GraphStore`, `GraphSearch`, `CsrGraphCompiler`, `CsrGraphStore`, `CsrGraphSearch`, and `CsrKernels`
- [MCP Host Guide](docs/mcp.md) — Client setup, environment variables, path jailing, and tool schemas for `Glacier.Graph.Host`
- [Architecture](docs/architecture.md) — Forward-Star arrays, `GLGR` v2 / `GCSR` v3 binary layouts, locking, and generation tagging
- [Benchmarks](docs/benchmarks.md) — Complete traversal and SIMD kernel benchmark results
- [Changelog](CHANGELOG.md) — Release history (`v1.1.0` – `v1.3.0`)

## License & Credits

Licensed under the [MIT License](LICENSE).

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
