using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Graph.CodeGraph;
using Glacier.Graph.Storage;
using Glacier.Graph.Traversal;

namespace Glacier.Graph.Mcp
{
    /// <summary>
    /// A zero-dependency, Native AOT-compatible Model Context Protocol (MCP) server over Stdio.
    /// Exposes the high-performance Glacier.Graph engine to AI agents using source-generated JSON serialization.
    /// </summary>
    public class GraphMcpServer : IDisposable
    {
        private static readonly string ServerVersion = ResolveServerVersion();

        private readonly ReaderWriterLockSlim _stateLock = new(LockRecursionPolicy.NoRecursion);
        private GraphStore _store;
        private GraphSearch _search;
        private bool _ownsCurrentStore;

        private readonly TextReader _reader;
        private readonly TextWriter _writer;
        private readonly bool _ownsIo;
        private readonly bool _debugLoggingEnabled;
        private readonly string _allowedBaseDirectory;
        private readonly string _allowedCodeRoot;
        private volatile bool _disposed;

        internal string AllowedBaseDirectory => _allowedBaseDirectory;
        internal string AllowedCodeRoot => _allowedCodeRoot;

        public static string ResolveDefaultBaseDirectory()
        {
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "graph_data"));
        }

        private static string ResolveServerVersion()
        {
            Version? v = typeof(GraphMcpServer).Assembly.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.2.1";
        }

        public GraphMcpServer(GraphStore store, GraphSearch search, string? allowedBaseDirectory = null)
            : this(
                store,
                search,
                new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true),
                CreateStdOutWriter(),
                allowedBaseDirectory,
                ownsIo: true)
        {
        }

        public GraphMcpServer(GraphStore store, GraphSearch search, Stream input, Stream output, string? allowedBaseDirectory = null)
            : this(
                store,
                search,
                new StreamReader(input ?? throw new ArgumentNullException(nameof(input)), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true),
                CreateUtf8NoBomWriter(output ?? throw new ArgumentNullException(nameof(output))),
                allowedBaseDirectory,
                ownsIo: true)
        {
        }

        public GraphMcpServer(GraphStore store, GraphSearch search, TextReader reader, TextWriter writer, string? allowedBaseDirectory = null)
            : this(store, search, reader, writer, allowedBaseDirectory, ownsIo: false, allowedCodeRoot: null)
        {
        }

        public GraphMcpServer(GraphStore store, GraphSearch search, TextReader reader, TextWriter writer, string? allowedBaseDirectory, string? allowedCodeRoot)
            : this(store, search, reader, writer, allowedBaseDirectory, ownsIo: false, allowedCodeRoot: allowedCodeRoot)
        {
        }

        private GraphMcpServer(
            GraphStore store,
            GraphSearch search,
            TextReader reader,
            TextWriter writer,
            string? allowedBaseDirectory,
            bool ownsIo,
            string? allowedCodeRoot = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _search = search ?? throw new ArgumentNullException(nameof(search));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _ownsIo = ownsIo;

            string? baseDir = !string.IsNullOrWhiteSpace(allowedBaseDirectory)
                ? allowedBaseDirectory
                : Environment.GetEnvironmentVariable("GLACIER_GRAPH_DATA_DIR");
            _allowedBaseDirectory = !string.IsNullOrWhiteSpace(baseDir)
                ? Path.GetFullPath(baseDir)
                : ResolveDefaultBaseDirectory();

            string? codeDir = !string.IsNullOrWhiteSpace(allowedCodeRoot)
                ? allowedCodeRoot
                : Environment.GetEnvironmentVariable("GLACIER_GRAPH_CODE_DIR");
            _allowedCodeRoot = !string.IsNullOrWhiteSpace(codeDir)
                ? Path.GetFullPath(codeDir)
                : _allowedBaseDirectory;

            string? debugEnv = Environment.GetEnvironmentVariable("GLACIER_GRAPH_MCP_DEBUG");
            _debugLoggingEnabled = string.Equals(debugEnv, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(debugEnv, "true", StringComparison.OrdinalIgnoreCase);

            Log("Glacier.Graph MCP server initialized.");
        }

        private static StreamWriter CreateStdOutWriter()
        {
            return CreateUtf8NoBomWriter(Console.OpenStandardOutput());
        }

        private static StreamWriter CreateUtf8NoBomWriter(Stream output)
        {
            var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };
            return writer;
        }

        private void Log(string message)
        {
            if (!_debugLoggingEnabled) return;

            try
            {
                Console.Error.WriteLine($"[Glacier.Graph.MCP {DateTime.UtcNow:O}] {message}");
            }
            catch
            {
                // Never crash on diagnostic stderr output failure
            }
        }

        public async Task RunAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            while (await _reader.ReadLineAsync() is { } line)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonElement? requestId = null;
                try
                {
                    Log($"Received: {line}");
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind != JsonValueKind.Undefined)
                    {
                        requestId = idElem.Clone();
                    }

                    if (!root.TryGetProperty("method", out JsonElement methodElem))
                    {
                        Log("Message missing 'method' property.");
                        if (requestId.HasValue && requestId.Value.ValueKind != JsonValueKind.Null)
                        {
                            await SendErrorAsync(requestId, -32600, "Invalid Request: missing 'method' property.");
                        }
                        continue;
                    }

                    string method = methodElem.GetString() ?? string.Empty;
                    Log($"Method: {method}");

                    switch (method)
                    {
                        case "initialize":
                            await SendInitializeResponseAsync(requestId, HandleInitialize());
                            break;

                        case "notifications/initialized":
                            Log("Initialized notification received.");
                            break;

                        case "notifications/cancelled":
                            Log("Client cancelled a request.");
                            break;

                        case "tools/list":
                            await SendToolsListResponseAsync(requestId, HandleToolsList());
                            break;

                        case "ping":
                            await SendPingResponseAsync(requestId);
                            break;

                        case "tools/call":
                            try
                            {
                                if (root.TryGetProperty("params", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
                                {
                                    McpToolCallResult result = HandleToolCall(parameters);
                                    await SendToolCallResponseAsync(requestId, result);
                                }
                                else
                                {
                                    await SendErrorAsync(requestId, -32602, "Missing parameters for tools/call");
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                throw;
                            }
                            catch (Exception toolEx)
                            {
                                Log($"Tool execution error: {toolEx.Message}");
                                await SendToolCallResponseAsync(requestId, CreateToolResponse(toolEx.Message, isError: true));
                            }
                            break;

                        default:
                            Log($"Method '{method}' not handled.");
                            if (requestId.HasValue && requestId.Value.ValueKind != JsonValueKind.Null)
                            {
                                await SendErrorAsync(requestId, -32601, $"Method '{method}' not found.");
                            }
                            break;
                    }
                }
                catch (JsonException jsonEx)
                {
                    Log($"JSON parse error: {jsonEx.Message}");
                    await SendErrorAsync(requestId, -32700, "Parse error.");
                }
                catch (Exception ex)
                {
                    Log($"CRITICAL ERROR: {ex.Message}");
                    if (requestId.HasValue && requestId.Value.ValueKind != JsonValueKind.Null)
                    {
                        try { await SendErrorAsync(requestId, -32603, "Internal server error."); }
                        catch (Exception sendEx) when (sendEx is IOException or ObjectDisposedException or InvalidOperationException)
                        {
                            Log($"Failed to send error response: {sendEx.Message}");
                        }
                    }
                }
            }
        }

        private static McpInitializeResult HandleInitialize()
        {
            return new McpInitializeResult
            {
                ProtocolVersion = "2024-11-05",
                Capabilities = new McpCapabilities
                {
                    Tools = new McpToolsCapability { ListChanged = false }
                },
                ServerInfo = new McpServerInfo
                {
                    Name = "Glacier.Graph",
                    Version = ServerVersion
                }
            };
        }

        private static McpToolsListResult HandleToolsList()
        {
            return new McpToolsListResult
            {
                Tools =
                [
                    new McpToolDefinition
                    {
                        Name = "add_node",
                        Description = "Registers a new node in the graph, or updates its metadata if it already exists.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["id"] = new() { Type = "string", Description = "The unique identifier of the node." },
                                ["metadata"] = new() { Type = "string", Description = "Optional JSON or text metadata associated with the node." }
                            },
                            Required = ["id"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "add_edge",
                        Description = "Creates a directed relationship between two nodes with an optional non-negative weight. Automatically creates the nodes if they don't exist.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["source"] = new() { Type = "string", Description = "The starting node identifier." },
                                ["target"] = new() { Type = "string", Description = "The ending node identifier." },
                                ["relation"] = new() { Type = "string", Description = "The type of relation (e.g., KNOWS, FOLLOWS, REPORTS_TO)." },
                                ["weight"] = new() { Type = "number", Description = "Optional non-negative edge weight (defaults to 1.0)." }
                            },
                            Required = ["source", "target", "relation"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "find_shortest_path",
                        Description = "Finds the shortest path between two nodes using Breadth-First Search (BFS) or weighted Dijkstra when 'weighted' is true.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["startId"] = new() { Type = "string", Description = "The starting node identifier." },
                                ["targetId"] = new() { Type = "string", Description = "The target node identifier." },
                                ["weighted"] = new() { Type = "boolean", Description = "Optional flag to run weighted Dijkstra instead of unweighted BFS." }
                            },
                            Required = ["startId", "targetId"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "find_neighborhood",
                        Description = "Finds all connected neighbor nodes within a specific hop distance from a source node.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["sourceId"] = new() { Type = "string", Description = "The source node identifier." },
                                ["maxHops"] = new() { Type = "integer", Description = "The maximum hop distance (depth) of neighbors to retrieve." }
                            },
                            Required = ["sourceId", "maxHops"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "save_graph",
                        Description = "Persists the current raw graph memory arrays to a disk file.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["filePath"] = new() { Type = "string", Description = "The file path to save to (defaults to graph_database.bin)." }
                            }
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "load_graph",
                        Description = "Loads a persisted graph database file from disk into memory.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["filePath"] = new() { Type = "string", Description = "The file path to load from (defaults to graph_database.bin)." }
                            }
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "ping",
                        Description = "A simple ping tool to verify the graph server is responding.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>()
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "index_codebase",
                        Description = "Indexes a local multi-language codebase (C#, Python, TS/JS, Rust, C/C++/CUDA/HIP) into the graph store for fast symbol, caller, and impact queries.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["rootPath"] = new() { Type = "string", Description = "Directory path inside GLACIER_GRAPH_CODE_DIR (or GLACIER_GRAPH_DATA_DIR) to index." },
                                ["maxFiles"] = new() { Type = "integer", Description = "Optional maximum number of source files to scan (default 10000)." },
                                ["replaceExisting"] = new() { Type = "boolean", Description = "When true (default), atomically replaces the current graph with the freshly indexed code graph." },
                                ["savePath"] = new() { Type = "string", Description = "Optional file path inside GLACIER_GRAPH_DATA_DIR to persist the indexed graph." }
                            },
                            Required = ["rootPath"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "find_symbol",
                        Description = "Searches indexed code symbols by name, qualified name, or file path.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["query"] = new() { Type = "string", Description = "Symbol name, qualified name, or partial file path." },
                                ["kind"] = new() { Type = "string", Description = "Optional filter (class, interface, struct, record, enum, trait, method, function, constructor, kernel, file)." },
                                ["limit"] = new() { Type = "integer", Description = "Optional max results (default 25)." }
                            },
                            Required = ["query"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "find_callers",
                        Description = "Returns callers, type referrers, and inheritors of a symbol via reverse-edge BFS.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["symbol"] = new() { Type = "string", Description = "Symbol name, qualified name, or nodeId." },
                                ["maxDepth"] = new() { Type = "integer", Description = "Optional hop depth (default 2)." },
                                ["limit"] = new() { Type = "integer", Description = "Optional max results (default 50)." }
                            },
                            Required = ["symbol"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "find_impact",
                        Description = "Computes blast radius (affected files and symbols) for a changed file or symbol.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["target"] = new() { Type = "string", Description = "File path, symbol name, or nodeId." },
                                ["maxDepth"] = new() { Type = "integer", Description = "Optional hop depth (default 3)." },
                                ["limit"] = new() { Type = "integer", Description = "Optional max affected symbols (default 100)." }
                            },
                            Required = ["target"]
                        }
                    },
                    new McpToolDefinition
                    {
                        Name = "get_file_outline",
                        Description = "Returns imports, declared types, functions, and outgoing referenced files for an indexed source file.",
                        InputSchema = new McpInputSchema
                        {
                            Type = "object",
                            Properties = new Dictionary<string, McpPropertySchema>
                            {
                                ["filePath"] = new() { Type = "string", Description = "Relative path, filename, or file: nodeId of the indexed file." }
                            },
                            Required = ["filePath"]
                        }
                    }
                ]
            };
        }

        private McpToolCallResult HandleToolCall(JsonElement parameters)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!parameters.TryGetProperty("name", out JsonElement nameElem))
            {
                throw new ArgumentException("Missing tool 'name'.");
            }

            string name = nameElem.GetString() ?? string.Empty;
            JsonElement args = parameters.TryGetProperty("arguments", out JsonElement argsElem) && argsElem.ValueKind == JsonValueKind.Object
                ? argsElem
                : default;

            switch (name)
            {
                case "ping":
                    return CreateToolResponse("pong");

                case "add_node":
                {
                    string nodeId = GetRequiredString(args, "id");
                    string metadata = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("metadata", out JsonElement m)
                        ? (m.GetString() ?? string.Empty)
                        : string.Empty;

                    _stateLock.EnterReadLock();
                    try
                    {
                        int internalId = _store.AddNode(nodeId, metadata);
                        return CreateToolResponse(
                            $"Successfully added node: '{nodeId}' with metadata: '{metadata}' (Internal ID: {internalId}). Total Nodes: {_store.NodeCount}");
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }
                }

                case "add_edge":
                {
                    string source = GetRequiredString(args, "source");
                    string target = GetRequiredString(args, "target");
                    string relation = GetRequiredString(args, "relation");
                    float weight = args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("weight", out JsonElement wElem)
                        && wElem.ValueKind == JsonValueKind.Number
                        ? wElem.GetSingle()
                        : 1.0f;

                    _stateLock.EnterReadLock();
                    try
                    {
                        _store.AddEdge(source, target, relation, weight);
                        return CreateToolResponse(
                            $"Successfully linked {source} -> {relation} -> {target}. Total Edges: {_store.EdgeCount}");
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }
                }

                case "find_shortest_path":
                {
                    string start = GetRequiredString(args, "startId");
                    string target = GetRequiredString(args, "targetId");
                    bool weighted = args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("weighted", out JsonElement weightedElem)
                        && (weightedElem.ValueKind == JsonValueKind.True || weightedElem.ValueKind == JsonValueKind.False)
                        && weightedElem.GetBoolean();

                    List<string> path;
                    _stateLock.EnterReadLock();
                    try
                    {
                        path = weighted
                            ? _search.FindShortestPathDijkstra(start, target)
                            : _search.FindShortestPath(start, target);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    string content = path.Count > 0
                        ? $"Path found: {string.Join(" -> ", path)}"
                        : $"No path exists between '{start}' and '{target}'.";

                    return CreateToolResponse(content);
                }

                case "find_neighborhood":
                {
                    string source = GetRequiredString(args, "sourceId");
                    if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("maxHops", out JsonElement maxHopsElem))
                    {
                        throw new ArgumentException("Missing required argument 'maxHops'.");
                    }

                    int maxHops = maxHopsElem.GetInt32();
                    List<string> neighbors;
                    _stateLock.EnterReadLock();
                    try
                    {
                        neighbors = _search.FindNeighborhood(source, maxHops);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    string content = neighbors.Count > 0
                        ? $"Found {neighbors.Count} nodes within {maxHops} hops:\n{string.Join(", ", neighbors)}"
                        : $"No neighbors found within {maxHops} hops for '{source}'.";

                    return CreateToolResponse(content);
                }

                case "save_graph":
                {
                    string rawPath = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filePath", out JsonElement pathElem)
                        ? (pathElem.GetString() ?? "graph_database.bin")
                        : "graph_database.bin";
                    string filePath = ResolveSafePath(rawPath);

                    int nodeCount;
                    int edgeCount;
                    _stateLock.EnterReadLock();
                    try
                    {
                        _store.SaveToDisk(filePath);
                        nodeCount = _store.NodeCount;
                        edgeCount = _store.EdgeCount;
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    long size = new FileInfo(filePath).Length;
                    return CreateToolResponse(
                        $"Successfully persisted raw graph arrays to '{filePath}' ({size / 1024.0 / 1024.0:F2} MB). Verified Nodes: {nodeCount} | Edges: {edgeCount}");
                }

                case "load_graph":
                {
                    string rawPath = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filePath", out JsonElement pathElem)
                        ? (pathElem.GetString() ?? "graph_database.bin")
                        : "graph_database.bin";
                    string filePath = ResolveSafePath(rawPath);

                    if (!File.Exists(filePath))
                    {
                        throw new FileNotFoundException($"Graph database file not found at path: '{filePath}'", filePath);
                    }

                    var revivedStore = GraphStore.LoadFromDisk(filePath);
                    var revivedSearch = new GraphSearch(revivedStore);
                    GraphStore? previousOwnedStore = null;
                    int nodeCount;
                    int edgeCount;

                    _stateLock.EnterWriteLock();
                    try
                    {
                        if (_ownsCurrentStore && !ReferenceEquals(_store, revivedStore))
                        {
                            previousOwnedStore = _store;
                        }

                        _store = revivedStore;
                        _search = revivedSearch;
                        _ownsCurrentStore = true;
                        nodeCount = _store.NodeCount;
                        edgeCount = _store.EdgeCount;
                    }
                    finally
                    {
                        _stateLock.ExitWriteLock();
                    }

                    previousOwnedStore?.Dispose();

                    return CreateToolResponse(
                        $"Successfully loaded graph database from '{filePath}'. Verified Nodes: {nodeCount} | Edges: {edgeCount}");
                }

                case "index_codebase":
                {
                    string rawRoot = GetRequiredString(args, "rootPath");
                    string rootDir = ResolveSafeDirectoryPath(rawRoot, _allowedCodeRoot);
                    int maxFiles = GetOptionalInt(args, "maxFiles", 10_000, 1, 50_000);
                    bool replaceExisting = args.ValueKind != JsonValueKind.Object
                        || !args.TryGetProperty("replaceExisting", out JsonElement repElem)
                        || repElem.ValueKind != JsonValueKind.False;
                    string? rawSavePath = args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("savePath", out JsonElement saveElem)
                        && saveElem.ValueKind == JsonValueKind.String
                        ? saveElem.GetString()
                        : null;
                    string? savePath = string.IsNullOrWhiteSpace(rawSavePath) ? null : ResolveSafePath(rawSavePath);

                    var options = new CodeGraphIndexOptions { MaxFiles = maxFiles };
                    CodeGraphIndexStats stats;

                    if (replaceExisting)
                    {
                        var (newStore, indexStats) = CodeGraphIndexer.IndexDirectory(rootDir, options);
                        stats = indexStats;
                        var newSearch = new GraphSearch(newStore);
                        GraphStore? previousOwnedStore = null;

                        if (savePath is not null)
                        {
                            newStore.SaveToDisk(savePath);
                        }

                        _stateLock.EnterWriteLock();
                        try
                        {
                            if (_ownsCurrentStore && !ReferenceEquals(_store, newStore))
                            {
                                previousOwnedStore = _store;
                            }
                            _store = newStore;
                            _search = newSearch;
                            _ownsCurrentStore = true;
                        }
                        finally
                        {
                            _stateLock.ExitWriteLock();
                        }

                        previousOwnedStore?.Dispose();
                    }
                    else
                    {
                        _stateLock.EnterReadLock();
                        try
                        {
                            stats = CodeGraphIndexer.IndexDirectory(rootDir, _store, options);
                            if (savePath is not null)
                            {
                                _store.SaveToDisk(savePath);
                            }
                        }
                        finally
                        {
                            _stateLock.ExitReadLock();
                        }
                    }

                    return CreateToolResponse(CodeGraphJson.SerializeIndexStats(stats));
                }

                case "find_symbol":
                {
                    string query = GetRequiredString(args, "query");
                    string? kind = args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("kind", out JsonElement kindElem)
                        && kindElem.ValueKind == JsonValueKind.String
                        ? kindElem.GetString()
                        : null;
                    int limit = GetOptionalInt(args, "limit", 25, 1, 500);

                    List<CodeSymbolInfo> symbols;
                    _stateLock.EnterReadLock();
                    try
                    {
                        symbols = CodeGraphQuery.FindSymbols(_store, query, kind, limit);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    return CreateToolResponse(CodeGraphJson.SerializeSymbols(symbols));
                }

                case "find_callers":
                {
                    string symbol = GetRequiredString(args, "symbol");
                    int maxDepth = GetOptionalInt(args, "maxDepth", 2, 1, 10);
                    int limit = GetOptionalInt(args, "limit", 50, 1, 500);

                    List<CodeSymbolInfo> roots;
                    List<CodeCallerHit> callers;
                    _stateLock.EnterReadLock();
                    try
                    {
                        (roots, callers) = CodeGraphQuery.FindCallers(_store, symbol, maxDepth, limit);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    return CreateToolResponse(CodeGraphJson.SerializeCallers(roots, callers));
                }

                case "find_impact":
                {
                    string target = GetRequiredString(args, "target");
                    int maxDepth = GetOptionalInt(args, "maxDepth", 3, 1, 10);
                    int limit = GetOptionalInt(args, "limit", 100, 1, 1000);

                    CodeImpactReport report;
                    _stateLock.EnterReadLock();
                    try
                    {
                        report = CodeGraphQuery.FindImpact(_store, target, maxDepth, limit);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    return CreateToolResponse(CodeGraphJson.SerializeImpact(report));
                }

                case "get_file_outline":
                {
                    string filePath = GetRequiredString(args, "filePath");

                    CodeFileOutline? outline;
                    _stateLock.EnterReadLock();
                    try
                    {
                        outline = CodeGraphQuery.GetFileOutline(_store, filePath);
                    }
                    finally
                    {
                        _stateLock.ExitReadLock();
                    }

                    return outline is not null
                        ? CreateToolResponse(CodeGraphJson.SerializeOutline(outline))
                        : CreateToolResponse($"File '{filePath}' not found in indexed code graph.", isError: true);
                }

                default:
                    throw new NotSupportedException($"Tool '{name}' is not supported.");
            }
        }

        private string ResolveSafeDirectoryPath(string requestedPath, string allowedRoot)
        {
            if (string.IsNullOrWhiteSpace(requestedPath) || requestedPath.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Invalid directory path.");
            }

            string normalized = requestedPath.Replace('\\', '/');
            foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    throw new UnauthorizedAccessException($"Path traversal segments ('..') are not allowed in directory path '{requestedPath}'.");
                }
            }

            string trimmedRoot = allowedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string combined = Path.IsPathRooted(requestedPath)
                ? Path.GetFullPath(requestedPath)
                : Path.GetFullPath(Path.Combine(allowedRoot, requestedPath));
            string trimmedCombined = combined.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            string basePrefix = trimmedRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool inside = string.Equals(trimmedCombined, trimmedRoot, comparison)
                || combined.StartsWith(basePrefix, comparison);
            if (!inside)
            {
                throw new UnauthorizedAccessException($"Directory path '{requestedPath}' resolves outside allowed directory.");
            }

            ValidateNoEscapingReparsePoint(allowedRoot, basePrefix, combined, requestedPath, comparison);
            return combined;
        }

        private static int GetOptionalInt(JsonElement args, string propertyName, int defaultValue, int min, int max)
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(propertyName, out JsonElement elem))
                return defaultValue;
            if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out int v))
                return Math.Clamp(v, min, max);
            return defaultValue;
        }

        private string ResolveSafePath(string requestedPath)
        {
            if (string.IsNullOrWhiteSpace(requestedPath) || requestedPath.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Invalid graph file path.");
            }

            string normalized = requestedPath.Replace('\\', '/');
            foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    throw new UnauthorizedAccessException($"Path traversal segments ('..') are not allowed in graph path '{requestedPath}'.");
                }
            }

            string combined = Path.IsPathRooted(requestedPath)
                ? Path.GetFullPath(requestedPath)
                : Path.GetFullPath(Path.Combine(_allowedBaseDirectory, requestedPath));

            string basePrefix = _allowedBaseDirectory.EndsWith(Path.DirectorySeparatorChar)
                ? _allowedBaseDirectory
                : _allowedBaseDirectory + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!combined.StartsWith(basePrefix, comparison))
            {
                throw new UnauthorizedAccessException($"Graph path '{requestedPath}' resolves outside allowed directory.");
            }

            // Root-down symlink/junction/reparse-point containment check.
            ValidateNoEscapingReparsePoint(_allowedBaseDirectory, basePrefix, combined, requestedPath, comparison);

            return combined;
        }

        private static void ValidateNoEscapingReparsePoint(
            string allowedBaseDirectory,
            string basePrefix,
            string combined,
            string requestedPath,
            StringComparison comparison)
        {
            string rel = Path.GetRelativePath(allowedBaseDirectory, combined);
            if (rel == "." || string.IsNullOrEmpty(rel))
            {
                return;
            }

            string current = allowedBaseDirectory;
            string[] parts = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);

                // Never call ResolveLinkTarget on a volume root (e.g. C:\ or /).
                string? root = Path.GetPathRoot(current);
                if (string.Equals(current, root, comparison))
                {
                    continue;
                }

                // Check FileAttributes via lstat-equivalent semantics; also catch dangling symlinks
                // where Path.Exists(current) returns false because the link target does not exist yet.
                FileAttributes attrs;
                bool exists;
                try
                {
                    attrs = File.GetAttributes(current);
                    exists = true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    attrs = 0;
                    exists = false;
                }

                if (!exists)
                {
                    var fi = new FileInfo(current);
                    var di = new DirectoryInfo(current);
                    FileSystemInfo? danglingInfo = fi.LinkTarget != null ? fi : (di.LinkTarget != null ? di : null);
                    if (danglingInfo != null)
                    {
                        FileSystemInfo? danglingTarget = danglingInfo.ResolveLinkTarget(returnFinalTarget: true);
                        if (danglingTarget == null)
                        {
                            throw new UnauthorizedAccessException($"Graph path '{requestedPath}' contains an unresolvable dangling symlink.");
                        }

                        string resolvedDangling = Path.GetFullPath(danglingTarget.FullName);
                        string trimmedBaseD = allowedBaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        bool danglingInside = resolvedDangling.StartsWith(basePrefix, comparison)
                            || string.Equals(resolvedDangling.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmedBaseD, comparison);
                        if (!danglingInside)
                        {
                            throw new UnauthorizedAccessException($"Graph path '{requestedPath}' escapes allowed directory via dangling symlink.");
                        }
                    }
                    break;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    bool isDir = (attrs & FileAttributes.Directory) != 0;
                    FileSystemInfo info = isDir ? new DirectoryInfo(current) : new FileInfo(current);
                    FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target == null)
                    {
                        throw new UnauthorizedAccessException($"Graph path '{requestedPath}' contains an unresolvable reparse point.");
                    }

                    string resolvedTarget = Path.GetFullPath(target.FullName);
                    string trimmedBase = allowedBaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    bool inside = resolvedTarget.StartsWith(basePrefix, comparison)
                        || string.Equals(resolvedTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmedBase, comparison);
                    if (!inside)
                    {
                        throw new UnauthorizedAccessException($"Graph path '{requestedPath}' escapes allowed directory via symlink or junction.");
                    }
                }
            }
        }

        private static string GetRequiredString(JsonElement args, string propertyName)
        {
            if (args.ValueKind != JsonValueKind.Object
                || !args.TryGetProperty(propertyName, out JsonElement prop)
                || prop.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Missing required string argument '{propertyName}'.");
            }

            return prop.GetString() ?? string.Empty;
        }

        private static McpToolCallResult CreateToolResponse(string text, bool? isError = null)
        {
            return new McpToolCallResult
            {
                Content =
                [
                    new McpContentItem { Type = "text", Text = text }
                ],
                IsError = isError
            };
        }

        private async Task SendInitializeResponseAsync(JsonElement? id, McpInitializeResult result)
        {
            var envelope = new McpInitializeResponse
            {
                Id = id,
                Result = result
            };
            string json = JsonSerializer.Serialize(envelope, GraphMcpJsonContext.Default.McpInitializeResponse);
            Log($"Sending response: {json}");
            await _writer.WriteLineAsync(json);
        }

        private async Task SendToolsListResponseAsync(JsonElement? id, McpToolsListResult result)
        {
            var envelope = new McpToolsListResponse
            {
                Id = id,
                Result = result
            };
            string json = JsonSerializer.Serialize(envelope, GraphMcpJsonContext.Default.McpToolsListResponse);
            Log($"Sending response: {json}");
            await _writer.WriteLineAsync(json);
        }

        private async Task SendToolCallResponseAsync(JsonElement? id, McpToolCallResult result)
        {
            var envelope = new McpToolCallResponse
            {
                Id = id,
                Result = result
            };
            string json = JsonSerializer.Serialize(envelope, GraphMcpJsonContext.Default.McpToolCallResponse);
            Log($"Sending response: {json}");
            await _writer.WriteLineAsync(json);
        }

        private async Task SendErrorAsync(JsonElement? id, int code, string message)
        {
            var envelope = new McpErrorResponse
            {
                Id = id,
                Error = new McpRpcError { Code = code, Message = message }
            };
            string json = JsonSerializer.Serialize(envelope, GraphMcpJsonContext.Default.McpErrorResponse);
            Log($"Sending error: {json}");
            await _writer.WriteLineAsync(json);
        }

        private async Task SendPingResponseAsync(JsonElement? id)
        {
            var envelope = new McpPingResponse
            {
                Id = id,
                Result = new McpEmptyResult()
            };
            string json = JsonSerializer.Serialize(envelope, GraphMcpJsonContext.Default.McpPingResponse);
            Log($"Sending ping response: {json}");
            await _writer.WriteLineAsync(json);
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                GraphStore? ownedStore = null;
                _stateLock.EnterWriteLock();
                try
                {
                    if (_disposed) return;
                    _disposed = true;
                    if (_ownsCurrentStore)
                    {
                        ownedStore = _store;
                        _ownsCurrentStore = false;
                    }
                }
                finally
                {
                    _stateLock.ExitWriteLock();
                }

                ownedStore?.Dispose();
                _stateLock.Dispose();

                if (_ownsIo)
                {
                    _reader.Dispose();
                    _writer.Dispose();
                }
            }
            else
            {
                _disposed = true;
            }
        }
    }

    // --- Native AOT Typed MCP DTOs ---

    public sealed class McpPingResponse
    {
        public string Jsonrpc { get; init; } = "2.0";
        public JsonElement? Id { get; init; }
        public required McpEmptyResult Result { get; init; }
    }

    public sealed class McpEmptyResult
    {
    }

    public sealed class McpInitializeResponse
    {
        public string Jsonrpc { get; init; } = "2.0";
        public JsonElement? Id { get; init; }
        public required McpInitializeResult Result { get; init; }
    }

    public sealed class McpToolsListResponse
    {
        public string Jsonrpc { get; init; } = "2.0";
        public JsonElement? Id { get; init; }
        public required McpToolsListResult Result { get; init; }
    }

    public sealed class McpToolCallResponse
    {
        public string Jsonrpc { get; init; } = "2.0";
        public JsonElement? Id { get; init; }
        public required McpToolCallResult Result { get; init; }
    }

    public sealed class McpErrorResponse
    {
        public string Jsonrpc { get; init; } = "2.0";
        public JsonElement? Id { get; init; }
        public required McpRpcError Error { get; init; }
    }

    public sealed class McpRpcError
    {
        public int Code { get; init; }
        public required string Message { get; init; }
    }

    public sealed class McpInitializeResult
    {
        public required string ProtocolVersion { get; init; }
        public required McpCapabilities Capabilities { get; init; }
        public required McpServerInfo ServerInfo { get; init; }
    }

    public sealed class McpCapabilities
    {
        public required McpToolsCapability Tools { get; init; }
    }

    public sealed class McpToolsCapability
    {
        public bool ListChanged { get; init; }
    }

    public sealed class McpServerInfo
    {
        public required string Name { get; init; }
        public required string Version { get; init; }
    }

    public sealed class McpToolsListResult
    {
        public required McpToolDefinition[] Tools { get; init; }
    }

    public sealed class McpToolDefinition
    {
        public required string Name { get; init; }
        public required string Description { get; init; }
        public required McpInputSchema InputSchema { get; init; }
    }

    public sealed class McpInputSchema
    {
        public required string Type { get; init; }
        public required Dictionary<string, McpPropertySchema> Properties { get; init; }
        public string[]? Required { get; init; }
    }

    public sealed class McpPropertySchema
    {
        public required string Type { get; init; }
        public string? Description { get; init; }
    }

    public sealed class McpToolCallResult
    {
        public required McpContentItem[] Content { get; init; }
        public bool? IsError { get; init; }
    }

    public sealed class McpContentItem
    {
        public required string Type { get; init; }
        public required string Text { get; init; }
    }

    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false)]
    [JsonSerializable(typeof(McpInitializeResponse))]
    [JsonSerializable(typeof(McpToolsListResponse))]
    [JsonSerializable(typeof(McpToolCallResponse))]
    [JsonSerializable(typeof(McpErrorResponse))]
    [JsonSerializable(typeof(McpPingResponse))]
    [JsonSerializable(typeof(McpEmptyResult))]
    public partial class GraphMcpJsonContext : JsonSerializerContext
    {
    }
}
