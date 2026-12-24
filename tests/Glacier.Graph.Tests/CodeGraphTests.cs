using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Glacier.Graph.CodeGraph;
using Glacier.Graph.Storage;
using Xunit;

namespace Glacier.Graph.Tests
{
    public sealed class CodeGraphTests : IDisposable
    {
        private readonly string _tempDir;

        public CodeGraphTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"glacier_codegraph_tests_{Guid.NewGuid():N}");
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
        public void IndexDirectory_CSharp_BuildsSymbolsInheritanceCallsAndIgnoresComments()
        {
            WriteFile("Core/EngineBase.cs", """
                namespace Demo.Core;

                public interface IEngine
                {
                }

                public class EngineBase : IEngine
                {
                    public void CoreStep()
                    {
                        // FakeCommentCall();
                        var text = "FakeStringCall()";
                        _ = text;
                    }
                }
                """);

            WriteFile("App/Runner.cs", """
                using Demo.Core;

                namespace Demo.App;

                public class Runner : EngineBase
                {
                    public void Execute()
                    {
                        CoreStep();
                    }
                }
                """);

            var (store, stats) = CodeGraphIndexer.IndexDirectory(_tempDir);
            using (store)
            {
                Assert.Equal(2, stats.FilesIndexed);
                Assert.True(stats.TypesIndexed >= 3);
                Assert.True(stats.FunctionsIndexed >= 2);
                Assert.True(stats.InheritanceEdges >= 2);
                Assert.True(stats.CallEdges >= 1);

                Assert.Empty(CodeGraphQuery.FindSymbols(store, "FakeCommentCall"));
                Assert.Empty(CodeGraphQuery.FindSymbols(store, "FakeStringCall"));

                var coreStep = CodeGraphQuery.FindSymbols(store, "CoreStep", kind: "method");
                Assert.Single(coreStep);
                Assert.Equal("EngineBase", coreStep[0].Owner);

                var (roots, callers) = CodeGraphQuery.FindCallers(store, "CoreStep", maxDepth: 2);
                Assert.Single(roots);
                Assert.Contains(callers, c => c.Symbol.Name == "Execute" && c.Relation == CodeGraphRelation.CalledBy);

                var impact = CodeGraphQuery.FindImpact(store, "Core/EngineBase.cs", maxDepth: 3);
                Assert.Contains(impact.AffectedFiles, f => f.FilePath == "App/Runner.cs");

                CodeFileOutline? outline = CodeGraphQuery.GetFileOutline(store, "App/Runner.cs");
                Assert.NotNull(outline);
                Assert.Contains("Demo.Core", outline!.Imports);
                Assert.Contains(outline.Types, t => t.Name == "Runner");
                Assert.Contains(outline.Functions, f => f.Name == "Execute");
                Assert.Contains("Core/EngineBase.cs", outline.OutgoingFiles);
            }
        }

        [Fact]
        public void IndexDirectory_MultiLanguage_PythonTypeScriptRustCppCuda()
        {
            WriteFile("py/service.py", """
                from utils import helper

                class BaseService:
                    pass

                class Worker(BaseService):
                    def run(self):
                        helper()
                """);
            WriteFile("py/utils.py", """
                def helper():
                    return 42
                """);

            WriteFile("ts/api.ts", """
                import { computeHash } from "./hash";

                export interface Handler {
                    handle(): void;
                }

                export class ApiHandler implements Handler {
                    handle() {
                        computeHash("abc");
                    }
                }
                """);
            WriteFile("ts/hash.ts", """
                export function computeHash(input: string): number {
                    return input.length;
                }
                """);

            WriteFile("rs/engine.rs", """
                use crate::ops;

                pub trait Runner {
                    fn execute(&self);
                }

                pub struct FastEngine {
                    pub id: u32,
                }

                impl Runner for FastEngine {
                    fn execute(&self) {
                        ops_step();
                    }
                }

                fn ops_step() {}
                """);

            WriteFile("cuda/kernels.cu", """
                #include "math_base.hpp"

                __global__ void saxpy_kernel(float* x, float* y, int n) {
                }

                void launch_saxpy(float* x, float* y, int n) {
                    saxpy_kernel<<<16, 256>>>(x, y, n);
                }
                """);
            WriteFile("cuda/math_base.hpp", """
                class MathBase {
                };
                """);

            var (store, stats) = CodeGraphIndexer.IndexDirectory(_tempDir);
            using (store)
            {
                Assert.Equal(7, stats.FilesIndexed);
                Assert.True(stats.LanguageCounts.ContainsKey("python"));
                Assert.True(stats.LanguageCounts.ContainsKey("typescript"));
                Assert.True(stats.LanguageCounts.ContainsKey("rust"));
                Assert.True(stats.LanguageCounts.ContainsKey("cuda"));

                var (_, pyCallers) = CodeGraphQuery.FindCallers(store, "helper");
                Assert.Contains(pyCallers, c => c.Symbol.Name == "run");

                var (_, tsCallers) = CodeGraphQuery.FindCallers(store, "computeHash");
                Assert.Contains(tsCallers, c => c.Symbol.Name == "handle");

                var rsExec = CodeGraphQuery.FindSymbols(store, "execute", kind: "method");
                Assert.Contains(rsExec, s => s.Owner == "FastEngine");

                var (_, rsInheritors) = CodeGraphQuery.FindCallers(store, "Runner");
                Assert.Contains(rsInheritors, c => c.Symbol.Name == "FastEngine" && c.Relation == CodeGraphRelation.InheritedBy);

                var cudaKernel = CodeGraphQuery.FindSymbols(store, "saxpy_kernel", kind: "kernel");
                Assert.Single(cudaKernel);
                var (_, cudaCallers) = CodeGraphQuery.FindCallers(store, "saxpy_kernel");
                Assert.Contains(cudaCallers, c => c.Symbol.Name == "launch_saxpy");
            }
        }

        [Fact]
        public void IndexDirectory_PersistenceRoundTrip_PreservesQueries()
        {
            WriteFile("A.cs", """
                namespace Rt;
                public class Alpha { public void Ping() {} }
                """);
            WriteFile("B.cs", """
                using Rt;
                namespace Rt.App;
                public class Beta { public void Run() { var a = new Alpha(); a.Ping(); } }
                """);

            string dbPath = Path.Combine(_tempDir, "codegraph.bin");
            var (store, _) = CodeGraphIndexer.IndexDirectory(_tempDir);
            using (store)
            {
                store.SaveToDisk(dbPath);
            }

            using var revived = GraphStore.LoadFromDisk(dbPath);
            var (_, callers) = CodeGraphQuery.FindCallers(revived, "Ping");
            Assert.Contains(callers, c => c.Symbol.Name == "Run");

            var impact = CodeGraphQuery.FindImpact(revived, "A.cs");
            Assert.Contains(impact.AffectedFiles, f => f.FilePath == "B.cs");
        }

        [Fact]
        public void IndexDirectory_SelfIndexGlacierGraphSrc_FindsCoreTypesAndCallers()
        {
            string? srcDir = FindGlacierGraphSrcDir();
            Assert.NotNull(srcDir);

            var (store, stats) = CodeGraphIndexer.IndexDirectory(srcDir!);
            using (store)
            {
                Assert.True(stats.FilesIndexed >= 10, $"Expected >= 10 files indexed, got {stats.FilesIndexed}");
                Assert.True(stats.TypesIndexed >= 15);
                Assert.True(stats.ElapsedMilliseconds < 5000);

                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "GraphStore", kind: "class"));
                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "GraphMcpServer", kind: "class"));
                Assert.NotEmpty(CodeGraphQuery.FindSymbols(store, "CodeGraphIndexer", kind: "class"));

                var (_, addEdgeCallers) = CodeGraphQuery.FindCallers(store, "AddEdge", maxDepth: 2);
                Assert.NotEmpty(addEdgeCallers);

                var impact = CodeGraphQuery.FindImpact(store, "GraphStore", maxDepth: 2);
                Assert.NotEmpty(impact.AffectedFiles);
            }
        }

        private void WriteFile(string relativePath, string content)
        {
            string full = Path.Combine(_tempDir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        private static string? FindGlacierGraphSrcDir([CallerFilePath] string thisFile = "")
        {
            string? startDir = string.IsNullOrEmpty(thisFile) ? AppContext.BaseDirectory : Path.GetDirectoryName(thisFile);
            foreach (string start in new[] { startDir ?? AppContext.BaseDirectory, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    string candidate = Path.Combine(dir.FullName, "src", "Glacier.Graph");
                    if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Glacier.Graph.csproj")))
                        return candidate;
                    string nested = Path.Combine(dir.FullName, "Glacier.Graph", "src", "Glacier.Graph");
                    if (Directory.Exists(nested) && File.Exists(Path.Combine(nested, "Glacier.Graph.csproj")))
                        return nested;
                    dir = dir.Parent;
                }
            }
            return null;
        }
    }
}
