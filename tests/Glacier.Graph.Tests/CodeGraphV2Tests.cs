using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Graph.CodeGraph;
using Glacier.Graph.Mcp;
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;
using Xunit;
using Xunit.Abstractions;

namespace Glacier.Graph.Tests
{
    public sealed class CodeGraphV2Tests : IDisposable
    {
        private readonly string _tempDir;
        private readonly ITestOutputHelper _output;

        public CodeGraphV2Tests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), $"glacier_cgv2_{Guid.NewGuid():N}");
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
            }
        }

        [Fact]
        public void GraphStore_RemoveNodesAndCompact_PreservesValidTopologyAndPersists()
        {
            using var store = new GraphStore(initialNodeCapacity: 16, initialEdgeCapacity: 32);
            store.AddEdge("A", "B", CodeGraphRelation.Calls, CodeGraphConfidence.SemanticWeight);
            store.AddEdge("B", "A", CodeGraphRelation.CalledBy, CodeGraphConfidence.SemanticWeight);
            store.AddEdge("B", "C", CodeGraphRelation.Calls, CodeGraphConfidence.HeuristicWeight);
            store.AddEdge("C", "B", CodeGraphRelation.CalledBy, CodeGraphConfidence.HeuristicWeight);
            store.AddEdge("A", "C", CodeGraphRelation.Calls, CodeGraphConfidence.HeuristicWeight);

            Assert.True(store.TryGetEdgeWeight("A", "B", CodeGraphRelation.Calls, out float wSem));
            Assert.Equal(CodeGraphConfidence.SemanticWeight, wSem);
            Assert.True(store.TryGetEdgeWeight("B", "C", CodeGraphRelation.Calls, out float wHeu));
            Assert.Equal(CodeGraphConfidence.HeuristicWeight, wHeu);

            int removed = store.RemoveNodes(["B"], compactIfSparse: false);
            Assert.Equal(1, removed);
            Assert.Equal(2, store.NodeCount); // Live NodeCount reflects removal even before Compact()
            store.Compact();

            Assert.Equal(2, store.NodeCount);
            Assert.Equal(1, store.EdgeCount);
            Assert.False(store.TryGetInternalId("B", out _));
            Assert.False(store.TryGetEdgeWeight("A", "B", CodeGraphRelation.Calls, out _));
            Assert.True(store.TryGetEdgeWeight("A", "C", CodeGraphRelation.Calls, out _));

            string dbPath = Path.Combine(_tempDir, "compacted.bin");
            store.SaveToDisk(dbPath);
            using var revived = GraphStore.LoadFromDisk(dbPath);
            Assert.Equal(2, revived.NodeCount);
            Assert.Equal(1, revived.EdgeCount);
            Assert.True(revived.TryGetEdgeWeight("A", "C", CodeGraphRelation.Calls, out _));
        }

        [Fact]
        public void IncrementalIndex_Sha256Delta_MatchesFullRebuildAfterEditAddDelete()
        {
            WriteFile("Core.cs", """
                namespace Demo;
                public class Core
                {
                    public void Compute() {}
                }
                """);
            WriteFile("Service.cs", """
                using Demo;
                namespace Demo.App;
                public class Service
                {
                    public void Run() { new Core().Compute(); }
                }
                """);
            WriteFile("Obsolete.cs", """
                using Demo;
                namespace Demo.Old;
                public class ObsoleteCaller
                {
                    public void Legacy() { new Core().Compute(); }
                }
                """);

            string dbPath = Path.Combine(_tempDir, "inc.bin");
            var fullOpts = new CodeGraphIndexOptions { IncludeWorkspaceManifest = false };
            var incOpts = new CodeGraphIndexOptions { Incremental = true, IncludeWorkspaceManifest = false };

            var (store, initialStats) = CodeGraphIndexer.IndexDirectory(_tempDir, fullOpts);
            using (store)
            {
                Assert.Equal(3, initialStats.FilesIndexed);
                store.SaveToDisk(dbPath);
            }

            // Revive from disk and run no-op incremental pass
            using var revived = GraphStore.LoadFromDisk(dbPath);
            CodeGraphIndexStats noopStats = CodeGraphIndexer.IndexDirectory(_tempDir, revived, incOpts);
            Assert.True(noopStats.Incremental);
            Assert.Equal(0, noopStats.FilesReindexed);
            Assert.Equal(0, noopStats.FilesRemoved);
            Assert.Equal(3, noopStats.FilesUnchanged);

            // Edit 1 file (body + line shift), add 1 file, delete 1 file
            WriteFile("Core.cs", """
                namespace Demo;
                public class Core
                {
                    // Updated comment shifts line numbers
                    public void Helper() {}
                    public void Compute() { Helper(); }
                }
                """);
            WriteFile("NewClient.cs", """
                using Demo;
                namespace Demo.Client;
                public class NewClient
                {
                    public void Invoke() { new Core().Compute(); }
                }
                """);
            File.Delete(Path.Combine(_tempDir, "Obsolete.cs"));

            CodeGraphIndexStats deltaStats = CodeGraphIndexer.IndexDirectory(_tempDir, revived, incOpts);
            Assert.True(deltaStats.Incremental);
            Assert.Equal(2, deltaStats.FilesReindexed);
            Assert.Equal(1, deltaStats.FilesRemoved);
            Assert.Equal(1, deltaStats.FilesUnchanged);

            // Deleted file symbols must be gone
            Assert.Empty(CodeGraphQuery.FindSymbols(revived, "ObsoleteCaller"));

            // Compare find_impact parity against a fresh full rebuild
            var (fresh, _) = CodeGraphIndexer.IndexDirectory(_tempDir, fullOpts);
            using (fresh)
            {
                CodeImpactReport incImpact = CodeGraphQuery.FindImpact(revived, "Core.cs", maxDepth: 3);
                CodeImpactReport fullImpact = CodeGraphQuery.FindImpact(fresh, "Core.cs", maxDepth: 3);

                var incFiles = incImpact.AffectedFiles.Select(static f => $"{f.FilePath}:{f.MinDepth}").OrderBy(static s => s).ToList();
                var fullFiles = fullImpact.AffectedFiles.Select(static f => $"{f.FilePath}:{f.MinDepth}").OrderBy(static s => s).ToList();
                Assert.Equal(fullFiles, incFiles);
                Assert.Contains(incImpact.AffectedFiles, static f => f.FilePath == "Service.cs");
                Assert.Contains(incImpact.AffectedFiles, static f => f.FilePath == "NewClient.cs");
                Assert.DoesNotContain(incImpact.AffectedFiles, static f => f.FilePath == "Obsolete.cs");
            }
        }

        [Fact]
        public void IncrementalIndex_GitDiffFastPath_DetectsCommittedAndUncommittedChanges()
        {
            if (!TryRunGit(_tempDir, "init"))
                return; // Skip only if git binary is absent

            Assert.True(TryRunGit(_tempDir, "config", "user.email", "test@glacier.local"));
            Assert.True(TryRunGit(_tempDir, "config", "user.name", "Glacier Test"));

            WriteFile("Alpha.cs", "namespace G; public class Alpha { public void Step() {} }");
            WriteFile("Beta.cs", "using G; namespace G.B; public class Beta { public void Go() { new Alpha().Step(); } }");
            Assert.True(TryRunGit(_tempDir, "add", "."));
            Assert.True(TryRunGit(_tempDir, "commit", "-m", "v1"));

            var fullOpts = new CodeGraphIndexOptions { IncludeWorkspaceManifest = false };
            var incOpts = new CodeGraphIndexOptions { Incremental = true, IncludeWorkspaceManifest = false };

            var (store, initStats) = CodeGraphIndexer.IndexDirectory(_tempDir, fullOpts);
            using (store)
            {
                Assert.False(string.IsNullOrEmpty(initStats.LastCommitSha));

                // Edit 1 file and commit
                WriteFile("Alpha.cs", "namespace G; public class Alpha { /* v2 */ public void Step() {} }");
                Assert.True(TryRunGit(_tempDir, "add", "Alpha.cs"));
                Assert.True(TryRunGit(_tempDir, "commit", "-m", "v2"));

                // Also make an uncommitted edit to a new file
                WriteFile("Gamma.cs", "using G; namespace G.C; public class Gamma { public void Call() { new Alpha().Step(); } }");

                CodeGraphIndexStats deltaStats = CodeGraphIndexer.IndexDirectory(_tempDir, store, incOpts);
                Assert.True(deltaStats.Incremental);
                Assert.Equal(2, deltaStats.FilesReindexed);
                Assert.Equal(1, deltaStats.FilesUnchanged);
                Assert.NotEqual(initStats.LastCommitSha, deltaStats.LastCommitSha);

                var impact = CodeGraphQuery.FindImpact(store, "Alpha.cs", maxDepth: 3);
                Assert.Contains(impact.AffectedFiles, static f => f.FilePath == "Beta.cs");
                Assert.Contains(impact.AffectedFiles, static f => f.FilePath == "Gamma.cs");
            }
        }

        [Fact]
        public void TryReadGitHeadSha_HandlesLooseRefDetachedGitdirPointerAndPackedRefs()
        {
            // 1. Loose ref
            string repoLoose = Path.Combine(_tempDir, "loose");
            Directory.CreateDirectory(Path.Combine(repoLoose, ".git", "refs", "heads"));
            const string sha1 = "0123456789abcdef0123456789abcdef01234567";
            File.WriteAllText(Path.Combine(repoLoose, ".git", "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(repoLoose, ".git", "refs", "heads", "main"), sha1 + "\n");
            Assert.Equal(sha1, CodeGraphDeltaDetector.TryReadGitHeadSha(repoLoose));

            // 2. Detached HEAD
            string repoDetached = Path.Combine(_tempDir, "detached");
            Directory.CreateDirectory(Path.Combine(repoDetached, ".git"));
            const string sha2 = "fedcba9876543210fedcba9876543210fedcba98";
            File.WriteAllText(Path.Combine(repoDetached, ".git", "HEAD"), sha2 + "\n");
            Assert.Equal(sha2, CodeGraphDeltaDetector.TryReadGitHeadSha(repoDetached));

            // 3. Worktree .git file pointer + commondir + packed-refs
            string commonGit = Path.Combine(_tempDir, "common.git");
            string wtGit = Path.Combine(_tempDir, "wt.git");
            string repoWt = Path.Combine(_tempDir, "worktree");
            Directory.CreateDirectory(commonGit);
            Directory.CreateDirectory(wtGit);
            Directory.CreateDirectory(repoWt);
            const string sha3 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            File.WriteAllText(Path.Combine(repoWt, ".git"), $"gitdir: {wtGit}\n");
            File.WriteAllText(Path.Combine(wtGit, "commondir"), "../common.git\n");
            File.WriteAllText(Path.Combine(wtGit, "HEAD"), "ref: refs/heads/feat/packed\n");
            File.WriteAllText(Path.Combine(commonGit, "packed-refs"), $"# pack-refs with: peeled\n{sha3} refs/heads/feat/packed\n");
            Assert.Equal(sha3, CodeGraphDeltaDetector.TryReadGitHeadSha(repoWt));
        }

        [Fact]
        public void IncrementalIndex_PolarsPlus52Repos_DeltaDetectUnderOneSecond()
        {
            string? wsRoot = FindPolarsPlusRoot();
            if (wsRoot is null) return;

            var opts = new CodeGraphIndexOptions { IncludeWorkspaceManifest = false };
            var gitRoots = CodeGraphDeltaDetector.DiscoverGitRoots(wsRoot, opts.ExcludeDirectories);
            if (gitRoots.Count < 10) return;

            // Seed baseline metadata with actual stamps + fake hash (only validating zero-edit fast-path speed)
            var (csprojHashes, csprojStamps) = CodeGraphDeltaDetector.CollectCsprojHashesAndStamps(wsRoot, opts.ExcludeDirectories);
            var repoShas = CodeGraphDeltaDetector.CollectRepoCommitShas(wsRoot, gitRoots, out string primarySha);
            var seedMeta = new CodeGraphWorkspaceMetadata(
                CodeGraphDeltaDetector.NormalizeRootPath(wsRoot),
                primarySha,
                CodeGraphJson.CurrentSchemaVersion,
                DateTime.UtcNow.AddSeconds(-10).ToString("O"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                repoShas,
                [],
                csprojHashes,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                csprojStamps);

            // First call collects real stamps; rebuild seed using real stamps so second call is a true no-op delta check
            DeltaDetectionResult warmup = CodeGraphDeltaDetector.DetectChanges(wsRoot, opts, seedMeta);
            var steadyMeta = seedMeta with
            {
                IndexedAtUtc = DateTime.UtcNow.AddSeconds(-10).ToString("O"),
                FileHashes = warmup.NewFileHashes,
                FileStamps = warmup.NewFileStamps,
                CsprojHashes = warmup.NewCsprojHashes,
                CsprojStamps = warmup.NewCsprojStamps,
                RepoCommitShas = warmup.CurrentRepoCommitShas,
            };

            var sw = Stopwatch.StartNew();
            DeltaDetectionResult steady = CodeGraphDeltaDetector.DetectChanges(wsRoot, opts, steadyMeta);
            sw.Stop();
            _output.WriteLine($"PolarsPlus ({gitRoots.Count} git roots, {steady.UnchangedCount} files, {steady.NewCsprojHashes.Count} csproj): {sw.Elapsed.TotalMilliseconds:F1} ms");

            Assert.True(steady.UsedFastStatPath);
            Assert.Empty(steady.ChangedOrAddedRelativePaths);
            Assert.Empty(steady.DeletedRelativePaths);
            Assert.False(steady.ManifestChanged);
            Assert.True(sw.Elapsed.TotalMilliseconds < 1000.0,
                $"Expected < 1000 ms delta detect across {gitRoots.Count} git roots ({steady.UnchangedCount} files), got {sw.Elapsed.TotalMilliseconds:F1} ms");
        }

        private static string? FindPolarsPlusRoot([CallerFilePath] string thisFile = "")
        {
            string? startDir = string.IsNullOrEmpty(thisFile) ? AppContext.BaseDirectory : Path.GetDirectoryName(thisFile);
            foreach (string start in new[] { startDir ?? AppContext.BaseDirectory, Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, "Glacier.Graph")) &&
                        Directory.Exists(Path.Combine(dir.FullName, "Glacier.Inference")) &&
                        Directory.Exists(Path.Combine(dir.FullName, ".git")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }
            return null;
        }

        [Fact]
        public void IncrementalIndex_NestedChildGitRepo_AndDirtyRevertAndUntrackedDelete()
        {
            if (!TryRunGit(_tempDir, "init"))
                return;
            Assert.True(TryRunGit(_tempDir, "config", "user.email", "test@glacier.local"));
            Assert.True(TryRunGit(_tempDir, "config", "user.name", "Glacier Test"));

            string childRepo = Path.Combine(_tempDir, "ChildRepo");
            Directory.CreateDirectory(childRepo);
            Assert.True(TryRunGit(childRepo, "init"));
            Assert.True(TryRunGit(childRepo, "config", "user.email", "test@glacier.local"));
            Assert.True(TryRunGit(childRepo, "config", "user.name", "Glacier Test"));

            WriteFile("Root.cs", "namespace R; public class RootType { public void Ping() {} }");
            Assert.True(TryRunGit(_tempDir, "add", "Root.cs"));
            Assert.True(TryRunGit(_tempDir, "commit", "-m", "root-v1"));

            WriteFile("ChildRepo/Service.cs", "namespace C; public class ChildService { public void OriginalMethod() {} }");
            Assert.True(TryRunGit(childRepo, "add", "Service.cs"));
            Assert.True(TryRunGit(childRepo, "commit", "-m", "child-v1"));

            // Leave tracked file dirty AND add an untracked file before run 1
            WriteFile("ChildRepo/Service.cs", "namespace C; public class ChildService { public void DirtyMethod() {} }");
            WriteFile("ChildRepo/TempUntracked.cs", "namespace C; public class TempUntracked { public void Temp() {} }");

            var fullOpts = new CodeGraphIndexOptions { IncludeWorkspaceManifest = false };
            var incOpts = new CodeGraphIndexOptions { Incremental = true, IncludeWorkspaceManifest = false };

            var (store, _) = CodeGraphIndexer.IndexDirectory(_tempDir, fullOpts);
            using (store)
            {
                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "DirtyMethod"));
                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "TempUntracked"));

                // Now revert tracked file and delete untracked file — prevSha == curSha AND git status is clean!
                Assert.True(TryRunGit(childRepo, "checkout", "--", "Service.cs"));
                File.Delete(Path.Combine(childRepo, "TempUntracked.cs"));

                CodeGraphIndexStats deltaStats = CodeGraphIndexer.IndexDirectory(_tempDir, store, incOpts);
                Assert.True(deltaStats.Incremental);
                Assert.Equal(1, deltaStats.FilesReindexed);
                Assert.Equal(1, deltaStats.FilesRemoved);
                Assert.Empty(CodeGraphQuery.FindSymbols(store, "DirtyMethod"));
                Assert.Empty(CodeGraphQuery.FindSymbols(store, "TempUntracked"));
                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "OriginalMethod"));
            }
        }

        [Fact]
        public void IncrementalIndex_CsprojChange_RefreshesWorkspaceManifest()
        {
            WriteFile("RepoA/RepoA.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile("RepoA/A.cs", "namespace A; public class Alpha {}");
            WriteFile("RepoB/RepoB.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile("RepoB/B.cs", "namespace B; public class Beta {}");

            var fullOpts = new CodeGraphIndexOptions { IncludeWorkspaceManifest = true };
            var incOpts = new CodeGraphIndexOptions { Incremental = true, IncludeWorkspaceManifest = true };

            var (store, _) = CodeGraphIndexer.IndexDirectory(_tempDir, fullOpts);
            using (store)
            {
                Assert.False(store.TryGetEdgeWeight("repo:RepoB", "repo:RepoA", CodeGraphRelation.DependsOnRepo, out _));

                WriteFile("RepoB/RepoB.csproj", """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><ProjectReference Include="..\RepoA\RepoA.csproj" /></ItemGroup>
                    </Project>
                    """);

                CodeGraphIndexer.IndexDirectory(_tempDir, store, incOpts);
                Assert.True(store.TryGetEdgeWeight("repo:RepoB", "repo:RepoA", CodeGraphRelation.DependsOnRepo, out _));
            }
        }

        [Fact]
        public void WorkspaceManifestScanner_TracesCrossRepoDependenciesInOneImpactQuery()
        {
            WriteFile("Glacier.Inference/src/Glacier.Inference/Glacier.Inference.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PackageId>Glacier.Inference</PackageId>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile("Glacier.Serve/src/Glacier.Serve/Glacier.Serve.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\..\..\Glacier.Inference\src\Glacier.Inference\Glacier.Inference.csproj" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile("Glacier.Agent/src/Glacier.Agent/Glacier.Agent.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Glacier.Serve" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            using var store = new GraphStore();
            WorkspaceManifestStats ws = WorkspaceManifestScanner.ScanWorkspace(_tempDir, store);
            Assert.Equal(3, ws.ReposScanned);
            Assert.Equal(3, ws.AssembliesIndexed);
            Assert.Equal(2, ws.RepoDependencyEdges);
            Assert.Equal(2, ws.AssemblyReferenceEdges);

            Assert.True(store.TryGetEdgeWeight("repo:Glacier.Serve", "repo:Glacier.Inference", CodeGraphRelation.DependsOnRepo, out _));
            Assert.True(store.TryGetEdgeWeight("repo:Glacier.Agent", "repo:Glacier.Serve", CodeGraphRelation.DependsOnRepo, out _));
            Assert.True(store.TryGetEdgeWeight("asm:Glacier.Serve", "asm:Glacier.Inference", CodeGraphRelation.ReferencesAssembly, out _));

            CodeImpactReport impact = CodeGraphQuery.FindImpact(store, "Glacier.Inference", maxDepth: 4);
            var hitNames = impact.AffectedSymbols.Select(static s => s.Symbol.NodeId).ToHashSet();
            Assert.Contains("repo:Glacier.Serve", hitNames);
            Assert.Contains("repo:Glacier.Agent", hitNames);
            Assert.Contains("asm:Glacier.Serve", hitNames);
            Assert.Contains("asm:Glacier.Agent", hitNames);
        }

        [Fact]
        public void RoslynOverlay_ResolvesInterfaceExtensionAndOverloadedConstructors_AsSemantic()
        {
            // Fixture with interface dispatch, extension methods, and overloaded constructors (20+ edge cases)
            WriteFile("Contracts.cs", """
                namespace RoslynDemo;

                public interface IRunner
                {
                    void Execute(int step);
                    string Format(string input);
                }

                public class FastRunner : IRunner
                {
                    public FastRunner() {}
                    public FastRunner(int threads) {}
                    public FastRunner(string name, int threads) {}

                    public void Execute(int step) {}
                    public string Format(string input) => input;
                }

                public static class RunnerExtensions
                {
                    public static void Warmup(this IRunner runner) { runner.Execute(0); }
                    public static int Scale(this int value, int factor) => value * factor;
                }
                """);

            WriteFile("Consumer.cs", """
                namespace RoslynDemo;

                public class Consumer
                {
                    public void RunAll(IRunner runner)
                    {
                        var r0 = new FastRunner();
                        var r1 = new FastRunner(4);
                        var r2 = new FastRunner("gpu", 8);
                        runner.Execute(1);
                        runner.Format("ok");
                        runner.Warmup();
                        int scaled = 3.Scale(5);
                        r0.Execute(scaled);
                        r1.Execute(2);
                        r2.Format("done");
                    }
                }
                """);

            var (store, _) = CodeGraphIndexer.IndexDirectory(_tempDir, new CodeGraphIndexOptions { IncludeWorkspaceManifest = false });
            using (store)
            {
                // Run the standalone managed glacier-codegraph-roslyn CLI if present alongside test output or build artifacts
                string overlayPath = Path.Combine(_tempDir, "overlay.json");
                string? roslynDll = FindRoslynSidecarDll();
                Assert.NotNull(roslynDll);

                var psi = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add(roslynDll!);
                psi.ArgumentList.Add("--directory");
                psi.ArgumentList.Add(_tempDir);
                psi.ArgumentList.Add("--root");
                psi.ArgumentList.Add(_tempDir);
                psi.ArgumentList.Add("--output");
                psi.ArgumentList.Add(overlayPath);

                using var proc = Process.Start(psi)!;
                string stderr = proc.StandardError.ReadToEnd();
                Assert.True(proc.WaitForExit(30_000), $"Roslyn sidecar timed out. stderr={stderr}");
                Assert.True(proc.ExitCode == 0, $"Roslyn sidecar failed ({proc.ExitCode}): {stderr}");
                Assert.True(File.Exists(overlayPath));

                string overlayJson = File.ReadAllText(overlayPath);
                using (var doc = JsonDocument.Parse(overlayJson))
                {
                    var edges = doc.RootElement.GetProperty("edges").EnumerateArray().ToList();
                    Assert.Contains(edges, static e =>
                        e.GetProperty("dispatchKind").GetString() == "extension" &&
                        e.GetProperty("targetName").GetString() == "Warmup");
                    Assert.Contains(edges, static e =>
                        e.GetProperty("dispatchKind").GetString() == "extension" &&
                        e.GetProperty("targetName").GetString() == "Scale");
                    Assert.Contains(edges, static e =>
                        e.GetProperty("dispatchKind").GetString() == "interface" &&
                        e.GetProperty("targetOwner").GetString() == "FastRunner" &&
                        e.GetProperty("targetName").GetString() == "Execute");
                    var ctorTargets = edges
                        .Where(static e => e.GetProperty("dispatchKind").GetString() == "constructor" && e.GetProperty("targetOwner").GetString() == "FastRunner")
                        .Select(static e => e.GetProperty("targetSignature").GetString())
                        .Distinct()
                        .ToList();
                    Assert.Equal(3, ctorTargets.Count); // All 3 overloaded constructors resolved distinctly!
                }

                int applied = CodeGraphSemanticOverlay.ApplyJson(store, overlayJson);
                Assert.True(applied >= 8);

                var (_, warmupCallers) = CodeGraphQuery.FindCallers(store, "Warmup", maxDepth: 2);
                Assert.Contains(warmupCallers, static c =>
                    c.Symbol.Name == "RunAll" && c.Confidence == CodeGraphConfidence.Semantic);

                var (_, execCallers) = CodeGraphQuery.FindCallers(store, "fn:Contracts.cs:FastRunner.Execute:15", maxDepth: 1);
                Assert.Contains(execCallers, static c =>
                    c.Symbol.Name == "RunAll" && c.Confidence == CodeGraphConfidence.Semantic);
            }
        }

        [Fact]
        public async Task McpServer_CompactSchemasAndPayloadLimits_AndIncrementalTool()
        {
            string dataDir = Path.Combine(_tempDir, "data");
            string codeDir = Path.Combine(_tempDir, "code");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(codeDir);

            File.WriteAllText(Path.Combine(codeDir, "Target.cs"), "namespace M; public class Target { public void Ping() {} }");
            for (int i = 0; i < 35; i++)
            {
                File.WriteAllText(Path.Combine(codeDir, $"Caller{i:D2}.cs"),
                    $"using M; namespace M.C; public class Caller{i:D2} {{ public void Call{i:D2}() {{ new Target().Ping(); }} }}");
            }

            string escapedRoot = JsonEncodedText.Encode(codeDir).ToString();
            string requests = string.Join('\n',
                """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
                $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{{\"name\":\"index_codebase\",\"arguments\":{{\"rootPath\":\"{escapedRoot}\",\"includeWorkspaceManifest\":false}}}}}}",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"find_callers","arguments":{"symbol":"Ping"}}}""",
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"find_impact","arguments":{"target":"Target.cs"}}}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"find_callers","arguments":{"symbol":"Ping","limit":5,"verbose":true}}}""",
                $"{{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{{\"name\":\"index_codebase\",\"arguments\":{{\"rootPath\":\"{escapedRoot}\",\"incremental\":true,\"includeWorkspaceManifest\":false}}}}}}");

            using var store = new GraphStore();
            using var reader = new StringReader(requests);
            using var writer = new StringWriter();
            using var server = new GraphMcpServer(store, new GraphSearch(store), reader, writer, dataDir, codeDir);
            await server.RunAsync();

            var responses = writer.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static l => JsonDocument.Parse(l))
                .ToList();
            Assert.Equal(6, responses.Count);

            // 1. Compact tools/list schema (< 3,500 chars total for all 12 tools)
            string toolsListRaw = responses[0].RootElement.GetRawText();
            Assert.True(toolsListRaw.Length < 3500, $"Expected compact tools/list (<3500 chars), got {toolsListRaw.Length}");

            // 2. Default find_callers capped at 20 with compact projection
            string callersText = GetText(responses[2]);
            using (var cDoc = JsonDocument.Parse(callersText))
            {
                Assert.True(cDoc.RootElement.GetProperty("count").GetInt32() <= 20);
                var first = cDoc.RootElement.GetProperty("callers")[0];
                Assert.True(first.TryGetProperty("conf", out _));
                Assert.False(first.TryGetProperty("symbol", out _)); // compact projection
            }

            // 3. Default find_impact capped at 30 with compact projection
            string impactText = GetText(responses[3]);
            using (var iDoc = JsonDocument.Parse(impactText))
            {
                Assert.True(iDoc.RootElement.GetProperty("affectedSymbolCount").GetInt32() <= 30);
                Assert.True(iDoc.RootElement.GetProperty("truncated").GetBoolean());
            }

            // 4. Verbose mode returns full nested symbol object + confidence string
            string verboseText = GetText(responses[4]);
            using (var vDoc = JsonDocument.Parse(verboseText))
            {
                Assert.Equal(5, vDoc.RootElement.GetProperty("count").GetInt32());
                var first = vDoc.RootElement.GetProperty("callers")[0];
                Assert.True(first.TryGetProperty("symbol", out _));
                Assert.Equal("heuristic", first.GetProperty("confidence").GetString());
            }

            // 5. Incremental no-op over MCP re-indexes 0 files
            string incText = GetText(responses[5]);
            using (var incDoc = JsonDocument.Parse(incText))
            {
                Assert.True(incDoc.RootElement.GetProperty("incremental").GetBoolean());
                Assert.Equal(0, incDoc.RootElement.GetProperty("filesReindexed").GetInt32());
                Assert.Equal(36, incDoc.RootElement.GetProperty("filesUnchanged").GetInt32());
            }
        }

        private void WriteFile(string relativePath, string content)
        {
            string full = Path.Combine(_tempDir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        private static string GetText(JsonDocument doc) =>
            doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;

        private static string? FindRoslynSidecarDll()
        {
            string baseDir = AppContext.BaseDirectory;
            string direct = Path.Combine(baseDir, "glacier-codegraph-roslyn.dll");
            if (File.Exists(direct)) return direct;

            var dir = new DirectoryInfo(baseDir);
            while (dir is not null)
            {
                foreach (string candidate in new[]
                {
                    Path.Combine(dir.FullName, "src", "Glacier.Graph.Roslyn", "bin", "Release", "net10.0", "glacier-codegraph-roslyn.dll"),
                    Path.Combine(dir.FullName, "src", "Glacier.Graph.Roslyn", "bin", "Debug", "net10.0", "glacier-codegraph-roslyn.dll"),
                    Path.Combine(dir.FullName, "bin", "Glacier.Graph.Roslyn", "release", "glacier-codegraph-roslyn.dll"),
                    Path.Combine(dir.FullName, "bin", "Glacier.Graph.Roslyn", "debug", "glacier-codegraph-roslyn.dll"),
                    Path.Combine(dir.FullName, "Glacier.Graph", "src", "Glacier.Graph.Roslyn", "bin", "Release", "net10.0", "glacier-codegraph-roslyn.dll"),
                })
                {
                    if (File.Exists(candidate)) return candidate;
                }
                dir = dir.Parent;
            }
            return null;
        }

        private static bool TryRunGit(string workingDir, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo("git")
                {
                    WorkingDirectory = workingDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string a in args) psi.ArgumentList.Add(a);
                using var proc = Process.Start(psi);
                if (proc is null) return false;
                proc.WaitForExit(10_000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
