using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Glacier.Graph.CodeGraph
{
    internal sealed record DeltaDetectionResult(
        List<string> ChangedOrAddedRelativePaths,
        List<string> DeletedRelativePaths,
        int UnchangedCount,
        int SkippedCount,
        Dictionary<string, string> NewFileHashes,
        Dictionary<string, string> CurrentRepoCommitShas,
        List<string> CurrentDirtyRelativePaths,
        Dictionary<string, string> NewCsprojHashes,
        bool ManifestChanged,
        string PrimaryCommitSha,
        bool UsedGitFastPath);

    /// <summary>
    /// Detects modified, added, deleted, and reverted source/manifest files across single-repo
    /// and nested multi-repo workspaces (e.g. a root repo containing child git repos) using
    /// parallel git diff/status fast-paths verified by SHA-256 content hashes.
    /// </summary>
    internal static class CodeGraphDeltaDetector
    {
        private const int GitTimeoutMs = 10_000;

        public static bool IsExcludedDirName(string name, HashSet<string> excludeDirectories) =>
            excludeDirectories.Contains(name) || name.StartsWith(".wt-", StringComparison.OrdinalIgnoreCase);

        public static string ComputeFileSha256(string filePath)
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            return ComputeBytesSha256(bytes);
        }

        public static string ComputeBytesSha256(ReadOnlySpan<byte> bytes)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(bytes, hash);
            return Convert.ToHexStringLower(hash);
        }

        public static string ComputeTextSha256(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            return ComputeBytesSha256(bytes);
        }

        public static string NormalizeRootPath(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');

        /// <summary>
        /// Discovers git roots at <paramref name="fullRoot"/> AND any immediate child directories
        /// containing a <c>.git</c> entry (supporting nested multi-repo workspaces like <c>PolarsPlus</c>).
        /// </summary>
        public static List<string> DiscoverGitRoots(string fullRoot, HashSet<string> excludeDirectories)
        {
            var roots = new List<string>();
            if (HasGitEntry(fullRoot))
            {
                roots.Add(fullRoot);
            }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(fullRoot))
                {
                    string name = Path.GetFileName(subDir);
                    if (IsExcludedDirName(name, excludeDirectories)) continue;
                    if (HasGitEntry(subDir))
                    {
                        roots.Add(subDir);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }

            roots.Sort(StringComparer.OrdinalIgnoreCase);
            return roots;
        }

        public static Dictionary<string, string> CollectRepoCommitShas(
            string fullRoot,
            List<string> gitRoots,
            out string primaryCommitSha)
        {
            var map = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (gitRoots.Count == 0)
            {
                primaryCommitSha = string.Empty;
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            Parallel.ForEach(
                gitRoots,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                repoDir =>
                {
                    if (TryRunGit(repoDir, out string output, "rev-parse", "HEAD"))
                    {
                        string sha = output.Trim();
                        if (sha.Length >= 7)
                        {
                            string key = ToRepoKey(fullRoot, repoDir);
                            map[key] = sha;
                        }
                    }
                });

            var result = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            if (result.TryGetValue(".", out string? rootSha))
            {
                primaryCommitSha = rootSha;
            }
            else
            {
                primaryCommitSha = result.Count > 0 ? result.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase).First().Value : string.Empty;
            }
            return result;
        }

        /// <summary>
        /// Collects currently dirty/untracked relative paths across all discovered git roots so
        /// subsequent incremental runs can detect reverts/deletions of previously dirty files.
        /// </summary>
        public static List<string> CollectDirtyRelativePaths(
            string fullRoot,
            List<string> gitRoots,
            HashSet<string> excludeDirectories)
        {
            if (gitRoots.Count == 0) return [];

            var dirty = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(
                gitRoots,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                repoDir =>
                {
                    if (TryRunGit(repoDir, out string statusOut, "status", "--porcelain=v1", "-z", "-uall"))
                    {
                        CollectGitStatusPaths(fullRoot, repoDir, statusOut, dirty);
                    }
                });

            return dirty.Keys
                .Where(p => !IsExcludedRelativePath(p, excludeDirectories))
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static Dictionary<string, string> CollectCsprojHashes(string fullRoot, HashSet<string> excludeDirectories)
        {
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
                    if (IsExcludedDirName(name, excludeDirectories)) continue;
                    var di = new DirectoryInfo(subDir);
                    if (di.LinkTarget is not null || !di.Exists) continue;
                    pendingDirs.Push(subDir);
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.csproj"); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

                foreach (string file in files)
                {
                    try
                    {
                        string rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                        hashes[rel] = ComputeFileSha256(file);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                }
            }

            return hashes;
        }

        public static DeltaDetectionResult DetectChanges(
            string fullRoot,
            CodeGraphIndexOptions options,
            CodeGraphWorkspaceMetadata previousMeta)
        {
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

            bool IsSupportedSourceFile(string filePath)
            {
                string ext = Path.GetExtension(filePath);
                if (options.Extensions is not null && !options.Extensions.Contains(ext))
                    return false;
                return CodeLanguageScanner.DetectLanguage(filePath) is not null;
            }

            List<string> gitRoots = DiscoverGitRoots(fullRoot, options.ExcludeDirectories);
            Dictionary<string, string> currentRepoShas = CollectRepoCommitShas(fullRoot, gitRoots, out string primaryCommitSha);

            var changed = new List<string>();
            var deleted = new List<string>();
            var newHashes = new Dictionary<string, string>(previousMeta.FileHashes, StringComparer.OrdinalIgnoreCase);
            var prevCsprojHashes = previousMeta.CsprojHashes ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newCsprojHashes = new Dictionary<string, string>(prevCsprojHashes, StringComparer.OrdinalIgnoreCase);
            bool manifestChanged = false;
            int unchanged = 0;
            int skipped = 0;

            bool canUseGitFastPath = gitRoots.Count > 0 && previousMeta.RepoCommitShas.Count > 0;
            bool isSingleRootOnly = canUseGitFastPath && gitRoots.Count == 1 && string.Equals(ToRepoKey(fullRoot, gitRoots[0]), ".", StringComparison.Ordinal);

            // When child repos exist, verify every non-excluded top-level dir is either covered by a child git root
            // or by the outer root git repo (if "." is in gitRoots).
            bool hasOuterRootGit = gitRoots.Any(r => string.Equals(ToRepoKey(fullRoot, r), ".", StringComparison.Ordinal));
            bool allTopLevelCovered = isSingleRootOnly || hasOuterRootGit;
            if (canUseGitFastPath && !allTopLevelCovered)
            {
                allTopLevelCovered = true;
                var gitSet = new HashSet<string>(
                    gitRoots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(fullRoot))
                    {
                        string name = Path.GetFileName(subDir);
                        if (IsExcludedDirName(name, options.ExcludeDirectories)) continue;
                        string norm = Path.GetFullPath(subDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (!gitSet.Contains(norm))
                        {
                            allTopLevelCovered = false;
                            break;
                        }
                    }

                    foreach (string file in Directory.EnumerateFiles(fullRoot))
                    {
                        if (IsSupportedSourceFile(file) || file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        {
                            allTopLevelCovered = false;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    allTopLevelCovered = false;
                }
            }

            if (canUseGitFastPath && allTopLevelCovered)
            {
                var candidatePaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                var currentDirty = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                bool anyRepoFallbackNeeded = false;
                object fallbackLock = new();

                // Always re-check files that were dirty/untracked in the previous snapshot (catches reverts & deletions!)
                if (previousMeta.DirtyRelativePaths is not null)
                {
                    foreach (string prevDirty in previousMeta.DirtyRelativePaths)
                    {
                        if (!string.IsNullOrWhiteSpace(prevDirty))
                        {
                            candidatePaths[prevDirty] = 0;
                        }
                    }
                }

                Parallel.ForEach(
                    gitRoots,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                    repoDir =>
                    {
                        string repoKey = ToRepoKey(fullRoot, repoDir);
                        if (!currentRepoShas.TryGetValue(repoKey, out string? curSha) ||
                            !previousMeta.RepoCommitShas.TryGetValue(repoKey, out string? prevSha) ||
                            string.IsNullOrEmpty(prevSha))
                        {
                            lock (fallbackLock) anyRepoFallbackNeeded = true;
                            return;
                        }

                        if (!string.Equals(prevSha, curSha, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!TryRunGit(repoDir, out string diffOut, "diff", "--name-only", "-z", prevSha, curSha))
                            {
                                lock (fallbackLock) anyRepoFallbackNeeded = true;
                                return;
                            }
                            CollectGitNulPaths(fullRoot, repoDir, diffOut, candidatePaths);
                        }

                        if (!TryRunGit(repoDir, out string statusOut, "status", "--porcelain=v1", "-z", "-uall"))
                        {
                            lock (fallbackLock) anyRepoFallbackNeeded = true;
                            return;
                        }
                        CollectGitStatusPaths(fullRoot, repoDir, statusOut, currentDirty);
                        CollectGitStatusPaths(fullRoot, repoDir, statusOut, candidatePaths);
                    });

                if (!anyRepoFallbackNeeded)
                {
                    var changedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var deletedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string relPath in candidatePaths.Keys)
                    {
                        if (IsExcludedRelativePath(relPath, options.ExcludeDirectories)) continue;
                        string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relPath));
                        if (!IsInsideRoot(fullPath)) continue;

                        if (fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!File.Exists(fullPath))
                            {
                                if (newCsprojHashes.Remove(relPath))
                                    manifestChanged = true;
                            }
                            else
                            {
                                try
                                {
                                    string ch = ComputeFileSha256(fullPath);
                                    if (!prevCsprojHashes.TryGetValue(relPath, out string? oldCh) ||
                                        !string.Equals(oldCh, ch, StringComparison.OrdinalIgnoreCase))
                                    {
                                        newCsprojHashes[relPath] = ch;
                                        manifestChanged = true;
                                    }
                                }
                                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                            }
                            continue;
                        }

                        if (!IsSupportedSourceFile(fullPath)) continue;

                        if (!File.Exists(fullPath))
                        {
                            if (previousMeta.FileHashes.ContainsKey(relPath))
                            {
                                deletedSet.Add(relPath);
                                newHashes.Remove(relPath);
                            }
                            continue;
                        }

                        var fi = new FileInfo(fullPath);
                        if (IsEscapingLink(fi) || fi.Length > options.MaxFileBytes)
                        {
                            skipped++;
                            if (previousMeta.FileHashes.ContainsKey(relPath))
                            {
                                deletedSet.Add(relPath);
                                newHashes.Remove(relPath);
                            }
                            continue;
                        }

                        try
                        {
                            string hash = ComputeFileSha256(fullPath);
                            if (!previousMeta.FileHashes.TryGetValue(relPath, out string? oldHash) ||
                                !string.Equals(oldHash, hash, StringComparison.OrdinalIgnoreCase))
                            {
                                changedSet.Add(relPath);
                                newHashes[relPath] = hash;
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            skipped++;
                        }
                    }

                    changed.AddRange(changedSet);
                    deleted.AddRange(deletedSet);

                    int modifiedExisting = 0;
                    foreach (string rel in changedSet)
                    {
                        if (previousMeta.FileHashes.ContainsKey(rel))
                            modifiedExisting++;
                    }
                    unchanged = Math.Max(0, previousMeta.FileHashes.Count - modifiedExisting - deleted.Count);

                    var dirtyList = currentDirty.Keys
                        .Where(p => !IsExcludedRelativePath(p, options.ExcludeDirectories))
                        .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    return new DeltaDetectionResult(
                        changed,
                        deleted,
                        unchanged,
                        skipped,
                        newHashes,
                        currentRepoShas,
                        dirtyList,
                        newCsprojHashes,
                        manifestChanged,
                        primaryCommitSha,
                        UsedGitFastPath: true);
                }
            }

            // Full SHA-256 fallback (non-git workspace, mixed folders, or invalid previous commit)
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rebuiltHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rebuiltCsproj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pendingDirs = new Stack<string>();
            pendingDirs.Push(fullRoot);
            int fileCount = 0;

            while (pendingDirs.Count > 0 && fileCount < options.MaxFiles)
            {
                string dir = pendingDirs.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    skipped++;
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    if (IsExcludedDirName(Path.GetFileName(subDir), options.ExcludeDirectories)) continue;
                    var di = new DirectoryInfo(subDir);
                    if (IsEscapingLink(di)) { skipped++; continue; }
                    if (!di.Exists) continue;
                    pendingDirs.Push(subDir);
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    skipped++;
                    continue;
                }

                foreach (string filePath in files)
                {
                    if (filePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string relProj = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
                            string ch = ComputeFileSha256(filePath);
                            rebuiltCsproj[relProj] = ch;
                            if (!prevCsprojHashes.TryGetValue(relProj, out string? oldCh) ||
                                !string.Equals(oldCh, ch, StringComparison.OrdinalIgnoreCase))
                            {
                                manifestChanged = true;
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                        continue;
                    }

                    if (fileCount >= options.MaxFiles) continue;
                    if (!IsSupportedSourceFile(filePath)) continue;

                    var fi = new FileInfo(filePath);
                    if (IsEscapingLink(fi) || !fi.Exists || fi.Length > options.MaxFileBytes)
                    {
                        skipped++;
                        continue;
                    }

                    fileCount++;
                    string relPath = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
                    seen.Add(relPath);

                    try
                    {
                        string hash = ComputeFileSha256(filePath);
                        rebuiltHashes[relPath] = hash;
                        if (previousMeta.FileHashes.TryGetValue(relPath, out string? oldHash) &&
                            string.Equals(oldHash, hash, StringComparison.OrdinalIgnoreCase))
                        {
                            unchanged++;
                        }
                        else
                        {
                            changed.Add(relPath);
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        skipped++;
                    }
                }
            }

            foreach (string oldPath in previousMeta.FileHashes.Keys)
            {
                if (!seen.Contains(oldPath))
                    deleted.Add(oldPath);
            }

            foreach (string oldProj in prevCsprojHashes.Keys)
            {
                if (!rebuiltCsproj.ContainsKey(oldProj))
                    manifestChanged = true;
            }

            var fallbackDirty = CollectDirtyRelativePaths(fullRoot, gitRoots, options.ExcludeDirectories);
            return new DeltaDetectionResult(
                changed,
                deleted,
                unchanged,
                skipped,
                rebuiltHashes,
                currentRepoShas,
                fallbackDirty,
                rebuiltCsproj,
                manifestChanged,
                primaryCommitSha,
                UsedGitFastPath: false);
        }

        private static bool IsExcludedRelativePath(string relPath, HashSet<string> excludeDirectories)
        {
            string[] parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (IsExcludedDirName(parts[i], excludeDirectories))
                    return true;
            }
            return false;
        }

        private static bool HasGitEntry(string dir) =>
            Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));

        private static string ToRepoKey(string fullRoot, string repoDir)
        {
            string rel = Path.GetRelativePath(fullRoot, repoDir).Replace('\\', '/');
            return string.IsNullOrEmpty(rel) ? "." : rel;
        }

        private static void CollectGitNulPaths(string fullRoot, string repoDir, string nulSeparated, ConcurrentDictionary<string, byte> target)
        {
            if (string.IsNullOrEmpty(nulSeparated)) return;
            foreach (string entry in nulSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                string full = Path.Combine(repoDir, entry);
                string rel = Path.GetRelativePath(fullRoot, full).Replace('\\', '/');
                if (rel.Length > 0) target[rel] = 0;
            }
        }

        private static void CollectGitStatusPaths(string fullRoot, string repoDir, string statusOutput, ConcurrentDictionary<string, byte> target)
        {
            if (string.IsNullOrEmpty(statusOutput)) return;
            string[] tokens = statusOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                if (tok.Length < 4) continue;
                char x = tok[0];
                char y = tok[1];
                string pathPart = tok[3..];
                AddRel(pathPart);

                // Rename/copy entries carry an extra NUL-terminated original path
                if ((x is 'R' or 'C' || y is 'R' or 'C') && i + 1 < tokens.Length)
                {
                    AddRel(tokens[++i]);
                }
            }

            void AddRel(string p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                string full = Path.Combine(repoDir, p);
                string rel = Path.GetRelativePath(fullRoot, full).Replace('\\', '/');
                if (rel.Length > 0) target[rel] = 0;
            }
        }

        private static bool TryRunGit(string workingDir, out string stdout, params string[] args)
        {
            stdout = string.Empty;
            try
            {
                var psi = new ProcessStartInfo("git")
                {
                    WorkingDirectory = workingDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("core.quotepath=false");
                foreach (string a in args)
                {
                    psi.ArgumentList.Add(a);
                }

                using var proc = Process.Start(psi);
                if (proc is null) return false;

                stdout = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(GitTimeoutMs))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return false;
                }
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
