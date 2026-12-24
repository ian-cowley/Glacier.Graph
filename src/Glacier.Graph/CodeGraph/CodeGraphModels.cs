using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Glacier.Graph.CodeGraph
{
    /// <summary>
    /// Standard directed edge relation names emitted by <see cref="CodeGraphIndexer"/>.
    /// </summary>
    public static class CodeGraphRelation
    {
        public const string Defines = "DEFINES";
        public const string DefinedIn = "DEFINED_IN";
        public const string Contains = "CONTAINS";
        public const string Imports = "IMPORTS";
        public const string ImportedBy = "IMPORTED_BY";
        public const string Inherits = "INHERITS";
        public const string InheritedBy = "INHERITED_BY";
        public const string Calls = "CALLS";
        public const string CalledBy = "CALLED_BY";
        public const string References = "REFERENCES";
        public const string ReferencedBy = "REFERENCED_BY";
    }

    /// <summary>
    /// Options controlling directory traversal and symbol extraction in <see cref="CodeGraphIndexer"/>.
    /// </summary>
    public sealed class CodeGraphIndexOptions
    {
        public static readonly HashSet<string> DefaultExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git",
            "bin",
            "obj",
            "node_modules",
            ".vs",
            ".venv",
            "__pycache__",
            "target",
            "dist",
            "build",
            "packages",
            "TestResults",
            ".artifacts"
        };

        /// <summary>Optional file extensions (including leading dot) to index. Null indexes all supported languages.</summary>
        public HashSet<string>? Extensions { get; init; }

        /// <summary>Directory names skipped during recursive traversal.</summary>
        public HashSet<string> ExcludeDirectories { get; init; } = new(DefaultExcludedDirectories, StringComparer.OrdinalIgnoreCase);

        /// <summary>Maximum number of source files to index.</summary>
        public int MaxFiles { get; init; } = 10_000;

        /// <summary>Maximum size in bytes of any individual file to scan.</summary>
        public int MaxFileBytes { get; init; } = 2 * 1024 * 1024;
    }

    /// <summary>
    /// Parsed symbol record persisted as compact JSON metadata on nodes inside <see cref="Storage.GraphStore"/>.
    /// </summary>
    public sealed record CodeSymbolInfo(
        string NodeId,
        string Kind,
        string Name,
        string QualifiedName,
        string Owner,
        string FilePath,
        int Line,
        int EndLine,
        string Signature,
        string Language);

    /// <summary>
    /// Summary telemetry produced after indexing a repository directory.
    /// </summary>
    public sealed class CodeGraphIndexStats
    {
        public int FilesIndexed { get; set; }
        public int FilesSkipped { get; set; }
        public int TypesIndexed { get; set; }
        public int FunctionsIndexed { get; set; }
        public int ImportEdges { get; set; }
        public int InheritanceEdges { get; set; }
        public int CallEdges { get; set; }
        public int ReferenceEdges { get; set; }
        public int TotalNodes { get; set; }
        public int TotalEdges { get; set; }
        public double ElapsedMilliseconds { get; set; }
        public Dictionary<string, int> LanguageCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Caller or dependent symbol discovered during reverse-edge traversal.
    /// </summary>
    public sealed record CodeCallerHit(
        CodeSymbolInfo Symbol,
        string Relation,
        int Depth);

    /// <summary>
    /// File impact entry aggregating affected symbols per source file.
    /// </summary>
    public sealed record CodeAffectedFile(
        string FilePath,
        int SymbolCount,
        int MinDepth);

    /// <summary>
    /// Full blast-radius report returned by <see cref="CodeGraphQuery.FindImpact"/>.
    /// </summary>
    public sealed record CodeImpactReport(
        IReadOnlyList<CodeSymbolInfo> RootSymbols,
        IReadOnlyList<CodeCallerHit> AffectedSymbols,
        IReadOnlyList<CodeAffectedFile> AffectedFiles);

    /// <summary>
    /// Compact structural outline for a single indexed source file.
    /// </summary>
    public sealed record CodeFileOutline(
        string FilePath,
        string Language,
        int LineCount,
        IReadOnlyList<string> Imports,
        IReadOnlyList<CodeSymbolInfo> Types,
        IReadOnlyList<CodeSymbolInfo> Functions,
        IReadOnlyList<string> OutgoingFiles);

    /// <summary>
    /// Zero-reflection Native AOT JSON helpers using <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>.
    /// </summary>
    internal static class CodeGraphJson
    {
        public static string SerializeFileNodeMetadata(string filePath, string language, int lineCount, IReadOnlyList<string> imports)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("kind", "file");
                w.WriteString("name", Path.GetFileName(filePath));
                w.WriteString("qualifiedName", filePath);
                w.WriteString("owner", string.Empty);
                w.WriteString("file", filePath);
                w.WriteNumber("line", 1);
                w.WriteNumber("endLine", Math.Max(1, lineCount));
                w.WriteString("signature", string.Empty);
                w.WriteString("lang", language);
                w.WriteStartArray("imports");
                for (int i = 0; i < imports.Count; i++)
                {
                    w.WriteStringValue(imports[i]);
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeSymbolMetadata(CodeSymbolInfo info)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("kind", info.Kind);
                w.WriteString("name", info.Name);
                w.WriteString("qualifiedName", info.QualifiedName);
                w.WriteString("owner", info.Owner);
                w.WriteString("file", info.FilePath);
                w.WriteNumber("line", info.Line);
                w.WriteNumber("endLine", info.EndLine);
                w.WriteString("signature", info.Signature);
                w.WriteString("lang", info.Language);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeNamespaceMetadata(string nsName, string language)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("kind", "namespace");
                w.WriteString("name", nsName);
                w.WriteString("qualifiedName", nsName);
                w.WriteString("owner", string.Empty);
                w.WriteString("file", string.Empty);
                w.WriteNumber("line", 0);
                w.WriteNumber("endLine", 0);
                w.WriteString("signature", string.Empty);
                w.WriteString("lang", language);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static bool TryParseSymbolMetadata(string nodeId, string? json, out CodeSymbolInfo info)
        {
            info = null!;
            if (string.IsNullOrWhiteSpace(json) || json[0] != '{')
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;

                string kind = GetString(root, "kind");
                if (kind.Length == 0) return false;

                info = new CodeSymbolInfo(
                    nodeId,
                    kind,
                    GetString(root, "name"),
                    GetString(root, "qualifiedName"),
                    GetString(root, "owner"),
                    GetString(root, "file"),
                    GetInt(root, "line"),
                    GetInt(root, "endLine"),
                    GetString(root, "signature"),
                    GetString(root, "lang"));
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public static List<string> ParseImportsFromFileMetadata(string? json)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(json) || json[0] != '{') return result;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("imports", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? val = item.GetString();
                            if (!string.IsNullOrEmpty(val)) result.Add(val);
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
            return result;
        }

        public static string SerializeIndexStats(CodeGraphIndexStats stats)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("filesIndexed", stats.FilesIndexed);
                w.WriteNumber("filesSkipped", stats.FilesSkipped);
                w.WriteNumber("typesIndexed", stats.TypesIndexed);
                w.WriteNumber("functionsIndexed", stats.FunctionsIndexed);
                w.WriteNumber("importEdges", stats.ImportEdges);
                w.WriteNumber("inheritanceEdges", stats.InheritanceEdges);
                w.WriteNumber("callEdges", stats.CallEdges);
                w.WriteNumber("referenceEdges", stats.ReferenceEdges);
                w.WriteNumber("totalNodes", stats.TotalNodes);
                w.WriteNumber("totalEdges", stats.TotalEdges);
                w.WriteNumber("elapsedMs", Math.Round(stats.ElapsedMilliseconds, 2));
                w.WriteStartObject("languages");
                foreach (var kv in stats.LanguageCounts)
                {
                    w.WriteNumber(kv.Key, kv.Value);
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeSymbols(IReadOnlyList<CodeSymbolInfo> symbols)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("count", symbols.Count);
                w.WriteStartArray("symbols");
                foreach (var s in symbols)
                {
                    WriteSymbolObject(w, s);
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeCallers(IReadOnlyList<CodeSymbolInfo> roots, IReadOnlyList<CodeCallerHit> callers)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("roots");
                foreach (var r in roots) WriteSymbolObject(w, r);
                w.WriteEndArray();
                w.WriteNumber("count", callers.Count);
                w.WriteStartArray("callers");
                foreach (var c in callers)
                {
                    w.WriteStartObject();
                    w.WriteString("relation", c.Relation);
                    w.WriteNumber("depth", c.Depth);
                    w.WritePropertyName("symbol");
                    WriteSymbolObject(w, c.Symbol);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeImpact(CodeImpactReport report)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("roots");
                foreach (var r in report.RootSymbols) WriteSymbolObject(w, r);
                w.WriteEndArray();
                w.WriteNumber("affectedSymbolCount", report.AffectedSymbols.Count);
                w.WriteNumber("affectedFileCount", report.AffectedFiles.Count);
                w.WriteStartArray("affectedFiles");
                foreach (var f in report.AffectedFiles)
                {
                    w.WriteStartObject();
                    w.WriteString("file", f.FilePath);
                    w.WriteNumber("symbolCount", f.SymbolCount);
                    w.WriteNumber("minDepth", f.MinDepth);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("affectedSymbols");
                foreach (var s in report.AffectedSymbols)
                {
                    w.WriteStartObject();
                    w.WriteString("relation", s.Relation);
                    w.WriteNumber("depth", s.Depth);
                    w.WritePropertyName("symbol");
                    WriteSymbolObject(w, s.Symbol);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static string SerializeOutline(CodeFileOutline outline)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("file", outline.FilePath);
                w.WriteString("lang", outline.Language);
                w.WriteNumber("lineCount", outline.LineCount);
                w.WriteStartArray("imports");
                foreach (var imp in outline.Imports) w.WriteStringValue(imp);
                w.WriteEndArray();
                w.WriteStartArray("types");
                foreach (var t in outline.Types) WriteSymbolObject(w, t);
                w.WriteEndArray();
                w.WriteStartArray("functions");
                foreach (var fn in outline.Functions) WriteSymbolObject(w, fn);
                w.WriteEndArray();
                w.WriteStartArray("outgoingFiles");
                foreach (var f in outline.OutgoingFiles) w.WriteStringValue(f);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void WriteSymbolObject(Utf8JsonWriter w, CodeSymbolInfo s)
        {
            w.WriteStartObject();
            w.WriteString("nodeId", s.NodeId);
            w.WriteString("kind", s.Kind);
            w.WriteString("name", s.Name);
            w.WriteString("qualifiedName", s.QualifiedName);
            if (!string.IsNullOrEmpty(s.Owner)) w.WriteString("owner", s.Owner);
            if (!string.IsNullOrEmpty(s.FilePath)) w.WriteString("file", s.FilePath);
            w.WriteNumber("line", s.Line);
            w.WriteNumber("endLine", s.EndLine);
            if (!string.IsNullOrEmpty(s.Signature)) w.WriteString("signature", s.Signature);
            if (!string.IsNullOrEmpty(s.Language)) w.WriteString("lang", s.Language);
            w.WriteEndObject();
        }

        private static string GetString(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
                ? (el.GetString() ?? string.Empty)
                : string.Empty;

        private static int GetInt(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
                ? v
                : 0;
    }
}
