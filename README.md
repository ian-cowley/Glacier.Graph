![Glacier.Graph Banner](assets/banner.jpg)

# Glacier.Graph

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet](https://img.shields.io/nuget/v/Glacier.Graph.svg)](https://www.nuget.org/packages/Glacier.Graph/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-06b6d4.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Graph` is an embedded graph database and traversal library for `.NET 10+` built for knowledge graphs, dependency indices, and agent memory stores. You can mutate directed weighted edges in RAM, run BFS, DFS, Dijkstra, k-hop neighborhoods, or Personalized PageRank, and compile static graphs to memory-mapped `.gcsr` files—or expose them over stdio to MCP clients with `Glacier.Graph.Host`.

Instead of allocating `Node` and `Edge` reference objects on the managed heap, `GraphStore` packs topology into 1-based primitive Forward-Star arrays protected by `ReaderWriterLockSlim`, and `CsrGraphCompiler` writes sorted Compressed Sparse Row (`GCSR` v3) images. Traversals rent generation-tagged scratch arrays via `TraversalScratchWorkspace` (`0 B/op` steady state), while `CsrKernels` vectorizes neighbor scans and set intersections with AVX-512, AVX2, and NEON intrinsics.

![Glacier.Graph Overview](assets/overview.jpg)

## Quick Start

```powershell
dotnet add package Glacier.Graph
```

Build a Forward-Star graph, query shortest paths, and compile to a memory-mapped `GCSR` file:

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

## Capabilities & Highlights

- **Mutable Forward-Star Graphs (`GraphStore`):** Add nodes and weighted directed edges (`weight >= 0`), read outward slices safely under `ReaderWriterLockSlim`, and persist compact `GLGR` v2 `.bin` snapshots atomically.
- **Static CSR & OS Page Prefetch (`CsrGraphCompiler`, `CsrGraphStore`):** Compile sorted `GCSR` v3 images and open them via zero-copy `MemoryMappedFile` spans (with `PrefetchVirtualMemory` / `madvise(MADV_WILLNEED)` lookahead) or a bounded 4 KB software LRU page cache.
- **Zero-Allocation Traversals (`GraphSearch`, `CsrGraphSearch`):** Run unweighted BFS, DFS, weighted Dijkstra, k-hop neighborhoods, and triplet queries (`FindNeighborhoodTriplets`) over `TraversalScratchWorkspace` buffers.
- **SIMD Neighbor Kernels (`CsrKernels`) & MCP Host (`Glacier.Graph.Host`):** Vectorize `ContainsNeighbor`, `CountCommonNeighbors`, `IntersectCommonNeighbors`, and `PersonalizedPageRank`, or run `GraphMcpServer` confined inside `GLACIER_GRAPH_DATA_DIR`.
- **Local Multi-Language CodeGraph (`Glacier.Graph.CodeGraph`):** Index C#, Python, TypeScript/JavaScript, Rust, and C/C++/CUDA/HIP repositories into `GraphStore` with zero cloud calls for ranked symbol search, caller lookup, impact blast-radius analysis, and file outlines over MCP (`GLACIER_GRAPH_CODE_DIR`).

## Benchmarks

Measured on AMD Ryzen AI 9 HX 370 (`.NET 10.0.15` Release x64, 50,000-node graph unless noted):

| Operation | Throughput | Latency | Steady Alloc | Notes |
| :--- | ---: | ---: | ---: | :--- |
| BFS / DFS (`Span<int>` scratch) | `7,294` / `10,194 ops/s` | `137.09` / `98.10 us` | `0 B/op` | Pooled `TraversalScratchWorkspace` |
| CSR MMF BFS / Dijkstra | `9,147` / `601 ops/s` | `109.33` / `1,662.53 us` | `0 B/op` | Memory-mapped `GCSR` |
| Cold Out-of-Core 3-Hop (`500K` nodes, `139 MB`) | — | `69.23 ms -> 11.78 ms` | `0 B/op` | `5.88x` faster with `PrefetchTopology()` |
| `CsrKernels.ContainsNeighbor` (64) | `887.3 MOps/s` | — | `0 B` | `114.3x` vs `7.8 MOps/s` scalar |

## Go Deeper

- [Getting Started Tutorial](docs/tutorials/01_getting_started.md) — First Forward-Star graph and memory-mapped CSR query
- [User Manual](docs/manual.md) — `GraphStore`, `GraphSearch`, `CsrGraphCompiler`, `CsrGraphStore`, and `CsrKernels`
- [MCP Host Guide](docs/mcp.md) — Client setup, path jailing, and tool schemas for `Glacier.Graph.Host`
- [Architecture](docs/architecture.md) — Forward-Star arrays, `GLGR` v2 / `GCSR` v3 layouts, and OS prefetch design
- [Benchmarks](docs/benchmarks.md) · [Sample Demo](samples/Glacier.Graph.Demo/Program.cs) · [Changelog](CHANGELOG.md)

## Part of the Glacier Ecosystem

`Glacier.Graph` provides relational topology and PageRank kernels across the **[Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem)**:

- [Glacier.Rag](https://github.com/ian-cowley/Glacier.Rag) — Fuses `CsrKernels.PersonalizedPageRank` with `HnswVectorIndex` for HippoRAG
- [Glacier.MemEx](https://github.com/ian-cowley/Glacier.MemEx) — Entity co-occurrence spreading activation over episodic agent memories
- [Glacier.Bundle](https://github.com/ian-cowley/Glacier.Bundle) — Embeds 2-hop `GraphStore` / `CsrGraphStore` neighborhoods into prompt frames
- [Glacier.Vector](https://github.com/ian-cowley/Glacier.Vector) — Companion SIMD vector similarity engine

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · Developed with Antigravity (Google DeepMind) and Claude · [MIT License](LICENSE)

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
