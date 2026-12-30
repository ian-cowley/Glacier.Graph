using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Glacier.Graph.Storage;

namespace Glacier.Graph.CodeGraph
{
    /// <summary>
    /// Semantic edge override emitted by <c>glacier-codegraph-roslyn</c>.
    /// </summary>
    public sealed record SemanticEdgeOverride(
        string SourceFile,
        string SourceOwner,
        string SourceName,
        int SourceLine,
        string TargetFile,
        string TargetOwner,
        string TargetName,
        int TargetLine,
        string TargetKind,
        string TargetSignature,
        string Relation,
        string DispatchKind);

    /// <summary>
    /// Zero-reflection Native AOT reader/writer and applier for Roslyn semantic override overlays.
    /// Replaces heuristic edges for resolved callers with exact <see cref="CodeGraphConfidence.Semantic"/> edges.
    /// </summary>
    public static class CodeGraphSemanticOverlay
    {
        public static string SerializeOverlay(
            string sourceRoot,
            IReadOnlyList<SemanticEdgeOverride> edges,
            IReadOnlyCollection<string>? resolvedCallerKeys = null,
            int diagnosticsCount = 0)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schemaVersion", 1);
                w.WriteString("sourceRoot", sourceRoot);
                w.WriteString("generatedAtUtc", DateTime.UtcNow.ToString("O"));
                w.WriteNumber("diagnosticsCount", diagnosticsCount);
                w.WriteNumber("edgeCount", edges.Count);

                w.WriteStartArray("resolvedCallers");
                if (resolvedCallerKeys is not null)
                {
                    foreach (string key in resolvedCallerKeys)
                        w.WriteStringValue(key);
                }
                w.WriteEndArray();

                w.WriteStartArray("edges");
                foreach (SemanticEdgeOverride e in edges)
                {
                    w.WriteStartObject();
                    w.WriteString("sourceFile", e.SourceFile);
                    w.WriteString("sourceOwner", e.SourceOwner);
                    w.WriteString("sourceName", e.SourceName);
                    w.WriteNumber("sourceLine", e.SourceLine);
                    w.WriteString("targetFile", e.TargetFile);
                    w.WriteString("targetOwner", e.TargetOwner);
                    w.WriteString("targetName", e.TargetName);
                    w.WriteNumber("targetLine", e.TargetLine);
                    w.WriteString("targetKind", e.TargetKind);
                    w.WriteString("targetSignature", e.TargetSignature);
                    w.WriteString("relation", e.Relation);
                    w.WriteString("dispatchKind", e.DispatchKind);
                    w.WriteString("confidence", CodeGraphConfidence.Semantic);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static int ApplyFromFile(GraphStore store, string overlayPath)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentException.ThrowIfNullOrWhiteSpace(overlayPath);
            string json = File.ReadAllText(overlayPath, Encoding.UTF8);
            return ApplyJson(store, json);
        }

        public static int ApplyJson(GraphStore store, string overlayJson)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(overlayJson)) return 0;

            using JsonDocument doc = JsonDocument.Parse(overlayJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return 0;

            var resolvedCallerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("resolvedCallers", out JsonElement rcArr) && rcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in rcArr.EnumerateArray())
                {
                    string? key = item.GetString();
                    if (!string.IsNullOrEmpty(key)) resolvedCallerKeys.Add(key);
                }
            }

            var edges = new List<SemanticEdgeOverride>();
            if (root.TryGetProperty("edges", out JsonElement edgesArr) && edgesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in edgesArr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string srcFile = NormalizeRel(GetStr(el, "sourceFile"));
                    string dstFile = NormalizeRel(GetStr(el, "targetFile"));
                    string rel = GetStr(el, "relation");
                    if (rel.Length == 0) continue;

                    edges.Add(new SemanticEdgeOverride(
                        srcFile,
                        GetStr(el, "sourceOwner"),
                        GetStr(el, "sourceName"),
                        GetInt(el, "sourceLine"),
                        dstFile,
                        GetStr(el, "targetOwner"),
                        GetStr(el, "targetName"),
                        GetInt(el, "targetLine"),
                        GetStr(el, "targetKind"),
                        GetStr(el, "targetSignature"),
                        rel,
                        GetStr(el, "dispatchKind")));
                }
            }

            if (edges.Count == 0 && resolvedCallerKeys.Count == 0)
                return 0;

            int applied = 0;
            store.EnterWriteLock();
            try
            {
                var byExactKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var byFileOwnerName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                    if (!CodeGraphJson.TryParseSymbolMetadata(nodeId, store._nodeMetadata[id], out CodeSymbolInfo sym)) continue;
                    if (sym.FilePath.Length == 0) continue;

                    string exactKey = MakeLineKey(sym.FilePath, sym.Owner, sym.Name, sym.Line);
                    byExactKey.TryAdd(exactKey, nodeId);

                    string fuzzyKey = MakeNameKey(sym.FilePath, sym.Owner, sym.Name);
                    if (!byFileOwnerName.TryGetValue(fuzzyKey, out var list))
                    {
                        list = [];
                        byFileOwnerName[fuzzyKey] = list;
                    }
                    list.Add(nodeId);
                }

                string ResolveNode(string file, string owner, string name, int line, string kind, string sig)
                {
                    string exact = MakeLineKey(file, owner, name, line);
                    if (byExactKey.TryGetValue(exact, out string? exactId))
                        return exactId;

                    string fuzzy = MakeNameKey(file, owner, name);
                    if (byFileOwnerName.TryGetValue(fuzzy, out var matches) && matches.Count > 0)
                    {
                        // Pick closest line if multiple overloads share (file, owner, name)
                        if (matches.Count == 1 || line <= 0)
                            return matches[0];

                        string best = matches[0];
                        int bestDelta = int.MaxValue;
                        foreach (string candId in matches)
                        {
                            if (store.TryGetInternalIdUnsafe(candId, out int cid) &&
                                CodeGraphJson.TryParseSymbolMetadata(candId, store._nodeMetadata[cid], out CodeSymbolInfo cs))
                            {
                                int delta = Math.Abs(cs.Line - line);
                                if (delta < bestDelta)
                                {
                                    bestDelta = delta;
                                    best = candId;
                                }
                            }
                        }
                        return best;
                    }

                    // Materialize missing symbol node (e.g., overloaded ctor or external-to-scan file)
                    string ownerPrefix = owner.Length > 0 ? $"{owner}." : string.Empty;
                    bool isType = kind is "class" or "interface" or "struct" or "record" or "enum" or "trait";
                    string nodeId = isType
                        ? $"type:{file}:{name}:{line}"
                        : $"fn:{file}:{ownerPrefix}{name}:{line}";
                    string qualName = owner.Length > 0 ? $"{owner}.{name}" : name;
                    var info = new CodeSymbolInfo(
                        nodeId,
                        kind.Length > 0 ? kind : (isType ? "class" : "method"),
                        name,
                        qualName,
                        owner,
                        file,
                        line,
                        line,
                        sig,
                        "csharp");
                    store.AddNodeOrUpdateUnsafe(nodeId, CodeGraphJson.SerializeSymbolMetadata(info));
                    string fileNodeId = $"file:{file}";
                    if (store.TryGetInternalIdUnsafe(fileNodeId, out _))
                    {
                        store.AddOrUpgradeEdgeUnsafe(fileNodeId, nodeId, CodeGraphRelation.Defines, CodeGraphConfidence.SemanticWeight);
                        store.AddOrUpgradeEdgeUnsafe(nodeId, fileNodeId, CodeGraphRelation.DefinedIn, CodeGraphConfidence.SemanticWeight);
                    }
                    byExactKey[exact] = nodeId;
                    if (!byFileOwnerName.TryGetValue(fuzzy, out var newList))
                    {
                        newList = [];
                        byFileOwnerName[fuzzy] = newList;
                    }
                    newList.Add(nodeId);
                    return nodeId;
                }

                // Clear heuristic CALLS edges for callers that Roslyn resolved authoritatively
                var clearedCallers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in resolvedCallerKeys)
                {
                    if (byExactKey.TryGetValue(key, out string? callerNodeId))
                    {
                        clearedCallers.Add(callerNodeId);
                    }
                    else
                    {
                        string[] parts = key.Split('|');
                        if (parts.Length >= 3 && byFileOwnerName.TryGetValue(MakeNameKey(parts[0], parts[1], parts[2]), out var list))
                        {
                            foreach (string cid in list) clearedCallers.Add(cid);
                        }
                    }
                }

                foreach (string callerId in clearedCallers)
                {
                    if (!store.TryGetInternalIdUnsafe(callerId, out int srcInternal)) continue;

                    // Track targets we remove heuristic CALLS to so we also unlink their inverse CALLED_BY
                    var removedTargets = new List<string>();
                    store.RemoveOutwardEdgesWhereUnsafe(srcInternal, (targetExt, rel, weight) =>
                    {
                        if (string.Equals(rel, CodeGraphRelation.Calls, StringComparison.Ordinal) &&
                            weight > 0.75f)
                        {
                            removedTargets.Add(targetExt);
                            return true;
                        }
                        return false;
                    });

                    foreach (string tgtExt in removedTargets)
                    {
                        if (!store.TryGetInternalIdUnsafe(tgtExt, out int tgtInternal)) continue;
                        store.RemoveOutwardEdgesWhereUnsafe(tgtInternal, (backExt, rel, weight) =>
                            string.Equals(rel, CodeGraphRelation.CalledBy, StringComparison.Ordinal) &&
                            string.Equals(backExt, callerId, StringComparison.Ordinal) &&
                            weight > 0.75f);
                    }
                }

                foreach (SemanticEdgeOverride e in edges)
                {
                    if (e.SourceFile.Length == 0 || e.TargetFile.Length == 0 || e.SourceName.Length == 0 || e.TargetName.Length == 0)
                        continue;

                    string srcNode = ResolveNode(e.SourceFile, e.SourceOwner, e.SourceName, e.SourceLine,
                        e.Relation == CodeGraphRelation.Inherits ? "class" : "method", string.Empty);
                    string dstNode = ResolveNode(e.TargetFile, e.TargetOwner, e.TargetName, e.TargetLine,
                        e.TargetKind, e.TargetSignature);

                    if (string.Equals(srcNode, dstNode, StringComparison.Ordinal))
                        continue;

                    store.AddOrUpgradeEdgeUnsafe(srcNode, dstNode, e.Relation, CodeGraphConfidence.SemanticWeight);
                    string? inverse = GetInverseRelation(e.Relation);
                    if (inverse is not null)
                    {
                        store.AddOrUpgradeEdgeUnsafe(dstNode, srcNode, inverse, CodeGraphConfidence.SemanticWeight);
                    }
                    applied++;
                }
            }
            finally
            {
                store.ExitWriteLock();
            }

            return applied;
        }

        private static string? GetInverseRelation(string rel) => rel switch
        {
            CodeGraphRelation.Calls => CodeGraphRelation.CalledBy,
            CodeGraphRelation.CalledBy => CodeGraphRelation.Calls,
            CodeGraphRelation.Inherits => CodeGraphRelation.InheritedBy,
            CodeGraphRelation.InheritedBy => CodeGraphRelation.Inherits,
            CodeGraphRelation.References => CodeGraphRelation.ReferencedBy,
            CodeGraphRelation.ReferencedBy => CodeGraphRelation.References,
            _ => null,
        };

        private static string NormalizeRel(string path) => path.Trim().Replace('\\', '/');

        public static string MakeLineKey(string file, string owner, string name, int line) =>
            $"{NormalizeRel(file)}|{owner}|{name}|{line}";

        public static string MakeNameKey(string file, string owner, string name) =>
            $"{NormalizeRel(file)}|{owner}|{name}";

        private static string GetStr(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
                ? (el.GetString() ?? string.Empty)
                : string.Empty;

        private static int GetInt(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
                ? v
                : 0;
    }
}
