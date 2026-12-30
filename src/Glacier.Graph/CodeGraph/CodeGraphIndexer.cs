using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Glacier.Graph.Storage;

namespace Glacier.Graph.CodeGraph
{
    /// <summary>
    /// Indexes a local multi-language repository or multi-repo workspace into a <see cref="GraphStore"/>
    /// as a queryable code graph of files, namespaces, types, functions, imports, inheritance,
    /// call edges, type references, and cross-repo/assembly dependencies.
    /// Supports full and incremental SHA-256 / <c>git diff</c> delta updates.
    /// </summary>
    public static class CodeGraphIndexer
    {
        private const int MaxAmbiguousBareCallFanout = 15;
        private const int MaxFallbackCallTargets = 3;

        /// <summary>
        /// Indexes <paramref name="rootDirectory"/> into a new <see cref="GraphStore"/>.
        /// </summary>
        public static (GraphStore Store, CodeGraphIndexStats Stats) IndexDirectory(
            string rootDirectory,
            CodeGraphIndexOptions? options = null)
        {
            var store = new GraphStore(initialNodeCapacity: 4096, initialEdgeCapacity: 16384);
            try
            {
                CodeGraphIndexStats stats = IndexDirectory(rootDirectory, store, options);
                return (store, stats);
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Indexes <paramref name="rootDirectory"/> into an existing <see cref="GraphStore"/>.
        /// When <see cref="CodeGraphIndexOptions.Incremental"/> is true and matching metadata exists
        /// in <paramref name="store"/>, performs a delta update on changed/deleted files only.
        /// </summary>
        public static CodeGraphIndexStats IndexDirectory(
            string rootDirectory,
            GraphStore store,
            CodeGraphIndexOptions? options = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
            ArgumentNullException.ThrowIfNull(store);

            options ??= new CodeGraphIndexOptions();
            string fullRoot = Path.GetFullPath(rootDirectory);
            if (!Directory.Exists(fullRoot))
            {
                throw new DirectoryNotFoundException($"Code root directory not found: '{fullRoot}'.");
            }

            if (options.Incremental)
            {
                return IndexDirectoryIncremental(fullRoot, store, options);
            }

            return IndexDirectoryFull(fullRoot, store, options);
        }

        /// <summary>
        /// Incrementally updates <paramref name="store"/> by re-indexing only files changed or deleted
        /// since the previous index recorded in <see cref="CodeGraphJson.MetaNodeId"/>.
        /// Falls back to a full index if no compatible metadata exists.
        /// </summary>
        public static CodeGraphIndexStats IndexDirectoryIncremental(
            string rootDirectory,
            GraphStore store,
            CodeGraphIndexOptions? options = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
            ArgumentNullException.ThrowIfNull(store);

            options ??= new CodeGraphIndexOptions();
            string fullRoot = Path.GetFullPath(rootDirectory);
            if (!Directory.Exists(fullRoot))
            {
                throw new DirectoryNotFoundException($"Code root directory not found: '{fullRoot}'.");
            }

            string metaJson = store.GetNodeMetadata(CodeGraphJson.MetaNodeId);
            string normalizedRoot = CodeGraphDeltaDetector.NormalizeRootPath(fullRoot);
            if (!CodeGraphJson.TryParseCodeGraphMetadata(metaJson, out CodeGraphWorkspaceMetadata prevMeta) ||
                prevMeta.SchemaVersion < CodeGraphJson.CurrentSchemaVersion ||
                !string.Equals(CodeGraphDeltaDetector.NormalizeRootPath(prevMeta.RootPath), normalizedRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return IndexDirectoryFull(fullRoot, store, options);
            }

            var sw = Stopwatch.StartNew();
            DeltaDetectionResult delta = CodeGraphDeltaDetector.DetectChanges(fullRoot, options, prevMeta);

            var stats = new CodeGraphIndexStats
            {
                Incremental = true,
                FilesUnchanged = delta.UnchangedCount,
                FilesSkipped = delta.SkippedCount,
                FilesReindexed = delta.ChangedOrAddedRelativePaths.Count,
                FilesRemoved = delta.DeletedRelativePaths.Count,
                LastCommitSha = delta.PrimaryCommitSha,
            };

            if (delta.ChangedOrAddedRelativePaths.Count == 0 && delta.DeletedRelativePaths.Count == 0)
            {
                if (delta.ManifestChanged && options.IncludeWorkspaceManifest)
                {
                    RefreshWorkspaceManifest(fullRoot, store, options, stats);
                }

                if (!string.IsNullOrWhiteSpace(options.SemanticOverlayPath) && File.Exists(options.SemanticOverlayPath))
                {
                    stats.SemanticEdgesApplied = CodeGraphSemanticOverlay.ApplyFromFile(store, options.SemanticOverlayPath);
                }

                // Persist updated commit SHA / file stamps / csproj hashes if HEAD moved or dirty file reverted
                var updatedMeta = new CodeGraphWorkspaceMetadata(
                    normalizedRoot,
                    delta.PrimaryCommitSha,
                    CodeGraphJson.CurrentSchemaVersion,
                    DateTime.UtcNow.ToString("O"),
                    delta.NewFileHashes,
                    delta.CurrentRepoCommitShas,
                    delta.CurrentDirtyRelativePaths,
                    delta.NewCsprojHashes,
                    delta.NewFileStamps,
                    delta.NewCsprojStamps);
                store.AddNode(CodeGraphJson.MetaNodeId, CodeGraphJson.SerializeCodeGraphMetadata(updatedMeta));
                sw.Stop();
                stats.TotalNodes = store.NodeCount;
                stats.TotalEdges = store.EdgeCount;
                stats.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;
                return stats;
            }

            // Collect all impacted paths (modified + deleted)
            var affectedRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in delta.ChangedOrAddedRelativePaths) affectedRelPaths.Add(p);
            foreach (string p in delta.DeletedRelativePaths) affectedRelPaths.Add(p);

            // Snapshot nodes to remove, old symbol signatures, and saved incoming edges from unchanged files
            var nodesToRemove = new HashSet<string>(StringComparer.Ordinal);
            var oldExportedKeys = new HashSet<string>(StringComparer.Ordinal);
            var savedIncomingEdges = new List<SavedIncomingEdge>();
            var referrerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            store.EnterReadLock();
            try
            {
                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                    if (!CodeGraphJson.TryParseSymbolMetadata(nodeId, store._nodeMetadata[id], out CodeSymbolInfo sym)) continue;
                    if (sym.FilePath.Length == 0 || sym.Kind is "repo" or "assembly" or "package") continue;
                    if (!affectedRelPaths.Contains(sym.FilePath)) continue;

                    nodesToRemove.Add(nodeId);
                    if (sym.Kind is not "file" and not "namespace")
                    {
                        oldExportedKeys.Add(MakeExportKey(sym.FilePath, sym.Owner, sym.Name, sym.Kind));
                    }
                }

                // Walk every unchanged node to record incoming edges targeting nodes about to be removed
                var removedSet = nodesToRemove;
                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? srcExtId)) continue;
                    if (removedSet.Contains(srcExtId)) continue;
                    if (!CodeGraphJson.TryParseSymbolMetadata(srcExtId, store._nodeMetadata[id], out CodeSymbolInfo srcSym)) continue;
                    if (srcSym.Kind is "repo" or "assembly" or "package" or "namespace") continue;

                    var edges = store.GetOutwardEdgesUnsafe(id);
                    while (edges.MoveNext())
                    {
                        int tgtInternal = edges.CurrentTargetNodeId;
                        int relId = edges.CurrentRelationId;
                        float weight = edges.CurrentWeight;
                        edges.Advance();

                        string tgtExtId = store.GetExternalIdUnsafe(tgtInternal);
                        if (!removedSet.Contains(tgtExtId)) continue;

                        string rel = store.GetRelationTypeUnsafe(relId);
                        if (rel is CodeGraphRelation.Defines or CodeGraphRelation.DefinedIn or CodeGraphRelation.Contains)
                            continue;

                        if (!CodeGraphJson.TryParseSymbolMetadata(tgtExtId, store._nodeMetadata[tgtInternal], out CodeSymbolInfo tgtSym))
                            continue;

                        if (srcSym.FilePath.Length > 0 && !affectedRelPaths.Contains(srcSym.FilePath))
                        {
                            referrerFiles.Add(srcSym.FilePath);
                        }

                        // Save forward edges from unchanged nodes into affected nodes (inverse will be recreated too)
                        if (rel is CodeGraphRelation.Calls or CodeGraphRelation.References or CodeGraphRelation.Inherits or CodeGraphRelation.Imports)
                        {
                            savedIncomingEdges.Add(new SavedIncomingEdge(
                                srcExtId,
                                srcSym.FilePath,
                                rel,
                                weight,
                                tgtSym.FilePath,
                                tgtSym.Owner,
                                tgtSym.Name,
                                tgtSym.Kind));
                        }
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            // Parse changed/added files first to determine whether any exported symbol key changed
            var parsedChanged = new List<(ParsedFileSymbols Parsed, string Sha256)>(delta.ChangedOrAddedRelativePaths.Count);
            var newExportedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (string relPath in delta.ChangedOrAddedRelativePaths)
            {
                string fullPath = Path.Combine(fullRoot, relPath);
                string? lang = CodeLanguageScanner.DetectLanguage(fullPath);
                if (lang is null || !File.Exists(fullPath)) continue;

                string text;
                try { text = File.ReadAllText(fullPath, Encoding.UTF8); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    stats.FilesSkipped++;
                    continue;
                }

                string hash = delta.NewFileHashes.TryGetValue(relPath, out string? h) ? h : CodeGraphDeltaDetector.ComputeTextSha256(text);
                delta.NewFileHashes[relPath] = hash;
                ParsedFileSymbols parsed = CodeLanguageScanner.Scan(relPath, text, lang);
                parsedChanged.Add((parsed, hash));
                stats.FilesIndexed++;
                stats.LanguageCounts[lang] = stats.LanguageCounts.GetValueOrDefault(lang, 0) + 1;

                foreach (var t in parsed.Types)
                    newExportedKeys.Add(MakeExportKey(relPath, parsed.Namespace, t.Name, t.Kind));
                foreach (var fn in parsed.Functions)
                    newExportedKeys.Add(MakeExportKey(relPath, fn.OwnerType, fn.Name, fn.Kind));
            }

            // If a file was deleted or any exported symbol changed, also re-scan referrer files for exact parity
            bool exportsChanged = delta.DeletedRelativePaths.Count > 0 || !oldExportedKeys.SetEquals(newExportedKeys);
            if (exportsChanged && referrerFiles.Count > 0)
            {
                // Expand removal set to include referrer files' outgoing edges only (keep nodes cleanly rebuilt)
                var rescanRelPaths = referrerFiles.Where(r => !affectedRelPaths.Contains(r)).ToList();
                store.EnterReadLock();
                try
                {
                    var rescanSet = new HashSet<string>(rescanRelPaths, StringComparer.OrdinalIgnoreCase);
                    for (int id = 1; id <= store._nodeCount; id++)
                    {
                        if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                        if (!CodeGraphJson.TryParseSymbolMetadata(nodeId, store._nodeMetadata[id], out CodeSymbolInfo sym)) continue;
                        if (sym.FilePath.Length > 0 && rescanSet.Contains(sym.FilePath) && sym.Kind is not "repo" and not "assembly" and not "package")
                        {
                            nodesToRemove.Add(nodeId);
                        }
                    }
                }
                finally
                {
                    store.ExitReadLock();
                }

                // Also capture edges from non-rescanned files pointing into referrer files before removing them
                var extraIncoming = new List<SavedIncomingEdge>();
                store.EnterReadLock();
                try
                {
                    for (int id = 1; id <= store._nodeCount; id++)
                    {
                        if (!store._internalToExternalId.TryGetValue(id, out string? srcExtId)) continue;
                        if (nodesToRemove.Contains(srcExtId)) continue;
                        if (!CodeGraphJson.TryParseSymbolMetadata(srcExtId, store._nodeMetadata[id], out CodeSymbolInfo srcSym)) continue;
                        if (srcSym.Kind is "repo" or "assembly" or "package" or "namespace") continue;

                        var edges = store.GetOutwardEdgesUnsafe(id);
                        while (edges.MoveNext())
                        {
                            int tgtInternal = edges.CurrentTargetNodeId;
                            int relId = edges.CurrentRelationId;
                            float weight = edges.CurrentWeight;
                            edges.Advance();

                            string tgtExtId = store.GetExternalIdUnsafe(tgtInternal);
                            if (!nodesToRemove.Contains(tgtExtId)) continue;

                            string rel = store.GetRelationTypeUnsafe(relId);
                            if (rel is not (CodeGraphRelation.Calls or CodeGraphRelation.References or CodeGraphRelation.Inherits or CodeGraphRelation.Imports))
                                continue;
                            if (!CodeGraphJson.TryParseSymbolMetadata(tgtExtId, store._nodeMetadata[tgtInternal], out CodeSymbolInfo tgtSym))
                                continue;
                            extraIncoming.Add(new SavedIncomingEdge(
                                srcExtId, srcSym.FilePath, rel, weight, tgtSym.FilePath, tgtSym.Owner, tgtSym.Name, tgtSym.Kind));
                        }
                    }
                }
                finally
                {
                    store.ExitReadLock();
                }

                savedIncomingEdges.RemoveAll(e => nodesToRemove.Contains(e.SourceNodeId));
                savedIncomingEdges.AddRange(extraIncoming);

                foreach (string relPath in rescanRelPaths)
                {
                    string fullPath = Path.Combine(fullRoot, relPath);
                    string? lang = CodeLanguageScanner.DetectLanguage(fullPath);
                    if (lang is null || !File.Exists(fullPath)) continue;

                    string text;
                    try { text = File.ReadAllText(fullPath, Encoding.UTF8); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

                    string hash = delta.NewFileHashes.TryGetValue(relPath, out string? h) ? h : CodeGraphDeltaDetector.ComputeTextSha256(text);
                    delta.NewFileHashes[relPath] = hash;
                    ParsedFileSymbols parsed = CodeLanguageScanner.Scan(relPath, text, lang);
                    parsedChanged.Add((parsed, hash));
                    stats.FilesIndexed++;
                    stats.LanguageCounts[lang] = stats.LanguageCounts.GetValueOrDefault(lang, 0) + 1;
                }
            }

            // Remove stale nodes and all incident edges cleanly
            store.RemoveNodes(nodesToRemove, compactIfSparse: true);

            // Seed candidate lookup indices from remaining unchanged symbols in the store
            var typesByName = new Dictionary<string, List<SymbolCandidate>>(StringComparer.Ordinal);
            var funcsByName = new Dictionary<string, List<SymbolCandidate>>(StringComparer.Ordinal);
            var filesByNs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var filesByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            store.EnterReadLock();
            try
            {
                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                    if (!CodeGraphJson.TryParseSymbolMetadata(nodeId, store._nodeMetadata[id], out CodeSymbolInfo sym)) continue;

                    if (sym.Kind == "file")
                    {
                        string stem = Path.GetFileNameWithoutExtension(sym.FilePath);
                        if (stem.Length > 0) AddToList(filesByStem, stem, nodeId);
                    }
                    else if (sym.Kind is "class" or "interface" or "struct" or "record" or "enum" or "trait")
                    {
                        AddToList(typesByName, sym.Name, new SymbolCandidate(nodeId, sym.FilePath, sym.Owner, sym.Language, IsNewFile: false, SourceFileRef: null));
                        if (sym.Owner.Length > 0 && sym.FilePath.Length > 0)
                        {
                            AddToList(filesByNs, sym.Owner, $"file:{sym.FilePath}");
                        }
                    }
                    else if (sym.Kind is "method" or "function" or "constructor" or "kernel")
                    {
                        AddToList(funcsByName, sym.Name, new SymbolCandidate(nodeId, sym.FilePath, sym.Owner, sym.Language, IsNewFile: false, SourceFileRef: null));
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            // Insert new nodes & outgoing edges for parsedChanged
            var newNodesByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newFileNodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var edgeDedup = new HashSet<(string Source, string Target, string Relation)>();

            void AddEdgeOnce(string src, string dst, string rel, float weight = CodeGraphConfidence.HeuristicWeight)
            {
                if (string.Equals(src, dst, StringComparison.Ordinal)) return;
                if (edgeDedup.Add((src, dst, rel)))
                {
                    store.AddEdge(src, dst, rel, weight);
                }
            }

            var fileFunctions = new List<(string FnNodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)>();
            var fileTypes = new List<(string TypeNodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)>();

            foreach (var (pf, sha256) in parsedChanged)
            {
                string fileNodeId = $"file:{pf.RelativePath}";
                store.AddNode(fileNodeId, CodeGraphJson.SerializeFileNodeMetadata(pf.RelativePath, pf.Language, pf.LineCount, pf.Imports, sha256));
                newFileNodes[pf.RelativePath] = fileNodeId;

                string stem = Path.GetFileNameWithoutExtension(pf.RelativePath);
                if (stem.Length > 0) AddToList(filesByStem, stem, fileNodeId);

                if (pf.Namespace.Length > 0)
                {
                    string nsNodeId = $"ns:{pf.Namespace}";
                    store.AddNode(nsNodeId, CodeGraphJson.SerializeNamespaceMetadata(pf.Namespace, pf.Language));
                    AddEdgeOnce(nsNodeId, fileNodeId, CodeGraphRelation.Contains);
                    AddEdgeOnce(fileNodeId, nsNodeId, CodeGraphRelation.DefinedIn);
                    AddToList(filesByNs, pf.Namespace, fileNodeId);
                }

                var localTypeIds = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (ParsedTypeSymbol t in pf.Types)
                {
                    string qualName = pf.Namespace.Length > 0 ? $"{pf.Namespace}.{t.Name}" : t.Name;
                    string typeNodeId = $"type:{pf.RelativePath}:{t.Name}:{t.Line}";
                    var symInfo = new CodeSymbolInfo(
                        typeNodeId, t.Kind, t.Name, qualName, pf.Namespace,
                        pf.RelativePath, t.Line, t.EndLine, t.Signature, pf.Language);

                    store.AddNode(typeNodeId, CodeGraphJson.SerializeSymbolMetadata(symInfo));
                    AddEdgeOnce(fileNodeId, typeNodeId, CodeGraphRelation.Defines);
                    AddEdgeOnce(typeNodeId, fileNodeId, CodeGraphRelation.DefinedIn);

                    localTypeIds[t.Name] = typeNodeId;
                    newNodesByKey.TryAdd(MakeExportKey(pf.RelativePath, pf.Namespace, t.Name, t.Kind), typeNodeId);
                    fileTypes.Add((typeNodeId, pf, t));
                    stats.TypesIndexed++;

                    AddToList(typesByName, t.Name, new SymbolCandidate(typeNodeId, pf.RelativePath, pf.Namespace, pf.Language, IsNewFile: true, SourceFileRef: pf));
                }

                foreach (ParsedFunctionSymbol fn in pf.Functions)
                {
                    string ownerPrefix = fn.OwnerType.Length > 0 ? $"{fn.OwnerType}." : string.Empty;
                    string qualName = pf.Namespace.Length > 0
                        ? $"{pf.Namespace}.{ownerPrefix}{fn.Name}"
                        : $"{ownerPrefix}{fn.Name}";
                    string fnNodeId = $"fn:{pf.RelativePath}:{ownerPrefix}{fn.Name}:{fn.Line}";
                    var symInfo = new CodeSymbolInfo(
                        fnNodeId, fn.Kind, fn.Name, qualName, fn.OwnerType,
                        pf.RelativePath, fn.Line, fn.EndLine, fn.Signature, pf.Language);

                    store.AddNode(fnNodeId, CodeGraphJson.SerializeSymbolMetadata(symInfo));
                    AddEdgeOnce(fileNodeId, fnNodeId, CodeGraphRelation.Defines);
                    AddEdgeOnce(fnNodeId, fileNodeId, CodeGraphRelation.DefinedIn);

                    if (fn.OwnerType.Length > 0 && localTypeIds.TryGetValue(fn.OwnerType, out string? ownerNodeId))
                    {
                        AddEdgeOnce(ownerNodeId, fnNodeId, CodeGraphRelation.Contains);
                    }

                    newNodesByKey.TryAdd(MakeExportKey(pf.RelativePath, fn.OwnerType, fn.Name, fn.Kind), fnNodeId);
                    fileFunctions.Add((fnNodeId, pf, fn));
                    stats.FunctionsIndexed++;

                    AddToList(funcsByName, fn.Name, new SymbolCandidate(fnNodeId, pf.RelativePath, fn.OwnerType, pf.Language, IsNewFile: true, SourceFileRef: pf));
                }
            }

            // Link outgoing edges from newly parsed files
            LinkParsedEdges(parsedChanged.Select(static p => p.Parsed), fileTypes, fileFunctions, typesByName, funcsByName, filesByNs, filesByStem, AddEdgeOnce, stats);

            // Re-attach preserved incoming edges from unchanged files onto the rebuilt nodes (matching by key)
            foreach (SavedIncomingEdge edge in savedIncomingEdges)
            {
                string? newTargetId = null;
                if (edge.TargetKind == "file")
                {
                    newFileNodes.TryGetValue(edge.TargetFile, out newTargetId);
                }
                else
                {
                    newNodesByKey.TryGetValue(MakeExportKey(edge.TargetFile, edge.TargetOwner, edge.TargetName, edge.TargetKind), out newTargetId);
                }

                if (newTargetId is null) continue;
                AddEdgeOnce(edge.SourceNodeId, newTargetId, edge.Relation, edge.Weight);
                string? inverse = GetInverseRelation(edge.Relation);
                if (inverse is not null)
                {
                    AddEdgeOnce(newTargetId, edge.SourceNodeId, inverse, edge.Weight);
                }
            }

            if (delta.ManifestChanged && options.IncludeWorkspaceManifest)
            {
                RefreshWorkspaceManifest(fullRoot, store, options, stats);
            }

            if (!string.IsNullOrWhiteSpace(options.SemanticOverlayPath) && File.Exists(options.SemanticOverlayPath))
            {
                stats.SemanticEdgesApplied = CodeGraphSemanticOverlay.ApplyFromFile(store, options.SemanticOverlayPath);
            }

            var finalMeta = new CodeGraphWorkspaceMetadata(
                normalizedRoot,
                delta.PrimaryCommitSha,
                CodeGraphJson.CurrentSchemaVersion,
                DateTime.UtcNow.ToString("O"),
                delta.NewFileHashes,
                delta.CurrentRepoCommitShas,
                delta.CurrentDirtyRelativePaths,
                delta.NewCsprojHashes,
                delta.NewFileStamps,
                delta.NewCsprojStamps);
            store.AddNode(CodeGraphJson.MetaNodeId, CodeGraphJson.SerializeCodeGraphMetadata(finalMeta));

            sw.Stop();
            stats.TotalNodes = store.NodeCount;
            stats.TotalEdges = store.EdgeCount;
            stats.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;
            return stats;
        }

        private static CodeGraphIndexStats IndexDirectoryFull(
            string fullRoot,
            GraphStore store,
            CodeGraphIndexOptions options)
        {
            var sw = Stopwatch.StartNew();
            var stats = new CodeGraphIndexStats();
            var parsedFiles = new List<(ParsedFileSymbols Parsed, string Sha256)>();
            var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fileStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var edgeDedup = new HashSet<(string Source, string Target, string Relation)>();

            void AddEdgeOnce(string src, string dst, string rel, float weight = CodeGraphConfidence.HeuristicWeight)
            {
                if (string.Equals(src, dst, StringComparison.Ordinal)) return;
                if (edgeDedup.Add((src, dst, rel)))
                {
                    store.AddEdge(src, dst, rel, weight);
                }
            }

            StringComparison pathCmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string rootTrimmed = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rootPrefix = rootTrimmed + Path.DirectorySeparatorChar;

            bool IsInsideRoot(string candidatePath)
            {
                string candFull = Path.GetFullPath(candidatePath);
                return string.Equals(candFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), rootTrimmed, pathCmp)
                    || candFull.StartsWith(rootPrefix, pathCmp);
            }

            bool IsEscapingLink(FileSystemInfo info)
            {
                if (info.LinkTarget is null) return false;
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target is null || !IsInsideRoot(target.FullName);
            }

            var pendingDirs = new Stack<string>();
            pendingDirs.Push(fullRoot);

            while (pendingDirs.Count > 0 && parsedFiles.Count < options.MaxFiles)
            {
                string dir = pendingDirs.Pop();
                IEnumerable<string> subDirs;
                try
                {
                    subDirs = Directory.EnumerateDirectories(dir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    stats.FilesSkipped++;
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    string name = Path.GetFileName(subDir);
                    if (CodeGraphDeltaDetector.IsExcludedDirName(name, options.ExcludeDirectories)) continue;

                    var di = new DirectoryInfo(subDir);
                    if (IsEscapingLink(di))
                    {
                        stats.FilesSkipped++;
                        continue;
                    }
                    if (!di.Exists) continue;
                    pendingDirs.Push(subDir);
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    stats.FilesSkipped++;
                    continue;
                }

                foreach (string filePath in files)
                {
                    if (parsedFiles.Count >= options.MaxFiles) break;

                    string ext = Path.GetExtension(filePath);
                    if (options.Extensions is not null && !options.Extensions.Contains(ext))
                        continue;

                    string? lang = CodeLanguageScanner.DetectLanguage(filePath);
                    if (lang is null) continue;

                    var fi = new FileInfo(filePath);
                    if (IsEscapingLink(fi) || !fi.Exists || fi.Length > options.MaxFileBytes)
                    {
                        stats.FilesSkipped++;
                        continue;
                    }

                    byte[] rawBytes;
                    try
                    {
                        rawBytes = File.ReadAllBytes(filePath);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        stats.FilesSkipped++;
                        continue;
                    }

                    string sha256 = CodeGraphDeltaDetector.ComputeBytesSha256(rawBytes);
                    string text = Encoding.UTF8.GetString(rawBytes);
                    if (text.Length > 0 && text[0] == '\uFEFF')
                        text = text[1..];

                    string relPath = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
                    ParsedFileSymbols parsed = CodeLanguageScanner.Scan(relPath, text, lang);
                    parsedFiles.Add((parsed, sha256));
                    fileHashes[relPath] = sha256;
                    fileStamps[relPath] = CodeGraphDeltaDetector.FormatFileStamp(fi);
                    stats.FilesIndexed++;
                    stats.LanguageCounts[lang] = stats.LanguageCounts.GetValueOrDefault(lang, 0) + 1;
                }
            }

            // Pass 1: Register file, namespace, type, and function nodes + structural edges
            var typesByName = new Dictionary<string, List<SymbolCandidate>>(StringComparer.Ordinal);
            var funcsByName = new Dictionary<string, List<SymbolCandidate>>(StringComparer.Ordinal);
            var filesByNs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var filesByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var fileFunctions = new List<(string FnNodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)>();
            var fileTypes = new List<(string TypeNodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)>();

            foreach (var (pf, sha256) in parsedFiles)
            {
                string fileNodeId = $"file:{pf.RelativePath}";
                store.AddNode(fileNodeId, CodeGraphJson.SerializeFileNodeMetadata(pf.RelativePath, pf.Language, pf.LineCount, pf.Imports, sha256));

                string stem = Path.GetFileNameWithoutExtension(pf.RelativePath);
                AddToList(filesByStem, stem, fileNodeId);

                if (pf.Namespace.Length > 0)
                {
                    string nsNodeId = $"ns:{pf.Namespace}";
                    store.AddNode(nsNodeId, CodeGraphJson.SerializeNamespaceMetadata(pf.Namespace, pf.Language));
                    AddEdgeOnce(nsNodeId, fileNodeId, CodeGraphRelation.Contains);
                    AddEdgeOnce(fileNodeId, nsNodeId, CodeGraphRelation.DefinedIn);
                    AddToList(filesByNs, pf.Namespace, fileNodeId);
                }

                var localTypeIds = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (ParsedTypeSymbol t in pf.Types)
                {
                    string qualName = pf.Namespace.Length > 0 ? $"{pf.Namespace}.{t.Name}" : t.Name;
                    string typeNodeId = $"type:{pf.RelativePath}:{t.Name}:{t.Line}";
                    var symInfo = new CodeSymbolInfo(
                        typeNodeId, t.Kind, t.Name, qualName, pf.Namespace,
                        pf.RelativePath, t.Line, t.EndLine, t.Signature, pf.Language);

                    store.AddNode(typeNodeId, CodeGraphJson.SerializeSymbolMetadata(symInfo));
                    AddEdgeOnce(fileNodeId, typeNodeId, CodeGraphRelation.Defines);
                    AddEdgeOnce(typeNodeId, fileNodeId, CodeGraphRelation.DefinedIn);

                    localTypeIds[t.Name] = typeNodeId;
                    fileTypes.Add((typeNodeId, pf, t));
                    stats.TypesIndexed++;

                    AddToList(typesByName, t.Name, new SymbolCandidate(typeNodeId, pf.RelativePath, pf.Namespace, pf.Language, IsNewFile: true, SourceFileRef: pf));
                }

                foreach (ParsedFunctionSymbol fn in pf.Functions)
                {
                    string ownerPrefix = fn.OwnerType.Length > 0 ? $"{fn.OwnerType}." : string.Empty;
                    string qualName = pf.Namespace.Length > 0
                        ? $"{pf.Namespace}.{ownerPrefix}{fn.Name}"
                        : $"{ownerPrefix}{fn.Name}";
                    string fnNodeId = $"fn:{pf.RelativePath}:{ownerPrefix}{fn.Name}:{fn.Line}";
                    var symInfo = new CodeSymbolInfo(
                        fnNodeId, fn.Kind, fn.Name, qualName, fn.OwnerType,
                        pf.RelativePath, fn.Line, fn.EndLine, fn.Signature, pf.Language);

                    store.AddNode(fnNodeId, CodeGraphJson.SerializeSymbolMetadata(symInfo));
                    AddEdgeOnce(fileNodeId, fnNodeId, CodeGraphRelation.Defines);
                    AddEdgeOnce(fnNodeId, fileNodeId, CodeGraphRelation.DefinedIn);

                    if (fn.OwnerType.Length > 0 && localTypeIds.TryGetValue(fn.OwnerType, out string? ownerNodeId))
                    {
                        AddEdgeOnce(ownerNodeId, fnNodeId, CodeGraphRelation.Contains);
                    }

                    fileFunctions.Add((fnNodeId, pf, fn));
                    stats.FunctionsIndexed++;

                    AddToList(funcsByName, fn.Name, new SymbolCandidate(fnNodeId, pf.RelativePath, fn.OwnerType, pf.Language, IsNewFile: true, SourceFileRef: pf));
                }
            }

            // Pass 2: Import, Inheritance, Call, and Type-Reference edges
            LinkParsedEdges(parsedFiles.Select(static p => p.Parsed), fileTypes, fileFunctions, typesByName, funcsByName, filesByNs, filesByStem, AddEdgeOnce, stats);

            // Pass 3: Cross-repo workspace manifest (.csproj ProjectReference / PackageReference)
            if (options.IncludeWorkspaceManifest)
            {
                string manifestRoot = !string.IsNullOrWhiteSpace(options.WorkspaceRootOverride)
                    ? Path.GetFullPath(options.WorkspaceRootOverride)
                    : fullRoot;
                if (Directory.Exists(manifestRoot))
                {
                    WorkspaceManifestStats wsStats = WorkspaceManifestScanner.ScanWorkspace(
                        manifestRoot, store, options.ExcludeDirectories, options.IncludeExternalPackages);
                    stats.ReposScanned = wsStats.ReposScanned;
                    stats.RepoDependencyEdges = wsStats.RepoDependencyEdges;
                    stats.AssemblyReferenceEdges = wsStats.AssemblyReferenceEdges;
                }
            }

            // Pass 4: Optional Roslyn semantic override overlay
            if (!string.IsNullOrWhiteSpace(options.SemanticOverlayPath) && File.Exists(options.SemanticOverlayPath))
            {
                stats.SemanticEdgesApplied = CodeGraphSemanticOverlay.ApplyFromFile(store, options.SemanticOverlayPath);
            }

            // Persist delta-indexing metadata inside GraphStore (0 git.exe spawns in normal case)
            List<string> gitRoots = CodeGraphDeltaDetector.DiscoverGitRoots(fullRoot, options.ExcludeDirectories);
            Dictionary<string, string> repoShas = CodeGraphDeltaDetector.CollectRepoCommitShas(fullRoot, gitRoots, out string primarySha);
            var (csprojHashes, csprojStamps) = CodeGraphDeltaDetector.CollectCsprojHashesAndStamps(fullRoot, options.ExcludeDirectories);
            stats.LastCommitSha = primarySha;

            var meta = new CodeGraphWorkspaceMetadata(
                CodeGraphDeltaDetector.NormalizeRootPath(fullRoot),
                primarySha,
                CodeGraphJson.CurrentSchemaVersion,
                DateTime.UtcNow.ToString("O"),
                fileHashes,
                repoShas,
                DirtyRelativePaths: [],
                csprojHashes,
                fileStamps,
                csprojStamps);
            store.AddNode(CodeGraphJson.MetaNodeId, CodeGraphJson.SerializeCodeGraphMetadata(meta));

            sw.Stop();
            stats.TotalNodes = store.NodeCount;
            stats.TotalEdges = store.EdgeCount;
            stats.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;
            return stats;
        }

        private sealed record SymbolCandidate(
            string NodeId,
            string FilePath,
            string OwnerOrNamespace,
            string Language,
            bool IsNewFile,
            ParsedFileSymbols? SourceFileRef);

        private sealed record SavedIncomingEdge(
            string SourceNodeId,
            string SourceFile,
            string Relation,
            float Weight,
            string TargetFile,
            string TargetOwner,
            string TargetName,
            string TargetKind);

        private static void LinkParsedEdges(
            IEnumerable<ParsedFileSymbols> parsedFiles,
            List<(string TypeNodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)> fileTypes,
            List<(string FnNodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)> fileFunctions,
            Dictionary<string, List<SymbolCandidate>> typesByName,
            Dictionary<string, List<SymbolCandidate>> funcsByName,
            Dictionary<string, List<string>> filesByNs,
            Dictionary<string, List<string>> filesByStem,
            Action<string, string, string, float> addEdgeOnce,
            CodeGraphIndexStats stats)
        {
            foreach (ParsedFileSymbols pf in parsedFiles)
            {
                string srcFileId = $"file:{pf.RelativePath}";
                foreach (string imp in pf.Imports)
                {
                    if (filesByNs.TryGetValue(imp, out var nsFiles))
                    {
                        foreach (string targetFileId in nsFiles)
                        {
                            if (!string.Equals(srcFileId, targetFileId, StringComparison.Ordinal))
                            {
                                addEdgeOnce(srcFileId, targetFileId, CodeGraphRelation.Imports, CodeGraphConfidence.HeuristicWeight);
                                addEdgeOnce(targetFileId, srcFileId, CodeGraphRelation.ImportedBy, CodeGraphConfidence.HeuristicWeight);
                                stats.ImportEdges++;
                            }
                        }
                        continue;
                    }

                    string normImp = imp.Replace('\\', '/').Trim();
                    string impStem = Path.GetFileNameWithoutExtension(normImp.Replace("::", "/").Replace(".", "/"));
                    if (impStem.Length > 0 && filesByStem.TryGetValue(impStem, out var stemFiles) && stemFiles.Count <= 5)
                    {
                        foreach (string targetFileId in stemFiles)
                        {
                            if (!string.Equals(srcFileId, targetFileId, StringComparison.Ordinal))
                            {
                                addEdgeOnce(srcFileId, targetFileId, CodeGraphRelation.Imports, CodeGraphConfidence.HeuristicWeight);
                                addEdgeOnce(targetFileId, srcFileId, CodeGraphRelation.ImportedBy, CodeGraphConfidence.HeuristicWeight);
                                stats.ImportEdges++;
                            }
                        }
                    }
                }
            }

            foreach (var (typeNodeId, pf, t) in fileTypes)
            {
                foreach (string baseName in t.BaseTypes)
                {
                    if (!typesByName.TryGetValue(baseName, out var candidates)) continue;
                    var ranked = RankTypeCandidates(candidates, pf);
                    foreach (var target in ranked.Take(2))
                    {
                        if (!string.Equals(typeNodeId, target.NodeId, StringComparison.Ordinal))
                        {
                            addEdgeOnce(typeNodeId, target.NodeId, CodeGraphRelation.Inherits, CodeGraphConfidence.HeuristicWeight);
                            addEdgeOnce(target.NodeId, typeNodeId, CodeGraphRelation.InheritedBy, CodeGraphConfidence.HeuristicWeight);
                            stats.InheritanceEdges++;
                        }
                    }
                }
            }

            foreach (var (fnNodeId, pf, fn) in fileFunctions)
            {
                foreach (string called in fn.CalledIdentifiers)
                {
                    if (!funcsByName.TryGetValue(called, out var candidates)) continue;

                    var targets = ResolveCallTargets(candidates, pf, fn.OwnerType);
                    foreach (var target in targets)
                    {
                        if (!string.Equals(fnNodeId, target.NodeId, StringComparison.Ordinal))
                        {
                            addEdgeOnce(fnNodeId, target.NodeId, CodeGraphRelation.Calls, CodeGraphConfidence.HeuristicWeight);
                            addEdgeOnce(target.NodeId, fnNodeId, CodeGraphRelation.CalledBy, CodeGraphConfidence.HeuristicWeight);
                            stats.CallEdges++;
                        }
                    }
                }

                foreach (string typeName in fn.ReferencedTypes)
                {
                    if (string.Equals(typeName, fn.OwnerType, StringComparison.Ordinal)) continue;
                    if (!typesByName.TryGetValue(typeName, out var candidates)) continue;
                    var ranked = RankTypeCandidates(candidates, pf);
                    foreach (var target in ranked.Take(2))
                    {
                        if (!string.Equals(fnNodeId, target.NodeId, StringComparison.Ordinal))
                        {
                            addEdgeOnce(fnNodeId, target.NodeId, CodeGraphRelation.References, CodeGraphConfidence.HeuristicWeight);
                            addEdgeOnce(target.NodeId, fnNodeId, CodeGraphRelation.ReferencedBy, CodeGraphConfidence.HeuristicWeight);
                            stats.ReferenceEdges++;
                        }
                    }
                }
            }
        }

        private static IEnumerable<SymbolCandidate> RankTypeCandidates(
            List<SymbolCandidate> candidates,
            ParsedFileSymbols sourceFile)
        {
            if (candidates.Count == 1) return candidates;
            return candidates.OrderByDescending(c =>
            {
                if (ReferenceEquals(c.SourceFileRef, sourceFile) || string.Equals(c.FilePath, sourceFile.RelativePath, StringComparison.OrdinalIgnoreCase)) return 100;
                string targetNs = c.SourceFileRef?.Namespace ?? c.OwnerOrNamespace;
                if (sourceFile.Namespace.Length > 0 && string.Equals(targetNs, sourceFile.Namespace, StringComparison.Ordinal)) return 80;
                if (targetNs.Length > 0 && sourceFile.Imports.Contains(targetNs)) return 60;
                if (string.Equals(c.Language, sourceFile.Language, StringComparison.Ordinal)) return 20;
                return 0;
            });
        }

        private static List<SymbolCandidate> ResolveCallTargets(
            List<SymbolCandidate> candidates,
            ParsedFileSymbols sourceFile,
            string ownerType)
        {
            var sameOwner = candidates
                .Where(c => string.Equals(c.FilePath, sourceFile.RelativePath, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(c.OwnerOrNamespace, ownerType, StringComparison.Ordinal))
                .ToList();
            if (sameOwner.Count > 0) return sameOwner.Take(2).ToList();

            var sameFile = candidates
                .Where(c => string.Equals(c.FilePath, sourceFile.RelativePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (sameFile.Count > 0) return sameFile.Take(2).ToList();

            if (candidates.Count > MaxAmbiguousBareCallFanout)
                return [];

            return candidates
                .OrderByDescending(c =>
                {
                    string targetNs = c.SourceFileRef?.Namespace ?? string.Empty;
                    if (sourceFile.Namespace.Length > 0 && string.Equals(targetNs, sourceFile.Namespace, StringComparison.Ordinal)) return 80;
                    if (targetNs.Length > 0 && sourceFile.Imports.Contains(targetNs)) return 60;
                    if (string.Equals(c.Language, sourceFile.Language, StringComparison.Ordinal)) return 20;
                    return 0;
                })
                .Take(MaxFallbackCallTargets)
                .ToList();
        }

        private static string MakeExportKey(string filePath, string owner, string name, string kind) =>
            $"{filePath}|{owner}|{name}|{kind}";

        private static string? GetInverseRelation(string rel) => rel switch
        {
            CodeGraphRelation.Calls => CodeGraphRelation.CalledBy,
            CodeGraphRelation.References => CodeGraphRelation.ReferencedBy,
            CodeGraphRelation.Inherits => CodeGraphRelation.InheritedBy,
            CodeGraphRelation.Imports => CodeGraphRelation.ImportedBy,
            _ => null,
        };

        private static void RefreshWorkspaceManifest(
            string fullRoot,
            GraphStore store,
            CodeGraphIndexOptions options,
            CodeGraphIndexStats stats)
        {
            string manifestRoot = !string.IsNullOrWhiteSpace(options.WorkspaceRootOverride)
                ? Path.GetFullPath(options.WorkspaceRootOverride)
                : fullRoot;
            if (!Directory.Exists(manifestRoot)) return;

            var staleManifestNodes = new List<string>();
            store.EnterReadLock();
            try
            {
                for (int id = 1; id <= store._nodeCount; id++)
                {
                    if (!store._internalToExternalId.TryGetValue(id, out string? nodeId)) continue;
                    if (nodeId.StartsWith("repo:", StringComparison.Ordinal) ||
                        nodeId.StartsWith("asm:", StringComparison.Ordinal) ||
                        nodeId.StartsWith("pkg:", StringComparison.Ordinal))
                    {
                        staleManifestNodes.Add(nodeId);
                    }
                }
            }
            finally
            {
                store.ExitReadLock();
            }

            if (staleManifestNodes.Count > 0)
            {
                store.RemoveNodes(staleManifestNodes, compactIfSparse: false);
            }

            WorkspaceManifestStats wsStats = WorkspaceManifestScanner.ScanWorkspace(
                manifestRoot, store, options.ExcludeDirectories, options.IncludeExternalPackages);
            stats.ReposScanned = wsStats.ReposScanned;
            stats.RepoDependencyEdges = wsStats.RepoDependencyEdges;
            stats.AssemblyReferenceEdges = wsStats.AssemblyReferenceEdges;
        }

        private static void AddToList<T>(Dictionary<string, List<T>> dict, string key, T value)
        {
            if (!dict.TryGetValue(key, out var list))
            {
                list = [];
                dict[key] = list;
            }
            list.Add(value);
        }
    }
}
