# Glacier.Graph MCP Server (`Glacier.Graph.Host`)

`Glacier.Graph.Host` wraps `GraphMcpServer` over BOM-free UTF-8 `stdin`/`stdout` JSON-RPC 2.0 (protocol version `2024-11-05`) so MCP clients such as Claude Desktop or Antigravity can build, query, and persist graphs in process.

## 1. Build or Publish

```powershell
# Build managed host DLL
dotnet build src/Glacier.Graph.Host/Glacier.Graph.Host.csproj -c Release

# Or publish standalone Native AOT / self-contained binary
dotnet publish src/Glacier.Graph.Host/Glacier.Graph.Host.csproj -c Release -o publish/mcp-host
```

## 2. Client Configuration

Pass the optional startup `.bin` graph database path as `args[0]` (defaults to `graph_database.bin` inside the allowed data directory):

```json
{
  "mcpServers": {
    "glacier-graph": {
      "command": "dotnet",
      "args": [
        "ABS_PATH_TO_REPO/src/Glacier.Graph.Host/bin/Release/net10.0/Glacier.Graph.Host.dll",
        "ABS_PATH_TO_DATA/graph_database.bin"
      ],
      "env": {
        "GLACIER_GRAPH_DATA_DIR": "ABS_PATH_TO_DATA",
        "GLACIER_GRAPH_MCP_DEBUG": "0"
      }
    }
  }
}
```

## 3. Path Jailing & Environment Variables

| Variable | Default | Purpose |
| :--- | :--- | :--- |
| `GLACIER_GRAPH_DATA_DIR` | Parent dir of `args[0]`, or `<AppContext.BaseDirectory>/graph_data` | Base directory enforced by `ResolveSafePath` for `save_graph` and `load_graph`. Rejects `..` traversal segments, NUL bytes, and paths escaping the directory. |
| `GLACIER_GRAPH_CODE_DIR` | Falls back to `GLACIER_GRAPH_DATA_DIR` | Base directory enforced by `ResolveSafeDirectoryPath` for `index_codebase`. Rejects `..` traversal segments and escaping symlinks. |
| `GLACIER_GRAPH_MCP_DEBUG` | Unset (`false`) | Set to `1` or `true` to write timestamped JSON-RPC diagnostic logs to `stderr`. Disabled by default; never writes files under `BaseDirectory`. |

## 4. Exposed Tools

All seven tools are registered via source-generated DTOs (`GraphMcpJsonContext`):

| Tool | Required Args | Optional Args | Behavior |
| :--- | :--- | :--- | :--- |
| `ping` | — | — | Returns `"pong"` to verify host responsiveness. |
| `add_node` | `id` (`string`) | `metadata` (`string`) | Inserts a node or updates its metadata and returns total node count. |
| `add_edge` | `source`, `target`, `relation` (`string`) | `weight` (`number`, default `1.0`) | Creates nodes automatically if absent and links a directed weighted edge. |
| `find_shortest_path` | `startId`, `targetId` (`string`) | `weighted` (`boolean`, default `false`) | Runs unweighted BFS or weighted Dijkstra (`weighted: true`) and returns `"A -> B -> ..."`. |
| `find_neighborhood` | `sourceId` (`string`), `maxHops` (`integer`) | — | Lists all reachable nodes within `maxHops`. |
| `save_graph` | — | `filePath` (`string`, default `graph_database.bin`) | Atomically persists `GraphStore` arrays inside `GLACIER_GRAPH_DATA_DIR`. |
| `load_graph` | — | `filePath` (`string`, default `graph_database.bin`) | Validates, loads, and atomically swaps in a saved `.bin` store under write lock. |
| `index_codebase` | `rootPath` (`string`) | `maxFiles`, `replaceExisting`, `savePath` | Indexes C#, Python, TS/JS, Rust, and C/C++/CUDA/HIP source files into the graph store inside `GLACIER_GRAPH_CODE_DIR`. |
| `find_symbol` | `query` (`string`) | `kind` (`string`), `limit` (`integer`) | Returns ranked symbol matches (exact name, qualified name, prefix, substring, or path). |
| `find_callers` | `symbol` (`string`) | `maxDepth` (`integer`), `limit` (`integer`) | BFS over `CALLED_BY`, `REFERENCED_BY`, and `INHERITED_BY` edges. |
| `find_impact` | `target` (`string`) | `maxDepth` (`integer`), `limit` (`integer`) | Computes affected files and symbols for a modified file path or symbol. |
| `get_file_outline` | `filePath` (`string`) | — | Lists imports, declared types, functions, and outgoing referenced files. |
