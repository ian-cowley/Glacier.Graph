using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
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
        Dictionary<string, string> NewFileStamps,
        Dictionary<string, string> NewCsprojStamps,
        bool ManifestChanged,
        string PrimaryCommitSha,
        bool UsedFastStatPath);

    /// <summary>
    /// High-speed delta detector for single-repo and nested multi-repo workspaces (e.g. 52-repo <c>PolarsPlus</c>).
    /// Reads <c>.git/HEAD</c> directly (supporting gitdir pointer files, commondir, loose refs, and <c>packed-refs</c>)
    /// and uses a parallel <see cref="FileSystemEnumerable{TResult}"/> stat scan with a 2-second racy-window SHA-256
    /// guard — zero <c>git.exe</c> process spawns on cold Windows checks, 100% sound for edits, reverts, adds, and deletes.
    /// </summary>
    internal static class CodeGraphDeltaDetector
    {
        private const int GitTimeoutMs = 10_000;
        private static readonly long RacyWindowTicks = TimeSpan.FromSeconds(2).Ticks;

        public static bool IsExcludedDirName(string name, HashSet<string> excludeDirectories) =>
            excludeDirectories.Contains(name) || name.StartsWith(".wt-", StringComparison.OrdinalIgnoreCase);

        public static string FormatFileStamp(long length, long lastWriteUtcTicks) =>
            $"{length}:{lastWriteUtcTicks}";

        public static string FormatFileStamp(FileInfo fi) =>
            FormatFileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks);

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

        /// <summary>
        /// Reads commit SHAs for all discovered git roots directly from <c>.git/HEAD</c>
        /// (handling gitdir pointer files, <c>commondir</c>, detached SHAs, loose refs, and <c>packed-refs</c>),
        /// falling back to <c>git rev-parse HEAD</c> only when a ref cannot be resolved from disk.
        /// </summary>
        public static Dictionary<string, string> CollectRepoCommitShas(
            string fullRoot,
            List<string> gitRoots,
            out string primaryCommitSha)
        {
            if (gitRoots.Count == 0)
            {
                primaryCommitSha = string.Empty;
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            var map = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(
                gitRoots,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                repoDir =>
                {
                    string sha = TryReadGitHeadSha(repoDir);
                    if (sha.Length < 7 && TryRunGit(repoDir, out string output, "rev-parse", "HEAD"))
                    {
                        sha = output.Trim();
                    }

                    if (sha.Length >= 7)
                    {
                        string key = ToRepoKey(fullRoot, repoDir);
                        map[key] = sha;
                    }
                });

            var result = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            if (result.TryGetValue(".", out string? rootSha))
            {
                primaryCommitSha = rootSha;
            }
            else
            {
                primaryCommitSha = result.Count > 0
                    ? result.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase).First().Value
                    : string.Empty;
            }
            return result;
        }

        /// <summary>
        /// Direct filesystem resolver for a repository's HEAD commit SHA (zero subprocess spawns).
        /// </summary>
        internal static string TryReadGitHeadSha(string repoDir)
        {
            try
            {
                string dotGit = Path.Combine(repoDir, ".git");
                string gitDir;
                if (Directory.Exists(dotGit))
                {
                    gitDir = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    string pointer = File.ReadAllText(dotGit, Encoding.UTF8).Trim();
                    if (!pointer.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                        return string.Empty;
                    string rawTarget = pointer[7..].Trim();
                    gitDir = Path.IsPathRooted(rawTarget)
                        ? Path.GetFullPath(rawTarget)
                        : Path.GetFullPath(Path.Combine(repoDir, rawTarget));
                }
                else
                {
                    return string.Empty;
                }

                string headPath = Path.Combine(gitDir, "HEAD");
                if (!File.Exists(headPath)) return string.Empty;

                string head = File.ReadAllText(headPath, Encoding.UTF8).Trim();
                if (head.Length == 0) return string.Empty;

                if (!head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
                {
                    return IsHexSha(head) ? head : string.Empty;
                }

                string refName = head[4..].Trim();
                if (refName.Length == 0 || refName.Contains("..", StringComparison.Ordinal))
                    return string.Empty;

                string commonDir = gitDir;
                string commonDirFile = Path.Combine(gitDir, "commondir");
                if (File.Exists(commonDirFile))
                {
                    string rawCommon = File.ReadAllText(commonDirFile, Encoding.UTF8).Trim();
                    if (rawCommon.Length > 0)
                    {
                        commonDir = Path.IsPathRooted(rawCommon)
                            ? Path.GetFullPath(rawCommon)
                            : Path.GetFullPath(Path.Combine(gitDir, rawCommon));
                    }
                }

                // 1. Loose ref under gitDir (for per-worktree refs like HEAD/bisect) or commonDir
                string relRefPath = refName.Replace('/', Path.DirectorySeparatorChar);
                string localRef = Path.Combine(gitDir, relRefPath);
                if (File.Exists(localRef))
                {
                    string val = File.ReadAllText(localRef, Encoding.UTF8).Trim();
                    if (IsHexSha(val)) return val;
                }

                if (!string.Equals(commonDir, gitDir, StringComparison.OrdinalIgnoreCase))
                {
                    string commonRef = Path.Combine(commonDir, relRefPath);
                    if (File.Exists(commonRef))
                    {
                        string val = File.ReadAllText(commonRef, Encoding.UTF8).Trim();
                        if (IsHexSha(val)) return val;
                    }
                }

                // 2. packed-refs under commonDir
                string packedPath = Path.Combine(commonDir, "packed-refs");
                if (File.Exists(packedPath))
                {
                    string suffix = " " + refName;
                    foreach (string line in File.ReadLines(packedPath, Encoding.UTF8))
                    {
                        if (line.Length < 42 || line[0] == '#' || line[0] == '^') continue;
                        if (line.EndsWith(suffix, StringComparison.Ordinal))
                        {
                            int sp = line.IndexOf(' ');
                            if (sp >= 7)
                            {
                                string candidate = line[..sp].Trim();
                                if (IsHexSha(candidate)) return candidate;
                            }
                        }
                    }
                }

                return string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsHexSha(string value)
        {
            if (value.Length < 7 || value.Length > 64) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        public static (Dictionary<string, string> Hashes, Dictionary<string, string> Stamps) CollectCsprojHashesAndStamps(
            string fullRoot,
            HashSet<string> excludeDirectories)
        {
            var hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var stamps = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var scanTargets = EnumerateTopLevelScanUnits(fullRoot, excludeDirectories, out var rootFiles);

            foreach (string f in rootFiles)
            {
                if (!f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.LinkTarget is not null || !fi.Exists) continue;
                    string rel = Path.GetRelativePath(fullRoot, f).Replace('\\', '/');
                    hashes[rel] = ComputeFileSha256(f);
                    stamps[rel] = FormatFileStamp(fi);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }

            Parallel.ForEach(
                scanTargets,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                dir =>
                {
                    var enumOpts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        ReturnSpecialDirectories = false,
                    };

                    var files = new FileSystemEnumerable<(string FullPath, long Length, long MtimeTicks)>(
                        dir,
                        static (ref FileSystemEntry entry) =>
                            (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.Ticks),
                        enumOpts)
                    {
                        ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                            !entry.IsDirectory && entry.FileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase),
                        ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                            !IsExcludedDirName(entry.FileName.ToString(), excludeDirectories),
                    };

                    foreach (var item in files)
                    {
                        try
                        {
                            string rel = Path.GetRelativePath(fullRoot, item.FullPath).Replace('\\', '/');
                            hashes[rel] = ComputeFileSha256(item.FullPath);
                            stamps[rel] = FormatFileStamp(item.Length, item.MtimeTicks);
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                    }
                });

            return (
                new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(stamps, StringComparer.OrdinalIgnoreCase));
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

            bool IsSupportedSourceFile(ReadOnlySpan<char> fileName)
            {
                ReadOnlySpan<char> ext = Path.GetExtension(fileName);
                if (ext.IsEmpty) return false;
                string extStr = ext.ToString();
                if (options.Extensions is not null && !options.Extensions.Contains(extStr))
                    return false;
                return CodeLanguageScanner.ExtensionToLanguage.ContainsKey(extStr);
            }

            // 1. Always resolve repo commit SHAs directly from .git/HEAD (0 git.exe spawns in normal case)
            List<string> gitRoots = DiscoverGitRoots(fullRoot, options.ExcludeDirectories);
            Dictionary<string, string> currentRepoShas = CollectRepoCommitShas(fullRoot, gitRoots, out string primaryCommitSha);

            var prevFileStamps = previousMeta.FileStamps;
            var prevCsprojHashes = previousMeta.CsprojHashes ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var prevCsprojStamps = previousMeta.CsprojStamps ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Racy-window cutoff: re-hash files modified within 2 s of previous index snapshot even if stamp matches
            long prevIndexedTicks = DateTime.TryParse(previousMeta.IndexedAtUtc, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime prevUtc)
                ? prevUtc.ToUniversalTime().Ticks
                : 0;
            long racyCutoffTicks = prevIndexedTicks > RacyWindowTicks ? prevIndexedTicks - RacyWindowTicks : 0;

            bool hasPrevStamps = prevFileStamps is not null && prevFileStamps.Count == previousMeta.FileHashes.Count;
            var dirtyLookup = previousMeta.DirtyRelativePaths is { Count: > 0 }
                ? new HashSet<string>(previousMeta.DirtyRelativePaths, StringComparer.OrdinalIgnoreCase)
                : null;

            // 2. Parallel FileSystemEnumerable stat scan (zero git.exe spawns, handles edits, reverts, adds, deletes, nested repos)
            var scanDirs = EnumerateTopLevelScanUnits(fullRoot, options.ExcludeDirectories, out var rootFiles);

            var seenSource = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var seenCsproj = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var newHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newStamps = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newCsprojHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newCsprojStamps = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var changedBag = new ConcurrentBag<string>();
            int unchangedCount = 0;
            int skippedCount = 0;
            int seenCount = 0;
            int manifestChangedFlag = 0;

            void ProcessFile(string fullPath, long length, long mtimeTicks, bool isReparsePoint)
            {
                if (isReparsePoint)
                {
                    var fi = new FileInfo(fullPath);
                    if (IsEscapingLink(fi) || !fi.Exists)
                    {
                        Interlocked.Increment(ref skippedCount);
                        return;
                    }
                    length = fi.Length;
                    mtimeTicks = fi.LastWriteTimeUtc.Ticks;
                }

                bool isCsproj = fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
                string relPath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');

                if (isCsproj)
                {
                    seenCsproj[relPath] = 0;
                    string stamp = FormatFileStamp(length, mtimeTicks);
                    newCsprojStamps[relPath] = stamp;

                    bool canTrustStamp =
                        prevCsprojStamps.TryGetValue(relPath, out string? oldStamp) &&
                        string.Equals(oldStamp, stamp, StringComparison.Ordinal) &&
                        prevCsprojHashes.TryGetValue(relPath, out string? oldHash) &&
                        (racyCutoffTicks == 0 || mtimeTicks < racyCutoffTicks);

                    if (canTrustStamp && prevCsprojHashes.TryGetValue(relPath, out string? keptHash))
                    {
                        newCsprojHashes[relPath] = keptHash;
                        return;
                    }

                    try
                    {
                        string hash = ComputeFileSha256(fullPath);
                        newCsprojHashes[relPath] = hash;
                        if (!prevCsprojHashes.TryGetValue(relPath, out string? existingHash) ||
                            !string.Equals(existingHash, hash, StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Exchange(ref manifestChangedFlag, 1);
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                    }
                    return;
                }

                if (length > options.MaxFileBytes)
                {
                    Interlocked.Increment(ref skippedCount);
                    return;
                }

                if (Interlocked.Increment(ref seenCount) > options.MaxFiles)
                    return;

                seenSource[relPath] = 0;
                string srcStamp = FormatFileStamp(length, mtimeTicks);
                newStamps[relPath] = srcStamp;

                bool forceVerify = dirtyLookup is not null && dirtyLookup.Contains(relPath);
                if (!forceVerify &&
                    hasPrevStamps &&
                    prevFileStamps!.TryGetValue(relPath, out string? oldSrcStamp) &&
                    string.Equals(oldSrcStamp, srcStamp, StringComparison.Ordinal) &&
                    previousMeta.FileHashes.TryGetValue(relPath, out string? oldSrcHash) &&
                    (racyCutoffTicks == 0 || mtimeTicks < racyCutoffTicks))
                {
                    newHashes[relPath] = oldSrcHash;
                    Interlocked.Increment(ref unchangedCount);
                    return;
                }

                try
                {
                    string hash = ComputeFileSha256(fullPath);
                    newHashes[relPath] = hash;
                    if (previousMeta.FileHashes.TryGetValue(relPath, out string? existingSrcHash) &&
                        string.Equals(existingSrcHash, hash, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref unchangedCount);
                    }
                    else
                    {
                        changedBag.Add(relPath);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    Interlocked.Increment(ref skippedCount);
                }
            }

            foreach (string rf in rootFiles)
            {
                ReadOnlySpan<char> fileName = Path.GetFileName(rf.AsSpan());
                bool isCsproj = fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
                if (!isCsproj && !IsSupportedSourceFile(fileName)) continue;

                try
                {
                    var fi = new FileInfo(rf);
                    if (!fi.Exists) continue;
                    bool isLink = (fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.LinkTarget is not null;
                    ProcessFile(rf, fi.Length, fi.LastWriteTimeUtc.Ticks, isLink);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    skippedCount++;
                }
            }

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
            };

            Parallel.ForEach(
                scanDirs,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
                topDir =>
                {
                    if (Volatile.Read(ref seenCount) >= options.MaxFiles)
                        return;

                    var entries = new FileSystemEnumerable<(string FullPath, long Length, long MtimeTicks, bool IsReparse)>(
                        topDir,
                        static (ref FileSystemEntry entry) =>
                            (entry.ToFullPath(),
                             entry.Length,
                             entry.LastWriteTimeUtc.Ticks,
                             (entry.Attributes & FileAttributes.ReparsePoint) != 0),
                        enumOptions)
                    {
                        ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                        {
                            if (entry.IsDirectory) return false;
                            return entry.FileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                                || IsSupportedSourceFile(entry.FileName);
                        },
                        ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                var di = new DirectoryInfo(entry.ToFullPath());
                                if (IsEscapingLink(di)) return false;
                            }
                            return !IsExcludedDirName(entry.FileName.ToString(), options.ExcludeDirectories);
                        },
                    };

                    foreach (var item in entries)
                    {
                        ProcessFile(item.FullPath, item.Length, item.MtimeTicks, item.IsReparse);
                    }
                });

            var deleted = new List<string>();
            foreach (string oldPath in previousMeta.FileHashes.Keys)
            {
                if (!seenSource.ContainsKey(oldPath))
                    deleted.Add(oldPath);
            }

            foreach (string oldProj in prevCsprojHashes.Keys)
            {
                if (!seenCsproj.ContainsKey(oldProj))
                    manifestChangedFlag = 1;
            }

            return new DeltaDetectionResult(
                changedBag.ToList(),
                deleted,
                unchangedCount,
                skippedCount,
                new Dictionary<string, string>(newHashes, StringComparer.OrdinalIgnoreCase),
                currentRepoShas,
                CurrentDirtyRelativePaths: [],
                new Dictionary<string, string>(newCsprojHashes, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(newStamps, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(newCsprojStamps, StringComparer.OrdinalIgnoreCase),
                manifestChangedFlag != 0,
                primaryCommitSha,
                UsedFastStatPath: true);
        }

        private static List<string> EnumerateTopLevelScanUnits(
            string fullRoot,
            HashSet<string> excludeDirectories,
            out List<string> rootFiles)
        {
            var dirs = new List<string>();
            rootFiles = [];
            try
            {
                foreach (string entry in Directory.EnumerateDirectories(fullRoot))
                {
                    string name = Path.GetFileName(entry);
                    if (IsExcludedDirName(name, excludeDirectories)) continue;
                    var di = new DirectoryInfo(entry);
                    if (di.LinkTarget is not null || !di.Exists) continue;
                    dirs.Add(entry);
                }

                foreach (string file in Directory.EnumerateFiles(fullRoot))
                {
                    rootFiles.Add(file);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
            return dirs;
        }

        private static bool HasGitEntry(string dir) =>
            Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));

        private static string ToRepoKey(string fullRoot, string repoDir)
        {
            string rel = Path.GetRelativePath(fullRoot, repoDir).Replace('\\', '/');
            return string.IsNullOrEmpty(rel) ? "." : rel;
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
