# Tutorial 01: Getting Started with Glacier.Graph

Build a mutable graph in `.NET 10`, run shortest-path queries, compile it to a static Compressed Sparse Row (`GCSR`) file, and query the memory-mapped graph with zero heap allocations.

## What You Build

You insert directed weighted edges into `GraphStore`, run BFS and Dijkstra shortest paths, compile the graph to `deps.csr` with `CsrGraphCompiler`, and traverse it from `CsrGraphStore`.

## Step 1: Create the Project

```powershell
dotnet new console -n GraphQuickstart
cd GraphQuickstart
dotnet add package Glacier.Graph
```

## Step 2: Build, Compile, and Query a Graph

Replace `Program.cs` with the following example:

```csharp
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;

using var store = new GraphStore(initialNodeCapacity: 1024, initialEdgeCapacity: 4096);
int serviceA = store.AddNode("ServiceA");
int serviceB = store.AddNode("ServiceB");
store.AddEdge("ServiceA", "ServiceB", "DEPENDS_ON", weight: 5.0f);
store.AddEdge("ServiceA", "Cache", "USES", weight: 0.2f);
store.AddEdge("Cache", "ServiceB", "BACKED_BY", weight: 0.2f);

var search = new GraphSearch(store);
List<string> fewestHops = search.FindShortestPath("ServiceA", "ServiceB");
List<string> lowestCost = search.FindShortestPathDijkstra("ServiceA", "ServiceB");

Console.WriteLine("BFS path:      " + string.Join(" -> ", fewestHops));
Console.WriteLine("Dijkstra path: " + string.Join(" -> ", lowestCost));

// Compile Forward-Star arrays into a sorted GCSR v3 file and memory-map it
CsrGraphCompiler.CompileFromForwardStar(store, "deps.csr");
using var csr = new CsrGraphStore("deps.csr", useMemoryMapping: true);
var csrSearch = new CsrGraphSearch(csr);

Span<int> pathIds = stackalloc int[64];
int length = csrSearch.FindShortestPathDijkstra(serviceA, serviceB, pathIds);
Console.WriteLine($"CSR Dijkstra returned {length} nodes.");
```

## Step 3: Run the Program and Sample Demo

```powershell
dotnet run -c Release
```

To benchmark persistence, `GLGR` v2 reload, and bounded 256 KB out-of-core CSR traversal on a 300,000-node graph:

```powershell
dotnet run --project samples/Glacier.Graph.Demo/Glacier.Graph.Demo.csproj -c Release
```

## Next Steps

- Read the [User Manual](../manual.md) for `TraversalScratchWorkspace`, `OsPagePrefetch` lookahead (`PrefetchTopology` / `PrefetchWeights`), and `CsrKernels` SIMD operations.
- Read the [MCP Host Guide](../mcp.md) to expose `Glacier.Graph.Host` tools inside `GLACIER_GRAPH_DATA_DIR`.
- Review [Architecture](../architecture.md) for `GLGR` v2 and `GCSR` v3 binary layouts.
