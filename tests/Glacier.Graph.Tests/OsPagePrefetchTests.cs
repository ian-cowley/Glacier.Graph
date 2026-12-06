using System;
using System.IO;
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;
using Xunit;

namespace Glacier.Graph.Tests;

public class OsPagePrefetchTests : IDisposable
{
    private readonly string _tempDir;

    public OsPagePrefetchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"glacier_graph_prefetch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void OsPagePrefetch_IsSupportedOnWindowsAndLinux_AndPrefetchApisExecuteCleanly()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.True(CsrGraphStore.IsOsPagePrefetchSupported);
        }

        string csrPath = Path.Combine(_tempDir, "sample.gcsr");
        using (var store = new GraphStore())
        {
            for (int i = 1; i < 64; i++)
            {
                store.AddEdge($"N{i}", $"N{i + 1}", "NEXT", 1.0f);
                if (i + 5 <= 64) store.AddEdge($"N{i}", $"N{i + 5}", "SKIP", 0.5f);
            }
            CsrGraphCompiler.CompileFromForwardStar(store, csrPath);
        }

        // 1. MMF store with prefetchOnOpen=true + explicit Prefetch* APIs
        using (var csr = new CsrGraphStore(csrPath, maxMemoryBytes: 64 * 1024, useMemoryMapping: true, prefetchOnOpen: true))
        {
            Assert.True(csr.IsMemoryMapped);
            csr.PrefetchAll();
            csr.PrefetchTopology();
            csr.PrefetchWeights();
            csr.PrefetchFileRange(0, 1024 * 1024); // clamps safely beyond EOF
            csr.PrefetchNode(1, includeWeights: true);
            csr.PrefetchNode(-1); // out-of-range no-op
            csr.PrefetchNodes([1, 2, 3, 10, 999999], includeWeights: true);

            var search = new CsrGraphSearch(csr);
            Span<int> path = stackalloc int[64];
            int len = search.FindShortestPath(1, 64, path);
            Assert.True(len >= 2);
            int dijLen = search.FindShortestPathDijkstra(1, 64, path);
            Assert.True(dijLen >= 2);
        }

        // 2. Non-MMF LRU page cache store safely ignores VM prefetch calls
        using (var csrLru = new CsrGraphStore(csrPath, maxMemoryBytes: 16 * 1024, useMemoryMapping: false, prefetchOnOpen: true))
        {
            Assert.False(csrLru.IsMemoryMapped);
            csrLru.PrefetchAll();
            csrLru.PrefetchTopology();
            csrLru.PrefetchWeights();
            csrLru.PrefetchFileRange(0, 4096);
            csrLru.PrefetchNode(1, includeWeights: true);
            csrLru.PrefetchNodes([1, 2, 3], includeWeights: true);

            var searchLru = new CsrGraphSearch(csrLru);
            Span<int> path = stackalloc int[64];
            int len = searchLru.FindShortestPath(1, 64, path);
            Assert.True(len >= 2);
        }
    }
}
