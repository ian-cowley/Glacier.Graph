using System;
using System.Collections.Generic;
using System.Linq;
using Glacier.Graph.Storage;

namespace Glacier.Graph.CodeGraph
{
    /// <summary>
    /// Fast local symbol search, caller lookup, impact analysis, and file-outline queries
    /// over any <see cref="GraphStore"/> populated by <see cref="CodeGraphIndexer"/>
    /// (including graphs revived via <see cref="GraphStore.LoadFromDisk"/>).
    /// </summary>
    public static class CodeGraphQuery
    {
        private static readonly HashSet<string> CallerRelations = new(StringComparer.Ordinal)
        {
            CodeGraphRelation.CalledBy,
            CodeGraphRelation.ReferencedBy,
            CodeGraphRelation.InheritedBy,
        };

        private static readonly HashSet<string> ImpactRelations = new(StringComparer.Ordinal)
        {
            CodeGraphRelation.CalledBy,
            CodeGraphRelation.ReferencedBy,
            CodeGraphRelation.InheritedBy,
            CodeGraphRelation.ImportedBy,
            CodeGraphRelation.DefinedIn,
            CodeGraphRelation.DependedOnByRepo,
            CodeGraphRelation.ReferencedByAssembly,
        };

        /// <summary>
        /// Searches indexed code symbols ranked by exact name, qualified name, prefix, substring, and path match.
        /// </summary>
        public static List<CodeSymbolInfo> FindSymbols(
            GraphStore store,
            string query,
            string? kind = null,
            int limit = 25)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(query) || limit <= 0) return [];

            string q = query.Trim();
            string? normKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
            var matches = new List<(int Score, CodeSymbolInfo Symbol)>();

            store.EnterReadLock();
            try
            {
                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                    string? meta = store._nodeMetadata[id];
                    if (!CodeGraphJson.TryParseSymbolMetadata(nodeId, meta, out CodeSymbolInfo sym)) continue;

                    if (normKind is not null && !string.Equals(sym.Kind, normKind, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int score = ScoreSymbol(sym, q);
                    if (score > 0)
                    {
                        matches.Add((score, sym));
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            return matches
                .OrderByDescending(static m => m.Score)
                .ThenBy(static m => m.Symbol.Kind == "file" ? 1 : 0)
                .ThenBy(static m => m.Symbol.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static m => m.Symbol.Line)
                .Take(limit)
                .Select(static m => m.Symbol)
                .ToList();
        }

        /// <summary>
        /// Finds callers, referrers, and subclasses/implementors of the target symbol up to <paramref name="maxDepth"/> hops.
        /// </summary>
        public static (List<CodeSymbolInfo> Roots, List<CodeCallerHit> Callers) FindCallers(
            GraphStore store,
            string symbolQuery,
            int maxDepth = 2,
            int limit = 50)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(symbolQuery) || maxDepth <= 0 || limit <= 0)
                return ([], []);

            List<CodeSymbolInfo> roots = ResolveRootSymbols(store, symbolQuery, includeFileDefines: false, maxRoots: 5);
            if (roots.Count == 0) return ([], []);

            List<CodeCallerHit> hits = TraverseReverse(store, roots, CallerRelations, maxDepth, limit, includeFiles: false);
            return (roots, hits);
        }

        /// <summary>
        /// Computes reverse-dependency blast radius for a file path, symbol ID, or symbol name.
        /// </summary>
        public static CodeImpactReport FindImpact(
            GraphStore store,
            string target,
            int maxDepth = 3,
            int limit = 100)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(target) || maxDepth <= 0 || limit <= 0)
                return new CodeImpactReport([], [], []);

            List<CodeSymbolInfo> roots = ResolveRootSymbols(store, target, includeFileDefines: true, maxRoots: 10);
            if (roots.Count == 0)
                return new CodeImpactReport([], [], []);

            List<CodeCallerHit> affected = TraverseReverse(store, roots, ImpactRelations, maxDepth, limit, includeFiles: true);
            var rootFiles = roots
                .Where(static r => r.FilePath.Length > 0)
                .Select(static r => r.FilePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var fileAgg = new Dictionary<string, (int Count, int MinDepth)>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeCallerHit hit in affected)
            {
                string file = hit.Symbol.FilePath;
                if (string.IsNullOrEmpty(file)) continue;
                if (hit.Symbol.Kind == "file" && rootFiles.Contains(file)) continue;

                if (fileAgg.TryGetValue(file, out var cur))
                {
                    fileAgg[file] = (cur.Count + 1, Math.Min(cur.MinDepth, hit.Depth));
                }
                else
                {
                    fileAgg[file] = (1, hit.Depth);
                }
            }

            List<CodeAffectedFile> affectedFiles = fileAgg
                .Select(static kv => new CodeAffectedFile(kv.Key, kv.Value.Count, kv.Value.MinDepth))
                .OrderBy(static f => f.MinDepth)
                .ThenByDescending(static f => f.SymbolCount)
                .ThenBy(static f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new CodeImpactReport(roots, affected, affectedFiles);
        }

        /// <summary>
        /// Returns imports, declared types, functions, and outgoing referenced files for one indexed source file.
        /// </summary>
        public static CodeFileOutline? GetFileOutline(GraphStore store, string filePath)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(filePath)) return null;

            string normReq = NormalizePathQuery(filePath);
            string? fileNodeId = null;
            CodeSymbolInfo? fileInfo = null;
            List<string> imports = [];

            store.EnterReadLock();
            try
            {
                fileNodeId = ResolveFileNodeIdUnsafe(store, normReq);
                if (fileNodeId is null) return null;

                if (!store.TryGetInternalIdUnsafe(fileNodeId, out int internalFileId)) return null;
                string? meta = store._nodeMetadata[internalFileId];
                if (!CodeGraphJson.TryParseSymbolMetadata(fileNodeId, meta, out fileInfo)) return null;
                imports = CodeGraphJson.ParseImportsFromFileMetadata(meta);

                var types = new List<CodeSymbolInfo>();
                var functions = new List<CodeSymbolInfo>();
                var definedSymbolIds = new List<int>();

                var fileEdges = store.GetOutwardEdgesUnsafe(internalFileId);
                var outgoingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                while (fileEdges.MoveNext())
                {
                    int targetId = fileEdges.CurrentTargetNodeId;
                    int relId = fileEdges.CurrentRelationId;
                    fileEdges.Advance();

                    string rel = store.GetRelationTypeUnsafe(relId);
                    string targetNodeId = store.GetExternalIdUnsafe(targetId);
                    string? targetMeta = store._nodeMetadata[targetId];

                    if (string.Equals(rel, CodeGraphRelation.Defines, StringComparison.Ordinal))
                    {
                        definedSymbolIds.Add(targetId);
                        if (CodeGraphJson.TryParseSymbolMetadata(targetNodeId, targetMeta, out CodeSymbolInfo sym))
                        {
                            if (sym.Kind is "method" or "function" or "constructor" or "kernel")
                                functions.Add(sym);
                            else
                                types.Add(sym);
                        }
                    }
                    else if (string.Equals(rel, CodeGraphRelation.Imports, StringComparison.Ordinal))
                    {
                        if (CodeGraphJson.TryParseSymbolMetadata(targetNodeId, targetMeta, out CodeSymbolInfo impSym) &&
                            impSym.FilePath.Length > 0)
                        {
                            outgoingFiles.Add(impSym.FilePath);
                        }
                    }
                }

                // Follow CALLS / REFERENCES / INHERITS from symbols defined in this file
                foreach (int symInternalId in definedSymbolIds)
                {
                    var symEdges = store.GetOutwardEdgesUnsafe(symInternalId);
                    while (symEdges.MoveNext())
                    {
                        int targetId = symEdges.CurrentTargetNodeId;
                        int relId = symEdges.CurrentRelationId;
                        symEdges.Advance();

                        string rel = store.GetRelationTypeUnsafe(relId);
                        if (rel is not (CodeGraphRelation.Calls or CodeGraphRelation.References or CodeGraphRelation.Inherits))
                            continue;

                        string targetNodeId = store.GetExternalIdUnsafe(targetId);
                        if (CodeGraphJson.TryParseSymbolMetadata(targetNodeId, store._nodeMetadata[targetId], out CodeSymbolInfo targetSym) &&
                            targetSym.FilePath.Length > 0 &&
                            !string.Equals(targetSym.FilePath, fileInfo.FilePath, StringComparison.OrdinalIgnoreCase))
                        {
                            outgoingFiles.Add(targetSym.FilePath);
                        }
                    }
                }

                return new CodeFileOutline(
                    fileInfo.FilePath,
                    fileInfo.Language,
                    fileInfo.EndLine,
                    imports,
                    types.OrderBy(static t => t.Line).ToList(),
                    functions.OrderBy(static f => f.Line).ToList(),
                    outgoingFiles.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToList());
            }
            finally
            {
                store.ExitReadLock();
            }
        }

        private static List<CodeSymbolInfo> ResolveRootSymbols(
            GraphStore store,
            string query,
            bool includeFileDefines,
            int maxRoots)
        {
            string trimmed = query.Trim();
            var roots = new List<CodeSymbolInfo>();

            // Exact node ID lookup first
            store.EnterReadLock();
            try
            {
                if (store.TryGetInternalIdUnsafe(trimmed, out int exactId) &&
                    CodeGraphJson.TryParseSymbolMetadata(trimmed, store._nodeMetadata[exactId], out CodeSymbolInfo exactSym))
                {
                    roots.Add(exactSym);
                }
                else if (store.TryGetInternalIdUnsafe($"repo:{trimmed}", out int repoId) &&
                    CodeGraphJson.TryParseSymbolMetadata($"repo:{trimmed}", store._nodeMetadata[repoId], out CodeSymbolInfo repoSym))
                {
                    roots.Add(repoSym);
                    if (store.TryGetInternalIdUnsafe($"asm:{trimmed}", out int asmTooId) &&
                        CodeGraphJson.TryParseSymbolMetadata($"asm:{trimmed}", store._nodeMetadata[asmTooId], out CodeSymbolInfo asmTooSym))
                    {
                        roots.Add(asmTooSym);
                    }
                }
                else if (store.TryGetInternalIdUnsafe($"asm:{trimmed}", out int asmId) &&
                    CodeGraphJson.TryParseSymbolMetadata($"asm:{trimmed}", store._nodeMetadata[asmId], out CodeSymbolInfo asmSym))
                {
                    roots.Add(asmSym);
                }
                else if (includeFileDefines)
                {
                    string normPath = NormalizePathQuery(trimmed);
                    string? fileNodeId = ResolveFileNodeIdUnsafe(store, normPath);
                    if (fileNodeId is not null && store.TryGetInternalIdUnsafe(fileNodeId, out int fid))
                    {
                        if (CodeGraphJson.TryParseSymbolMetadata(fileNodeId, store._nodeMetadata[fid], out CodeSymbolInfo fileSym))
                        {
                            roots.Add(fileSym);
                        }
                        var edges = store.GetOutwardEdgesUnsafe(fid);
                        while (edges.MoveNext())
                        {
                            int tid = edges.CurrentTargetNodeId;
                            int relId = edges.CurrentRelationId;
                            edges.Advance();
                            if (!string.Equals(store.GetRelationTypeUnsafe(relId), CodeGraphRelation.Defines, StringComparison.Ordinal))
                                continue;
                            string tidExt = store.GetExternalIdUnsafe(tid);
                            if (CodeGraphJson.TryParseSymbolMetadata(tidExt, store._nodeMetadata[tid], out CodeSymbolInfo defSym))
                            {
                                roots.Add(defSym);
                            }
                        }
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            if (roots.Count > 0) return roots;

            // Fall back to ranked symbol search (preferring non-file symbols for caller queries)
            List<CodeSymbolInfo> found = FindSymbols(store, trimmed, kind: null, limit: maxRoots * 2);
            IEnumerable<CodeSymbolInfo> preferred = includeFileDefines
                ? found
                : found.Where(static s => s.Kind is not "file" and not "namespace");
            return preferred.Take(maxRoots).ToList();
        }

        private static List<CodeCallerHit> TraverseReverse(
            GraphStore store,
            List<CodeSymbolInfo> roots,
            HashSet<string> allowedRelations,
            int maxDepth,
            int limit,
            bool includeFiles)
        {
            var results = new List<CodeCallerHit>();
            var visited = new HashSet<int>();
            var queue = new Queue<(int InternalId, int Depth)>();

            store.EnterReadLock();
            try
            {
                foreach (var root in roots)
                {
                    if (store.TryGetInternalIdUnsafe(root.NodeId, out int rid) && visited.Add(rid))
                    {
                        queue.Enqueue((rid, 0));
                    }
                }

                while (queue.Count > 0 && results.Count < limit)
                {
                    var (curId, depth) = queue.Dequeue();
                    if (depth >= maxDepth) continue;

                    var edges = store.GetOutwardEdgesUnsafe(curId);
                    while (edges.MoveNext() && results.Count < limit)
                    {
                        int targetId = edges.CurrentTargetNodeId;
                        int relId = edges.CurrentRelationId;
                        float edgeWeight = edges.CurrentWeight;
                        edges.Advance();

                        string rel = store.GetRelationTypeUnsafe(relId);
                        if (!allowedRelations.Contains(rel)) continue;
                        if (!visited.Add(targetId)) continue;

                        string targetExt = store.GetExternalIdUnsafe(targetId);
                        if (!CodeGraphJson.TryParseSymbolMetadata(targetExt, store._nodeMetadata[targetId], out CodeSymbolInfo sym))
                            continue;

                        if (!includeFiles && sym.Kind is "file" or "namespace")
                        {
                            queue.Enqueue((targetId, depth + 1));
                            continue;
                        }

                        if (sym.Kind == "namespace") continue;

                        string confidence = CodeGraphConfidence.FromWeight(edgeWeight);
                        results.Add(new CodeCallerHit(sym, rel, depth + 1, confidence));
                        queue.Enqueue((targetId, depth + 1));
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            return results;
        }

        private static string? ResolveFileNodeIdUnsafe(GraphStore store, string normalizedQuery)
        {
            string direct = normalizedQuery.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? normalizedQuery
                : "file:" + normalizedQuery;
            if (store.TryGetInternalIdUnsafe(direct, out _)) return direct;

            string? bestMatch = null;
            int bestLen = int.MaxValue;
            StringComparison cmp = StringComparison.OrdinalIgnoreCase;

            for (int id = 1; id <= store._nodeCount; id++)
            {
                if (!store._internalToExternalId.TryGetValue(id, out string? extId)) continue;
                if (!extId.StartsWith("file:", StringComparison.Ordinal)) continue;

                string rel = extId[5..];
                if (string.Equals(rel, normalizedQuery, cmp))
                    return extId;

                if ((rel.EndsWith("/" + normalizedQuery, cmp) || string.Equals(System.IO.Path.GetFileName(rel), normalizedQuery, cmp)) &&
                    rel.Length < bestLen)
                {
                    bestLen = rel.Length;
                    bestMatch = extId;
                }
            }

            return bestMatch;
        }

        private static string NormalizePathQuery(string path)
        {
            string s = path.Trim().Replace('\\', '/');
            if (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
            return s;
        }

        private static int ScoreSymbol(CodeSymbolInfo sym, string query)
        {
            if (string.Equals(sym.NodeId, query, StringComparison.OrdinalIgnoreCase)) return 110;
            if (string.Equals(sym.Name, query, StringComparison.Ordinal)) return 100;
            if (string.Equals(sym.Name, query, StringComparison.OrdinalIgnoreCase)) return 96;
            if (string.Equals(sym.QualifiedName, query, StringComparison.OrdinalIgnoreCase)) return 95;
            if (sym.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 80;
            if (sym.QualifiedName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)) return 75;
            if (sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 50;
            if (sym.QualifiedName.Contains(query, StringComparison.OrdinalIgnoreCase)) return 40;
            if (sym.FilePath.Contains(query.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)) return 30;
            return 0;
        }
    }
}
