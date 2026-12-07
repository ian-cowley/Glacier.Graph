# Glacier.Graph Benchmarks

All measurements below were collected on the reference workstation in `Release` x64 configuration during this audit (`50,000` nodes, path lookup from `Node_1` to `Node_25000` over `1,000` iterations; kernel suite across sizes `64` to `4,096`).

## Test Workstation

- **CPU:** AMD Ryzen AI 9 HX 370 (12 cores / 24 logical threads, AVX-512F)
- **Memory & OS:** 31 GB RAM, Windows 11 (`10.0.26300.0`)
- **Runtime:** `.NET 10.0.15` (`.NET SDK 11.0.100`, Release x64)

## Commands

```powershell
# Fast microbenchmark & allocation suite
dotnet run --project benchmarks/Glacier.Graph.Benchmarks/Glacier.Graph.Benchmarks.csproj -c Release

# Full BenchmarkDotNet suite (optional)
dotnet run --project benchmarks/Glacier.Graph.Benchmarks/Glacier.Graph.Benchmarks.csproj -c Release -- --bdn --filter "*"
```

## Traversal Throughput & GC Allocation

| Traversal Mode | Throughput | Latency | Steady-State Alloc |
| :--- | ---: | ---: | ---: |
| BFS (Allocating string baseline) | 7,919 ops/s | 126.28 us | 4,192 B/op |
| BFS (Zero-alloc `Span<int>` scratch) | 7,294 ops/s | 137.09 us | 0 B/op |
| DFS (`Span<int>` scratch) | 10,194 ops/s | 98.10 us | 0 B/op |
| Dijkstra weighted (`Span<int>` scratch) | 567 ops/s | 1,762.16 us | 0 B/op |
| CSR Memory-Mapped BFS (`Span<int>` scratch) | 9,147 ops/s | 109.33 us | 0 B/op |
| CSR Memory-Mapped Dijkstra (`Span<int>` scratch) | 601 ops/s | 1,662.53 us | 0 B/op |

`TraversalScratchWorkspace` eliminates `100.0%` of traversal heap allocations (`4,192 B/op` down to `0 B/op`).

## Cold / Out-of-Core `CsrGraphStore` + `OsPagePrefetch` (`PrefetchVirtualMemory` / `madvise`)

Measured via `CsrGraphStore` (`PrefetchTopology()`, `PrefetchWeights()`) backed by `OsPagePrefetch` on a freshly unbuffered (`FILE_FLAG_NO_BUFFERING`) `139 MB` NVMe `GCSR` v3 graph (`500,000` nodes, `12,000,000` weighted edges) using `dotnet run --project benchmarks/Glacier.Graph.Benchmarks/Glacier.Graph.Benchmarks.csproj -c Release`:

| Cold Traversal Workload | Before (No Prefetch) | After (`PrefetchTopology` / `PrefetchWeights`) | Measured Speedup | Warm 10x Avg |
| :--- | ---: | ---: | ---: | ---: |
| Cold 3-Hop Neighborhood | 69.23 ms | **11.78 ms** | **5.88x faster** | 0.287 ms |
| Cold Weighted Dijkstra (`1 -> 250,000`) | 387.83 ms | **198.43 ms** | **1.95x faster** | 1.663 ms |

> **Empirical R&D Finding (Kept vs Dropped):** Fine-grained per-frontier `PrefetchVirtualMemory` syscalls inside `CsrGraphSearch` inner BFS/Dijkstra loops regressed cold (`0.46x`–`0.71x`) and warm (`13.8x` slower) latency due to per-hop kernel transition overhead on tiny adjacency slices, so inner-loop prefetch calls were dropped and coarse single-syscall section prefetching (`PrefetchTopology()`, `PrefetchWeights()`, `PrefetchAll()`, `prefetchOnOpen`) was kept.

## SIMD Kernel Throughput (`CsrKernels`)

| Kernel & Input Size | Scalar Rate | SIMD Rate | Measured Speedup |
| :--- | ---: | ---: | ---: |
| `ContainsNeighbor` (size 64) | 7.8 MOps/s | 887.3 MOps/s | 114.3x |
| `ContainsNeighbor` (size 256) | 37.4 MOps/s | 351.0 MOps/s | 9.4x |
| `ContainsNeighbor` (size 1024) | 8.5 MOps/s | 99.6 MOps/s | 11.7x |
| `ContainsNeighbor` (size 4096) | 2.2 MOps/s | 20.8 MOps/s | 9.3x |
| `ComputeDegrees` (size 64) | 37.7 MOps/s | 378.4 MOps/s | 10.0x |
| `ComputeDegrees` (size 256) | 9.1 MOps/s | 102.0 MOps/s | 11.2x |
| `ComputeDegrees` (size 1024) | 2.4 MOps/s | 15.4 MOps/s | 6.5x |
| `ComputeDegrees` (size 4096) | 0.6 MOps/s | 3.9 MOps/s | 6.5x |
| `CountCommonNeighbors` (size 64) | 1.480 MOps/s | 11.364 MOps/s | 7.7x |
| `CountCommonNeighbors` (size 256) | 0.076 MOps/s | 1.011 MOps/s | 13.4x |
| `CountCommonNeighbors` (size 1024) | 0.006 MOps/s | 0.062 MOps/s | 11.1x |
| `CountCommonNeighbors` (size 4096) | < 0.001 MOps/s | 0.004 MOps/s | 9.6x |
