namespace Glacier.Graph.Tests;

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Graph.Kernels;
using Glacier.Graph.Mcp;
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;
using Xunit;

public sealed class Wave1bSecurityHardeningTests
{
    [Fact]
    public void PersonalizedPageRank_Span_RejectsMalformedCsrAndInvalidParams()
    {
        int[] badRowOffsets = [0, 0, 5, 5]; // end=5 > colIndices.Length=2
        int[] colIndices = [1, 2];
        float[] weights = [1f, 1f];
        int[] seeds = [1];
        float[] seedWeights = [1f];
        float[] outScores = new float[3];

        Assert.Throws<ArgumentException>(() =>
            CsrKernels.PersonalizedPageRank(badRowOffsets, colIndices, weights, 2, seeds, seedWeights, outScores));

        int[] validOffsets = [0, 0, 1, 2];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CsrKernels.PersonalizedPageRank(validOffsets, colIndices, weights, 2, seeds, seedWeights, outScores, alpha: float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CsrKernels.PersonalizedPageRank(validOffsets, colIndices, weights, 2, seeds, seedWeights, outScores, alpha: 1.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CsrKernels.PersonalizedPageRank(validOffsets, colIndices, weights, 2, seeds, seedWeights, outScores, maxIterations: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CsrKernels.PersonalizedPageRank(validOffsets, colIndices, weights, 2, seeds, seedWeights, outScores, tolerance: float.NaN));
    }

    [Fact]
    public void PersonalizedPageRank_Span_IgnoresNonFiniteWeights()
    {
        int[] rowOffsets = [0, 0, 1, 2];
        int[] colIndices = [2, 1];
        float[] weights = [float.PositiveInfinity, 1.0f];
        int[] seeds = [1];
        float[] seedWeights = [float.PositiveInfinity];
        float[] outScores = new float[3];

        CsrKernels.PersonalizedPageRank(rowOffsets, colIndices, weights, 2, seeds, seedWeights, outScores);

        Assert.True(float.IsFinite(outScores[1]));
        Assert.True(float.IsFinite(outScores[2]));
    }

    [Fact]
    public void CsrGraphStore_CorruptHugeHeader_ThrowsInvalidDataExceptionBeforeAllocating()
    {
        string path = Path.Combine(Path.GetTempPath(), $"glacier_bad_gcsr_{Guid.NewGuid():N}.gcsr");
        try
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write("GCSR");
                bw.Write(3);            // version
                bw.Write(100_000_000);  // huge NodeCount
                bw.Write(100_000_000);  // huge EdgeCount
                bw.Write(0);            // flags
            }

            Assert.Throws<InvalidDataException>(() => new CsrGraphStore(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void GraphStore_CorruptHugeHeader_ThrowsInvalidDataExceptionBeforeAllocating()
    {
        string path = Path.Combine(Path.GetTempPath(), $"glacier_bad_glgr_{Guid.NewGuid():N}.bin");
        try
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write("GLGR");
                bw.Write(2);            // version
                bw.Write(10_000_000);   // nodeCount
                bw.Write(10_000_000);   // edgeCount
                bw.Write(10_000_001);   // nodeCap
                bw.Write(10_000_001);   // edgeCap
            }

            Assert.Throws<InvalidDataException>(() => GraphStore.LoadFromDisk(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task CsrGraphStore_ConcurrentDisposeAndReaders_NeverCrashes()
    {
        string gcsrPath = Path.Combine(Path.GetTempPath(), $"glacier_race_{Guid.NewGuid():N}.gcsr");
        try
        {
            using (var graph = new GraphStore())
            {
                graph.AddEdge("n1", "n2", "rel");
                graph.AddEdge("n2", "n3", "rel");
                graph.AddEdge("n3", "n1", "rel");
                CsrGraphCompiler.CompileFromForwardStar(graph, gcsrPath);
            }

            for (int round = 0; round < 5; round++)
            {
                var store = new CsrGraphStore(gcsrPath, useMemoryMapping: true);
                using var cts = new CancellationTokenSource();
                var readers = new Task[4];
                for (int r = 0; r < readers.Length; r++)
                {
                    readers[r] = Task.Run(() =>
                    {
                        while (!cts.IsCancellationRequested)
                        {
                            try
                            {
                                _ = store.GetNodeDegree(1);
                                var en = store.GetOutwardEdgesByInternalId(1);
                                while (en.MoveNext())
                                {
                                    _ = en.CurrentTargetNodeId;
                                    en.Advance();
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                break;
                            }
                        }
                    });
                }

                await Task.Delay(5);
                store.Dispose();
                cts.Cancel();
                await Task.WhenAll(readers);
            }
        }
        finally
        {
            try { File.Delete(gcsrPath); } catch { }
        }
    }

    [Fact]
    public void GraphMcpServer_RejectsDanglingSymlinkEscapingAllowedDir()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glacier_sym_{Guid.NewGuid():N}");
        string allowedDir = Path.Combine(tempRoot, "allowed");
        string outsideDir = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(allowedDir);
        Directory.CreateDirectory(outsideDir);
        try
        {
            string linkPath = Path.Combine(allowedDir, "escape.gcsr");
            string outsideTarget = Path.Combine(outsideDir, "created_outside.gcsr");
            try
            {
                File.CreateSymbolicLink(linkPath, outsideTarget);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            using var store = new GraphStore();
            using var server = new GraphMcpServer(store, new GraphSearch(store), new MemoryStream(), new MemoryStream(), allowedDir);
            string json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"save_graph\",\"arguments\":{\"filePath\":\"escape.gcsr\"}}}";
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var callParams = doc.RootElement.GetProperty("params");
            var method = typeof(GraphMcpServer).GetMethod("HandleToolCall", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(method);
            bool rejected = false;
            try
            {
                var result = method!.Invoke(server, [callParams]);
                if (result != null)
                {
                    var isErrorProp = result.GetType().GetProperty("IsError");
                    rejected = isErrorProp?.GetValue(result) is true;
                }
            }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is UnauthorizedAccessException)
            {
                rejected = true;
            }
            Assert.True(rejected, "Expected save_graph to reject dangling symlink escaping allowedDir.");
            Assert.False(File.Exists(outsideTarget));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
