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
    /// Indexes a local multi-language repository into a <see cref="GraphStore"/> as a
    /// queryable code graph of files, namespaces, types, functions, imports, inheritance,
    /// call edges, and type references — zero cloud services, zero external AST runtimes.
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

            var sw = Stopwatch.StartNew();
            var stats = new CodeGraphIndexStats();
            var parsedFiles = new List<ParsedFileSymbols>();
            var edgeDedup = new HashSet<(string Source, string Target, string Relation)>();

            void AddEdgeOnce(string src, string dst, string rel)
            {
                if (string.Equals(src, dst, StringComparison.Ordinal)) return;
                if (edgeDedup.Add((src, dst, rel)))
                {
                    store.AddEdge(src, dst, rel);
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

            // Collect files iteratively to avoid symlink recursion loops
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
                    if (options.ExcludeDirectories.Contains(name)) continue;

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

                    string text;
                    try
                    {
                        text = File.ReadAllText(filePath, Encoding.UTF8);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        stats.FilesSkipped++;
                        continue;
                    }

                    string relPath = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
                    ParsedFileSymbols parsed = CodeLanguageScanner.Scan(relPath, text, lang);
                    parsedFiles.Add(parsed);
                    stats.FilesIndexed++;
                    stats.LanguageCounts[lang] = stats.LanguageCounts.GetValueOrDefault(lang, 0) + 1;
                }
            }

            // Pass 1: Register file, namespace, type, and function nodes + structural edges
            var typesByName = new Dictionary<string, List<(string NodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)>>(StringComparer.Ordinal);
            var funcsByName = new Dictionary<string, List<(string NodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)>>(StringComparer.Ordinal);
            var filesByNs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var filesByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var fileFunctions = new List<(string FnNodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)>();
            var fileTypes = new List<(string TypeNodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)>();

            foreach (ParsedFileSymbols pf in parsedFiles)
            {
                string fileNodeId = $"file:{pf.RelativePath}";
                store.AddNode(fileNodeId, CodeGraphJson.SerializeFileNodeMetadata(pf.RelativePath, pf.Language, pf.LineCount, pf.Imports));

                string stem = Path.GetFileNameWithoutExtension(pf.RelativePath);
                if (!filesByStem.TryGetValue(stem, out var stemList))
                {
                    stemList = [];
                    filesByStem[stem] = stemList;
                }
                stemList.Add(fileNodeId);

                if (pf.Namespace.Length > 0)
                {
                    string nsNodeId = $"ns:{pf.Namespace}";
                    store.AddNode(nsNodeId, CodeGraphJson.SerializeNamespaceMetadata(pf.Namespace, pf.Language));
                    AddEdgeOnce(nsNodeId, fileNodeId, CodeGraphRelation.Contains);
                    AddEdgeOnce(fileNodeId, nsNodeId, CodeGraphRelation.DefinedIn);

                    if (!filesByNs.TryGetValue(pf.Namespace, out var nsList))
                    {
                        nsList = [];
                        filesByNs[pf.Namespace] = nsList;
                    }
                    nsList.Add(fileNodeId);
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

                    if (!typesByName.TryGetValue(t.Name, out var list))
                    {
                        list = [];
                        typesByName[t.Name] = list;
                    }
                    list.Add((typeNodeId, pf, t));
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

                    if (!funcsByName.TryGetValue(fn.Name, out var list))
                    {
                        list = [];
                        funcsByName[fn.Name] = list;
                    }
                    list.Add((fnNodeId, pf, fn));
                }
            }

            // Pass 2a: Import edges between files
            foreach (ParsedFileSymbols pf in parsedFiles)
            {
                string srcFileId = $"file:{pf.RelativePath}";
                foreach (string imp in pf.Imports)
                {
                    // Exact namespace match (C#, C++)
                    if (filesByNs.TryGetValue(imp, out var nsFiles))
                    {
                        foreach (string targetFileId in nsFiles)
                        {
                            if (!string.Equals(srcFileId, targetFileId, StringComparison.Ordinal))
                            {
                                AddEdgeOnce(srcFileId, targetFileId, CodeGraphRelation.Imports);
                                AddEdgeOnce(targetFileId, srcFileId, CodeGraphRelation.ImportedBy);
                                stats.ImportEdges++;
                            }
                        }
                        continue;
                    }

                    // Header / relative path / module stem match (Python, JS/TS, C/C++, Rust)
                    string normImp = imp.Replace('\\', '/').Trim();
                    string impStem = Path.GetFileNameWithoutExtension(normImp.Replace("::", "/").Replace(".", "/"));
                    if (impStem.Length > 0 && filesByStem.TryGetValue(impStem, out var stemFiles) && stemFiles.Count <= 5)
                    {
                        foreach (string targetFileId in stemFiles)
                        {
                            if (!string.Equals(srcFileId, targetFileId, StringComparison.Ordinal))
                            {
                                AddEdgeOnce(srcFileId, targetFileId, CodeGraphRelation.Imports);
                                AddEdgeOnce(targetFileId, srcFileId, CodeGraphRelation.ImportedBy);
                                stats.ImportEdges++;
                            }
                        }
                    }
                }
            }

            // Pass 2b: Inheritance edges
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
                            AddEdgeOnce(typeNodeId, target.NodeId, CodeGraphRelation.Inherits);
                            AddEdgeOnce(target.NodeId, typeNodeId, CodeGraphRelation.InheritedBy);
                            stats.InheritanceEdges++;
                        }
                    }
                }
            }

            // Pass 2c: Call & type-reference edges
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
                            AddEdgeOnce(fnNodeId, target.NodeId, CodeGraphRelation.Calls);
                            AddEdgeOnce(target.NodeId, fnNodeId, CodeGraphRelation.CalledBy);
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
                            AddEdgeOnce(fnNodeId, target.NodeId, CodeGraphRelation.References);
                            AddEdgeOnce(target.NodeId, fnNodeId, CodeGraphRelation.ReferencedBy);
                            stats.ReferenceEdges++;
                        }
                    }
                }
            }

            sw.Stop();
            stats.TotalNodes = store.NodeCount;
            stats.TotalEdges = store.EdgeCount;
            stats.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;
            return stats;
        }

        private static IEnumerable<(string NodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)> RankTypeCandidates(
            List<(string NodeId, ParsedFileSymbols File, ParsedTypeSymbol Type)> candidates,
            ParsedFileSymbols sourceFile)
        {
            if (candidates.Count == 1) return candidates;
            return candidates.OrderByDescending(c =>
            {
                if (ReferenceEquals(c.File, sourceFile)) return 100;
                if (sourceFile.Namespace.Length > 0 && string.Equals(c.File.Namespace, sourceFile.Namespace, StringComparison.Ordinal)) return 80;
                if (c.File.Namespace.Length > 0 && sourceFile.Imports.Contains(c.File.Namespace)) return 60;
                if (string.Equals(c.File.Language, sourceFile.Language, StringComparison.Ordinal)) return 20;
                return 0;
            });
        }

        private static List<(string NodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)> ResolveCallTargets(
            List<(string NodeId, ParsedFileSymbols File, ParsedFunctionSymbol Func)> candidates,
            ParsedFileSymbols sourceFile,
            string ownerType)
        {
            // Prefer exact same-owner + same-file match first
            var sameOwner = candidates
                .Where(c => ReferenceEquals(c.File, sourceFile) && string.Equals(c.Func.OwnerType, ownerType, StringComparison.Ordinal))
                .ToList();
            if (sameOwner.Count > 0) return sameOwner.Take(2).ToList();

            // Prefer same-file definitions
            var sameFile = candidates.Where(c => ReferenceEquals(c.File, sourceFile)).ToList();
            if (sameFile.Count > 0) return sameFile.Take(2).ToList();

            // Skip wildly ambiguous bare names (e.g., ToString/Dispose/Run across 16+ unrelated types)
            if (candidates.Count > MaxAmbiguousBareCallFanout)
                return [];

            return candidates
                .OrderByDescending(c =>
                {
                    if (sourceFile.Namespace.Length > 0 && string.Equals(c.File.Namespace, sourceFile.Namespace, StringComparison.Ordinal)) return 80;
                    if (c.File.Namespace.Length > 0 && sourceFile.Imports.Contains(c.File.Namespace)) return 60;
                    if (string.Equals(c.File.Language, sourceFile.Language, StringComparison.Ordinal)) return 20;
                    return 0;
                })
                .Take(MaxFallbackCallTargets)
                .ToList();
        }
    }
}
