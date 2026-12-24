using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Graph.Mcp;
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;
using Xunit;

namespace Glacier.Graph.Tests
{
    public sealed class CodeGraphMcpTests : IDisposable
    {
        private readonly string _rootDir;
        private readonly string _dataDir;
        private readonly string _codeDir;

        public CodeGraphMcpTests()
        {
            _rootDir = Path.Combine(Path.GetTempPath(), $"glacier_cg_mcp_{Guid.NewGuid():N}");
            _dataDir = Path.Combine(_rootDir, "data");
            _codeDir = Path.Combine(_rootDir, "code");
            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_codeDir);

            File.WriteAllText(Path.Combine(_codeDir, "Core.cs"), """
                namespace Sample;
                public class CoreEngine { public void Compute() {} }
                """);
            File.WriteAllText(Path.Combine(_codeDir, "Driver.cs"), """
                using Sample;
                namespace Sample.Host;
                public class Driver { public void Start() { var e = new CoreEngine(); e.Compute(); } }
                """);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_rootDir))
                    Directory.Delete(_rootDir, recursive: true);
            }
            catch
            {
            }
        }

        [Fact]
        public async Task McpServer_CodeGraphTools_WorkEndToEndAndBlockTraversal()
        {
            string escapedRoot = JsonEncodedText.Encode(_codeDir).ToString();
            string requests = string.Join('\n',
                """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
                $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{{\"name\":\"index_codebase\",\"arguments\":{{\"rootPath\":\"{escapedRoot}\",\"savePath\":\"cg.bin\"}}}}}}",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"find_symbol","arguments":{"query":"CoreEngine"}}}""",
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"find_callers","arguments":{"symbol":"Compute","maxDepth":2}}}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"find_impact","arguments":{"target":"Core.cs","maxDepth":3}}}""",
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_file_outline","arguments":{"filePath":"Driver.cs"}}}""",
                """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"index_codebase","arguments":{"rootPath":"../outside"}}}""");

            using var store = new GraphStore();
            var search = new GraphSearch(store);
            using var reader = new StringReader(requests);
            using var writer = new StringWriter();
            using var server = new GraphMcpServer(store, search, reader, writer, _dataDir, _codeDir);

            await server.RunAsync();

            var lines = writer.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static l => JsonDocument.Parse(l))
                .ToList();
            Assert.Equal(7, lines.Count);

            var tools = lines[0].RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray().Select(static t => t.GetProperty("name").GetString()).ToHashSet();
            Assert.Contains("index_codebase", tools);
            Assert.Contains("find_symbol", tools);
            Assert.Contains("find_callers", tools);
            Assert.Contains("find_impact", tools);
            Assert.Contains("get_file_outline", tools);

            using (var idx = JsonDocument.Parse(GetText(lines[1])))
            {
                Assert.Equal(2, idx.RootElement.GetProperty("filesIndexed").GetInt32());
                Assert.True(File.Exists(Path.Combine(_dataDir, "cg.bin")));
            }

            using (var sym = JsonDocument.Parse(GetText(lines[2])))
            {
                Assert.True(sym.RootElement.GetProperty("count").GetInt32() >= 1);
            }

            using (var cal = JsonDocument.Parse(GetText(lines[3])))
            {
                string callersJson = GetText(lines[3]);
                Assert.Contains("Start", callersJson);
                Assert.True(cal.RootElement.GetProperty("count").GetInt32() >= 1);
            }

            using (var imp = JsonDocument.Parse(GetText(lines[4])))
            {
                string impactJson = GetText(lines[4]);
                Assert.Contains("Driver.cs", impactJson);
                Assert.True(imp.RootElement.GetProperty("affectedFileCount").GetInt32() >= 1);
            }

            using (var outl = JsonDocument.Parse(GetText(lines[5])))
            {
                Assert.Equal("Driver.cs", outl.RootElement.GetProperty("file").GetString());
                Assert.Contains("Core.cs", GetText(lines[5]));
            }

            Assert.True(lines[6].RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("not allowed", GetText(lines[6]));
        }

        private static string GetText(JsonDocument doc) =>
            doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
    }
}
