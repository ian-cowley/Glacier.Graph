using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using Glacier.Graph.Storage;

namespace Glacier.Graph.CodeGraph
{
    /// <summary>
    /// Summary telemetry returned by <see cref="WorkspaceManifestScanner.ScanWorkspace"/>.
    /// </summary>
    public sealed record WorkspaceManifestStats(
        int ReposScanned,
        int AssembliesIndexed,
        int RepoDependencyEdges,
        int AssemblyReferenceEdges);

    /// <summary>
    /// Pure-managed, Native AOT-safe MSBuild <c>.csproj</c> manifest scanner that emits
    /// <c>repo</c> and <c>assembly</c> nodes plus <see cref="CodeGraphRelation.DependsOnRepo"/>
    /// and <see cref="CodeGraphRelation.ReferencesAssembly"/> edges across multi-repo workspaces.
    /// </summary>
    public static class WorkspaceManifestScanner
    {
        private sealed record ParsedProject(
            string FullPath,
            string RelativePath,
            string RepoName,
            string AssemblyName,
            string PackageId,
            List<string> ProjectReferences,
            List<string> PackageReferences);

        /// <summary>
        /// Scans <paramref name="workspaceRoot"/> for <c>.csproj</c> files and inserts repo/assembly
        /// dependency nodes and edges into <paramref name="store"/>.
        /// </summary>
        public static WorkspaceManifestStats ScanWorkspace(
            string workspaceRoot,
            GraphStore store,
            HashSet<string>? excludeDirectories = null,
            bool includeExternalPackages = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
            ArgumentNullException.ThrowIfNull(store);

            string fullRoot = Path.GetFullPath(workspaceRoot);
            if (!Directory.Exists(fullRoot))
            {
                throw new DirectoryNotFoundException($"Workspace directory not found: '{fullRoot}'.");
            }

            excludeDirectories ??= CodeGraphIndexOptions.DefaultExcludedDirectories;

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

            var csprojFiles = new List<string>();
            var pendingDirs = new Stack<string>();
            pendingDirs.Push(fullRoot);

            while (pendingDirs.Count > 0)
            {
                string dir = pendingDirs.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

                foreach (string subDir in subDirs)
                {
                    string name = Path.GetFileName(subDir);
                    if (excludeDirectories.Contains(name)) continue;
                    if (name.StartsWith(".wt-", StringComparison.OrdinalIgnoreCase)) continue;
                    var di = new DirectoryInfo(subDir);
                    if (IsEscapingLink(di) || !di.Exists) continue;
                    pendingDirs.Push(subDir);
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.csproj"); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

                foreach (string f in files)
                {
                    var fi = new FileInfo(f);
                    if (IsEscapingLink(fi) || !fi.Exists) continue;
                    csprojFiles.Add(fi.FullName);
                }
            }

            if (csprojFiles.Count == 0)
            {
                return new WorkspaceManifestStats(0, 0, 0, 0);
            }

            var projects = new List<ParsedProject>(csprojFiles.Count);
            var byFullPath = new Dictionary<string, ParsedProject>(StringComparer.OrdinalIgnoreCase);
            var byAssemblyName = new Dictionary<string, ParsedProject>(StringComparer.OrdinalIgnoreCase);
            var byPackageId = new Dictionary<string, ParsedProject>(StringComparer.OrdinalIgnoreCase);
            var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string csprojPath in csprojFiles)
            {
                ParsedProject? proj = ParseCsproj(fullRoot, csprojPath);
                if (proj is null) continue;
                projects.Add(proj);
                byFullPath[proj.FullPath] = proj;
                byAssemblyName.TryAdd(proj.AssemblyName, proj);
                if (proj.PackageId.Length > 0)
                {
                    byPackageId.TryAdd(proj.PackageId, proj);
                }
                repos.Add(proj.RepoName);
            }

            var edgeDedup = new HashSet<(string Source, string Target, string Relation)>();
            int repoEdges = 0;
            int asmEdges = 0;

            void AddEdgeOnce(string src, string dst, string rel, float weight = CodeGraphConfidence.SemanticWeight)
            {
                if (string.Equals(src, dst, StringComparison.Ordinal)) return;
                if (edgeDedup.Add((src, dst, rel)))
                {
                    store.AddEdge(src, dst, rel, weight);
                }
            }

            foreach (string repoName in repos)
            {
                string repoNodeId = $"repo:{repoName}";
                var repoSym = new CodeSymbolInfo(
                    repoNodeId, "repo", repoName, repoName, string.Empty,
                    repoName, 0, 0, string.Empty, "msbuild");
                store.AddNode(repoNodeId, CodeGraphJson.SerializeSymbolMetadata(repoSym));
            }

            foreach (ParsedProject proj in projects)
            {
                string repoNodeId = $"repo:{proj.RepoName}";
                string asmNodeId = $"asm:{proj.AssemblyName}";
                var asmSym = new CodeSymbolInfo(
                    asmNodeId, "assembly", proj.AssemblyName, proj.AssemblyName, proj.RepoName,
                    proj.RelativePath, 0, 0, string.Empty, "msbuild");
                store.AddNode(asmNodeId, CodeGraphJson.SerializeSymbolMetadata(asmSym));
                AddEdgeOnce(repoNodeId, asmNodeId, CodeGraphRelation.Contains);
                AddEdgeOnce(asmNodeId, repoNodeId, CodeGraphRelation.DefinedIn);
            }

            foreach (ParsedProject proj in projects)
            {
                string srcRepoNode = $"repo:{proj.RepoName}";
                string srcAsmNode = $"asm:{proj.AssemblyName}";
                string projDir = Path.GetDirectoryName(proj.FullPath) ?? fullRoot;

                foreach (string rawRef in proj.ProjectReferences)
                {
                    string normalized = rawRef
                        .Replace("$(MSBuildThisFileDirectory)", projDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        .Replace('\\', Path.DirectorySeparatorChar)
                        .Replace('/', Path.DirectorySeparatorChar);

                    // Skip unresolved MSBuild property macros we can't safely evaluate statically
                    if (normalized.Contains("$(", StringComparison.Ordinal)) continue;

                    string resolved;
                    try
                    {
                        resolved = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(projDir, normalized));
                    }
                    catch
                    {
                        continue;
                    }

                    if (!byFullPath.TryGetValue(resolved, out ParsedProject? target))
                    {
                        // Still emit an assembly edge by filename if inside workspace
                        string targetName = Path.GetFileNameWithoutExtension(resolved);
                        if (targetName.Length == 0 || !byAssemblyName.TryGetValue(targetName, out target))
                            continue;
                    }

                    string dstAsmNode = $"asm:{target.AssemblyName}";
                    if (edgeDedup.Add((srcAsmNode, dstAsmNode, CodeGraphRelation.ReferencesAssembly)))
                    {
                        store.AddEdge(srcAsmNode, dstAsmNode, CodeGraphRelation.ReferencesAssembly, CodeGraphConfidence.SemanticWeight);
                        asmEdges++;
                    }
                    if (edgeDedup.Add((dstAsmNode, srcAsmNode, CodeGraphRelation.ReferencedByAssembly)))
                    {
                        store.AddEdge(dstAsmNode, srcAsmNode, CodeGraphRelation.ReferencedByAssembly, CodeGraphConfidence.SemanticWeight);
                    }

                    if (!string.Equals(proj.RepoName, target.RepoName, StringComparison.OrdinalIgnoreCase))
                    {
                        string dstRepoNode = $"repo:{target.RepoName}";
                        if (edgeDedup.Add((srcRepoNode, dstRepoNode, CodeGraphRelation.DependsOnRepo)))
                        {
                            store.AddEdge(srcRepoNode, dstRepoNode, CodeGraphRelation.DependsOnRepo, CodeGraphConfidence.SemanticWeight);
                            repoEdges++;
                        }
                        if (edgeDedup.Add((dstRepoNode, srcRepoNode, CodeGraphRelation.DependedOnByRepo)))
                        {
                            store.AddEdge(dstRepoNode, srcRepoNode, CodeGraphRelation.DependedOnByRepo, CodeGraphConfidence.SemanticWeight);
                        }
                    }
                }

                foreach (string pkgId in proj.PackageReferences)
                {
                    if (string.IsNullOrWhiteSpace(pkgId)) continue;

                    if (byPackageId.TryGetValue(pkgId, out ParsedProject? target) ||
                        byAssemblyName.TryGetValue(pkgId, out target))
                    {
                        string dstAsmNode = $"asm:{target.AssemblyName}";
                        if (edgeDedup.Add((srcAsmNode, dstAsmNode, CodeGraphRelation.ReferencesAssembly)))
                        {
                            store.AddEdge(srcAsmNode, dstAsmNode, CodeGraphRelation.ReferencesAssembly, CodeGraphConfidence.SemanticWeight);
                            asmEdges++;
                        }
                        if (edgeDedup.Add((dstAsmNode, srcAsmNode, CodeGraphRelation.ReferencedByAssembly)))
                        {
                            store.AddEdge(dstAsmNode, srcAsmNode, CodeGraphRelation.ReferencedByAssembly, CodeGraphConfidence.SemanticWeight);
                        }

                        if (!string.Equals(proj.RepoName, target.RepoName, StringComparison.OrdinalIgnoreCase))
                        {
                            string dstRepoNode = $"repo:{target.RepoName}";
                            if (edgeDedup.Add((srcRepoNode, dstRepoNode, CodeGraphRelation.DependsOnRepo)))
                            {
                                store.AddEdge(srcRepoNode, dstRepoNode, CodeGraphRelation.DependsOnRepo, CodeGraphConfidence.SemanticWeight);
                                repoEdges++;
                            }
                            if (edgeDedup.Add((dstRepoNode, srcRepoNode, CodeGraphRelation.DependedOnByRepo)))
                            {
                                store.AddEdge(dstRepoNode, srcRepoNode, CodeGraphRelation.DependedOnByRepo, CodeGraphConfidence.SemanticWeight);
                            }
                        }
                    }
                    else if (includeExternalPackages)
                    {
                        string pkgNodeId = $"pkg:{pkgId}";
                        var pkgSym = new CodeSymbolInfo(
                            pkgNodeId, "package", pkgId, pkgId, string.Empty,
                            string.Empty, 0, 0, string.Empty, "nuget");
                        store.AddNode(pkgNodeId, CodeGraphJson.SerializeSymbolMetadata(pkgSym));
                        if (edgeDedup.Add((srcAsmNode, pkgNodeId, CodeGraphRelation.ReferencesAssembly)))
                        {
                            store.AddEdge(srcAsmNode, pkgNodeId, CodeGraphRelation.ReferencesAssembly, CodeGraphConfidence.SemanticWeight);
                            asmEdges++;
                        }
                        if (edgeDedup.Add((pkgNodeId, srcAsmNode, CodeGraphRelation.ReferencedByAssembly)))
                        {
                            store.AddEdge(pkgNodeId, srcAsmNode, CodeGraphRelation.ReferencedByAssembly, CodeGraphConfidence.SemanticWeight);
                        }
                    }
                }
            }

            return new WorkspaceManifestStats(repos.Count, projects.Count, repoEdges, asmEdges);
        }

        private static ParsedProject? ParseCsproj(string fullRoot, string csprojPath)
        {
            string relPath = Path.GetRelativePath(fullRoot, csprojPath).Replace('\\', '/');
            int firstSlash = relPath.IndexOf('/');
            string repoName = firstSlash > 0
                ? relPath[..firstSlash]
                : Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            string defaultName = Path.GetFileNameWithoutExtension(csprojPath);
            string assemblyName = string.Empty;
            string packageId = string.Empty;
            var projectRefs = new List<string>();
            var packageRefs = new List<string>();

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };

            try
            {
                using var reader = XmlReader.Create(csprojPath, settings);
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;

                    switch (reader.LocalName)
                    {
                        case "AssemblyName":
                            if (assemblyName.Length == 0)
                            {
                                string val = reader.ReadElementContentAsString().Trim();
                                if (val.Length > 0 && !val.Contains("$(", StringComparison.Ordinal))
                                    assemblyName = val;
                            }
                            break;

                        case "PackageId":
                            if (packageId.Length == 0)
                            {
                                string val = reader.ReadElementContentAsString().Trim();
                                if (val.Length > 0 && !val.Contains("$(", StringComparison.Ordinal))
                                    packageId = val;
                            }
                            break;

                        case "ProjectReference":
                        {
                            string? inc = reader.GetAttribute("Include");
                            if (!string.IsNullOrWhiteSpace(inc))
                                projectRefs.Add(inc.Trim());
                            break;
                        }

                        case "PackageReference":
                        {
                            string? inc = reader.GetAttribute("Include");
                            if (!string.IsNullOrWhiteSpace(inc))
                                packageRefs.Add(inc.Trim());
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (assemblyName.Length == 0) assemblyName = defaultName;
            return new ParsedProject(csprojPath, relPath, repoName, assemblyName, packageId, projectRefs, packageRefs);
        }
    }
}
