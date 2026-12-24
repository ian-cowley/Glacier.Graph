using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Glacier.Graph.CodeGraph
{
    internal sealed class ParsedTypeSymbol
    {
        public required string Name { get; init; }
        public required string Kind { get; init; } // class, interface, struct, record, enum, trait
        public required int Line { get; init; }
        public int EndLine { get; set; }
        public required string Signature { get; init; }
        public List<string> BaseTypes { get; } = [];
    }

    internal sealed class ParsedFunctionSymbol
    {
        public required string Name { get; init; }
        public required string OwnerType { get; init; }
        public required string Kind { get; init; } // method, function, constructor, kernel
        public required int Line { get; init; }
        public int EndLine { get; set; }
        public required string Signature { get; init; }
        public HashSet<string> CalledIdentifiers { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReferencedTypes { get; } = new(StringComparer.Ordinal);
    }

    internal sealed class ParsedFileSymbols
    {
        public required string RelativePath { get; init; }
        public required string Language { get; init; }
        public required int LineCount { get; init; }
        public string Namespace { get; set; } = string.Empty;
        public List<string> Imports { get; } = [];
        public List<ParsedTypeSymbol> Types { get; } = [];
        public List<ParsedFunctionSymbol> Functions { get; } = [];
    }

    /// <summary>
    /// Pure-managed, zero-dependency multi-language symbol and call-site scanner.
    /// Supports C#, Python, TypeScript/JavaScript, Rust, and C/C++/CUDA/HIP.
    /// Masks comments and string literals while preserving line numbers so extracted
    /// declarations and call sites avoid false positives from text/comments.
    /// </summary>
    internal static partial class CodeLanguageScanner
    {
        public static readonly Dictionary<string, string> ExtensionToLanguage = new(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = "csharp",
            [".py"] = "python",
            [".ts"] = "typescript",
            [".tsx"] = "typescript",
            [".js"] = "javascript",
            [".jsx"] = "javascript",
            [".mjs"] = "javascript",
            [".cjs"] = "javascript",
            [".rs"] = "rust",
            [".c"] = "c",
            [".h"] = "cpp",
            [".cpp"] = "cpp",
            [".hpp"] = "cpp",
            [".cc"] = "cpp",
            [".hh"] = "cpp",
            [".cu"] = "cuda",
            [".cuh"] = "cuda",
            [".hip"] = "hip",
        };

        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
        {
            "if", "else", "for", "foreach", "while", "do", "switch", "case", "default",
            "try", "catch", "finally", "throw", "throws", "lock", "using", "return",
            "yield", "await", "async", "new", "delete", "typeof", "sizeof", "nameof",
            "alignof", "decltype", "static_cast", "dynamic_cast", "reinterpret_cast",
            "const_cast", "checked", "unchecked", "fixed", "in", "out", "ref", "where",
            "when", "match", "def", "fn", "func", "function", "class", "struct", "enum",
            "union", "trait", "impl", "interface", "record", "namespace", "import", "from",
            "export", "super", "this", "self", "base", "true", "false", "null", "nullptr",
            "None", "True", "False", "lambda", "with", "assert", "pass", "break", "continue",
            "and", "or", "not", "is", "as", "el", "elif", "except", "raise", "global",
            "nonlocal", "del", "let", "const", "var", "mut", "pub", "mod", "use", "crate",
            "extern", "void", "int", "uint", "long", "ulong", "short", "ushort", "byte",
            "sbyte", "float", "double", "decimal", "bool", "char", "string", "object",
            "dynamic", "auto", "void", "size_t", "int32_t", "int64_t", "uint32_t", "uint64_t",
            "i8", "i16", "i32", "i64", "u8", "u16", "u32", "u64", "f32", "f64", "usize", "isize",
            "Some", "Ok", "Err", "vec", "println", "eprintln", "format", "print", "len", "range",
            "str", "list", "dict", "set", "tuple", "type", "isinstance", "issubclass", "hasattr",
            "getattr", "setattr", "enumerate", "zip", "map", "filter", "sorted", "sum", "min", "max",
            "__global__", "__device__", "__host__", "__forceinline__", "__inline__", "inline",
            "virtual", "override", "static", "public", "private", "protected", "internal",
            "sealed", "abstract", "readonly", "const", "constexpr", "explicit", "operator",
            "requires", "get", "init", "add", "remove", "params", "stackalloc", "unsafe"
        };

        private static readonly HashSet<string> TypeNameIgnore = new(StringComparer.Ordinal)
        {
            "string", "String", "int", "Int32", "long", "Int64", "uint", "UInt32", "ulong", "UInt64",
            "short", "ushort", "byte", "sbyte", "float", "Single", "double", "Double", "decimal",
            "bool", "Boolean", "char", "Char", "object", "Object", "void", "Void", "var", "dynamic",
            "Task", "ValueTask", "List", "Dictionary", "HashSet", "Queue", "Stack", "Array",
            "Span", "ReadOnlySpan", "Memory", "ReadOnlyMemory", "IEnumerable", "IReadOnlyList",
            "IReadOnlyCollection", "IReadOnlyDictionary", "ICollection", "IList", "IDisposable",
            "IAsyncDisposable", "CancellationToken", "Exception", "ArgumentException",
            "ArgumentNullException", "ArgumentOutOfRangeException", "InvalidOperationException",
            "NotSupportedException", "FileNotFoundException", "IOException", "StringBuilder",
            "Self", "Vec", "Option", "Result", "Box", "Rc", "Arc", "String", "HashMap", "BTreeMap",
            "Promise", "Record", "Map", "Set", "Partial", "Required", "Readonly", "Pick", "Omit",
            "Any", "Unknown", "Never", "Number", "Boolean", "Date", "Error", "RegExp",
            "object", "int", "float", "bool", "str", "bytes", "list", "dict", "set", "tuple", "None",
            "Optional", "Union", "Callable", "Iterable", "Sequence", "Mapping", "Any",
            "std", "size_t", "ptrdiff_t", "nullptr_t"
        };

        public static string? DetectLanguage(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            return ExtensionToLanguage.TryGetValue(ext, out string? lang) ? lang : null;
        }

        public static ParsedFileSymbols Scan(string relativePath, string source, string language)
        {
            string normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
            string masked = MaskCommentsAndStrings(normalized, language);
            string[] rawLines = normalized.Split('\n');
            string[] maskedLines = masked.Split('\n');

            var file = new ParsedFileSymbols
            {
                RelativePath = relativePath.Replace('\\', '/'),
                Language = language,
                LineCount = rawLines.Length,
            };

            switch (language)
            {
                case "csharp":
                    ScanCSharp(file, rawLines, maskedLines);
                    break;
                case "python":
                    ScanPython(file, rawLines, maskedLines);
                    break;
                case "typescript":
                case "javascript":
                    ScanTypeScriptOrJavaScript(file, rawLines, maskedLines);
                    break;
                case "rust":
                    ScanRust(file, rawLines, maskedLines);
                    break;
                default:
                    ScanCppOrCuda(file, rawLines, maskedLines);
                    break;
            }

            return file;
        }

        private static string MaskCommentsAndStrings(string source, string language)
        {
            bool isPython = language == "python";
            bool isCSharp = language == "csharp";
            bool isRust = language == "rust";
            bool isJs = language is "typescript" or "javascript";

            char[] buf = source.ToCharArray();
            int n = buf.Length;
            int i = 0;

            void Blank(int idx)
            {
                if (buf[idx] != '\n') buf[idx] = ' ';
            }

            while (i < n)
            {
                char c = buf[i];
                char next = i + 1 < n ? buf[i + 1] : '\0';

                // Python line comment
                if (isPython && c == '#')
                {
                    while (i < n && buf[i] != '\n') { Blank(i); i++; }
                    continue;
                }

                // C-family line comment
                if (!isPython && c == '/' && next == '/')
                {
                    Blank(i); Blank(i + 1); i += 2;
                    while (i < n && buf[i] != '\n') { Blank(i); i++; }
                    continue;
                }

                // C-family block comment
                if (!isPython && c == '/' && next == '*')
                {
                    Blank(i); Blank(i + 1); i += 2;
                    while (i < n)
                    {
                        if (buf[i] == '*' && i + 1 < n && buf[i + 1] == '/')
                        {
                            Blank(i); Blank(i + 1); i += 2;
                            break;
                        }
                        Blank(i);
                        i++;
                    }
                    continue;
                }

                // C# / Python triple-quoted string literals
                if ((isCSharp || isPython) && (c == '"' || (isPython && c == '\'')) &&
                    i + 2 < n && buf[i + 1] == c && buf[i + 2] == c)
                {
                    char q = c;
                    Blank(i); Blank(i + 1); Blank(i + 2); i += 3;
                    while (i < n)
                    {
                        if (buf[i] == q && i + 2 < n && buf[i + 1] == q && buf[i + 2] == q)
                        {
                            Blank(i); Blank(i + 1); Blank(i + 2); i += 3;
                            break;
                        }
                        Blank(i);
                        i++;
                    }
                    continue;
                }

                // C# verbatim string @"..."
                if (isCSharp && c == '@' && next == '"')
                {
                    Blank(i); Blank(i + 1); i += 2;
                    while (i < n)
                    {
                        if (buf[i] == '"')
                        {
                            if (i + 1 < n && buf[i + 1] == '"')
                            {
                                Blank(i); Blank(i + 1); i += 2;
                                continue;
                            }
                            Blank(i); i++;
                            break;
                        }
                        Blank(i); i++;
                    }
                    continue;
                }

                // Rust lifetime like 'a vs char literal 'x'
                if (isRust && c == '\'')
                {
                    if (i + 2 < n && buf[i + 2] == '\'')
                    {
                        Blank(i); Blank(i + 1); Blank(i + 2); i += 3;
                        continue;
                    }
                    if (i + 3 < n && buf[i + 1] == '\\' && buf[i + 3] == '\'')
                    {
                        Blank(i); Blank(i + 1); Blank(i + 2); Blank(i + 3); i += 4;
                        continue;
                    }
                    i++;
                    continue;
                }

                // Standard single/double/template strings
                if (c == '"' || c == '\'' || (isJs && c == '`'))
                {
                    char quote = c;
                    Blank(i); i++;
                    while (i < n)
                    {
                        if (buf[i] == '\\' && i + 1 < n)
                        {
                            Blank(i); Blank(i + 1); i += 2;
                            continue;
                        }
                        if (buf[i] == quote)
                        {
                            Blank(i); i++;
                            break;
                        }
                        if (buf[i] == '\n' && !isJs && !isPython && quote != '`')
                        {
                            break;
                        }
                        Blank(i); i++;
                    }
                    continue;
                }

                i++;
            }

            return new string(buf);
        }

        private sealed record ScopeFrame(string Kind, string Name, int BraceDepth, object? Symbol);

        private static void ScanCSharp(ParsedFileSymbols file, string[] rawLines, string[] maskedLines)
        {
            var stack = new Stack<ScopeFrame>();
            int braceDepth = 0;

            for (int idx = 0; idx < maskedLines.Length; idx++)
            {
                int lineNo = idx + 1;
                string mLine = maskedLines[idx];
                string rLine = rawLines[idx].Trim();
                string trimmed = mLine.Trim();

                if (trimmed.Length > 0)
                {
                    // Collect using imports
                    Match um = CsUsingRegex().Match(trimmed);
                    if (um.Success && !trimmed.Contains('('))
                    {
                        string imp = um.Groups[1].Value.Trim();
                        if (imp.Length > 0) file.Imports.Add(imp);
                    }

                    // Namespace declaration
                    Match nm = CsNamespaceRegex().Match(trimmed);
                    if (nm.Success)
                    {
                        file.Namespace = nm.Groups[1].Value.Trim();
                    }

                    // Support single-line declarations like `public class Foo { public void Bar() { Baz(); } }`
                    string workTrimmed = trimmed;
                    string workRaw = rLine;
                    Match tm = CsTypeRegex().Match(workTrimmed);
                    if (tm.Success && !workTrimmed.StartsWith("where ", StringComparison.Ordinal))
                    {
                        string kind = tm.Groups[1].Value;
                        if (kind == "record struct" || kind == "record class") kind = "record";
                        string name = tm.Groups[2].Value;
                        string baseClause = tm.Groups[3].Value;
                        var typeSym = new ParsedTypeSymbol
                        {
                            Name = name,
                            Kind = kind,
                            Line = lineNo,
                            EndLine = lineNo,
                            Signature = TruncateSig(workRaw),
                        };
                        ParseBaseList(baseClause, typeSym.BaseTypes);
                        file.Types.Add(typeSym);

                        int openBracePos = workTrimmed.IndexOf('{');
                        if (openBracePos >= 0)
                        {
                            stack.Push(new ScopeFrame("type", name, braceDepth + 1, typeSym));
                            string afterOpen = workTrimmed[(openBracePos + 1)..].Trim();
                            string beforeAndOpen = workTrimmed[..(openBracePos + 1)];
                            braceDepth += CountChar(beforeAndOpen, '{') - CountChar(beforeAndOpen, '}');
                            if (afterOpen.Length > 0 && afterOpen != "}")
                            {
                                // Process inline member on the same line (preserving exact lineNo)
                                int inlineBodyOpen = afterOpen.IndexOf('{');
                                Match inlineMm = CsMethodRegex().Match(afterOpen);
                                if (inlineMm.Success && !Keywords.Contains(inlineMm.Groups[2].Value))
                                {
                                    string inlineFnName = inlineMm.Groups[2].Value;
                                    string inlineKind = string.Equals(inlineFnName, name, StringComparison.Ordinal) ? "constructor" : "method";
                                    var inlineFn = new ParsedFunctionSymbol
                                    {
                                        Name = inlineFnName,
                                        OwnerType = name,
                                        Kind = inlineKind,
                                        Line = lineNo,
                                        EndLine = lineNo,
                                        Signature = TruncateSig(afterOpen),
                                    };
                                    CollectTypeRefs(inlineMm.Groups[1].Value + " " + inlineMm.Groups[3].Value, inlineFn.ReferencedTypes);
                                    if (inlineBodyOpen >= 0)
                                    {
                                        string body = afterOpen[(inlineBodyOpen + 1)..];
                                        CollectCalls(body, inlineFn.CalledIdentifiers, inlineFn.Name);
                                        CollectTypeRefs(body, inlineFn.ReferencedTypes);
                                    }
                                    else if (afterOpen.Contains("=>", StringComparison.Ordinal))
                                    {
                                        string expr = afterOpen[(afterOpen.IndexOf("=>", StringComparison.Ordinal) + 2)..];
                                        CollectCalls(expr, inlineFn.CalledIdentifiers, inlineFn.Name);
                                        CollectTypeRefs(expr, inlineFn.ReferencedTypes);
                                    }
                                    file.Functions.Add(inlineFn);
                                }
                            }
                            braceDepth = Math.Max(0, braceDepth + CountChar(afterOpen, '{') - CountChar(afterOpen, '}'));
                            ClosePoppedFrames(stack, braceDepth, lineNo);
                            continue;
                        }
                        stack.Push(new ScopeFrame("pending_type", name, braceDepth + 1, typeSym));
                    }
                    else
                    {
                        // Method/constructor declaration inside a type
                        string? ownerType = CurrentTypeName(stack);
                        if (ownerType is not null && !IsInFunction(stack))
                        {
                            Match mm = CsMethodRegex().Match(workTrimmed);
                            if (mm.Success)
                            {
                                string fnName = mm.Groups[2].Value;
                                bool isControl = Keywords.Contains(fnName);
                                bool looksLikeAttr = workTrimmed.StartsWith('[');
                                bool isDelegate = workTrimmed.Contains(" delegate ", StringComparison.Ordinal);
                                bool endsWithSemi = workTrimmed.EndsWith(';') && !workTrimmed.Contains("=>", StringComparison.Ordinal);
                                if (!isControl && !looksLikeAttr && !isDelegate && !endsWithSemi &&
                                    !workTrimmed.StartsWith("new ", StringComparison.Ordinal))
                                {
                                    string kind = string.Equals(fnName, ownerType, StringComparison.Ordinal) ? "constructor" : "method";
                                    var fnSym = new ParsedFunctionSymbol
                                    {
                                        Name = fnName,
                                        OwnerType = ownerType,
                                        Kind = kind,
                                        Line = lineNo,
                                        EndLine = lineNo,
                                        Signature = TruncateSig(workRaw),
                                    };
                                    CollectTypeRefs(mm.Groups[1].Value + " " + mm.Groups[3].Value, fnSym.ReferencedTypes);
                                    file.Functions.Add(fnSym);

                                    if (workTrimmed.Contains("=>", StringComparison.Ordinal))
                                    {
                                        string expr = workTrimmed[(workTrimmed.IndexOf("=>", StringComparison.Ordinal) + 2)..];
                                        CollectCalls(expr, fnSym.CalledIdentifiers, fnSym.Name);
                                        CollectTypeRefs(expr, fnSym.ReferencedTypes);
                                    }
                                    else if (mLine.Contains('{'))
                                    {
                                        int bodyStart = workTrimmed.IndexOf('{');
                                        if (bodyStart >= 0 && bodyStart + 1 < workTrimmed.Length)
                                        {
                                            string inlineBody = workTrimmed[(bodyStart + 1)..];
                                            CollectCalls(inlineBody, fnSym.CalledIdentifiers, fnSym.Name);
                                            CollectTypeRefs(inlineBody, fnSym.ReferencedTypes);
                                        }
                                        stack.Push(new ScopeFrame("fn", fnName, braceDepth + 1, fnSym));
                                    }
                                    else
                                    {
                                        stack.Push(new ScopeFrame("pending_fn", fnName, braceDepth + 1, fnSym));
                                    }
                                }
                            }
                        }

                        // Record call sites / type refs inside active function
                        ParsedFunctionSymbol? activeFn = CurrentFunction(stack);
                        if (activeFn is not null && activeFn.Line != lineNo)
                        {
                            CollectCalls(mLine, activeFn.CalledIdentifiers, activeFn.Name);
                            CollectTypeRefs(mLine, activeFn.ReferencedTypes);
                        }
                    }
                }

                // Update brace depth and resolve pending scopes
                int opens = CountChar(mLine, '{');
                int closes = CountChar(mLine, '}');
                if (opens > 0)
                {
                    PromotePendingFrames(stack, braceDepth + 1);
                }
                braceDepth = Math.Max(0, braceDepth + opens - closes);
                ClosePoppedFrames(stack, braceDepth, lineNo);
            }
            CloseAllFrames(stack, maskedLines.Length);
        }

        private static void ScanPython(ParsedFileSymbols file, string[] rawLines, string[] maskedLines)
        {
            var stack = new Stack<(string Kind, string Name, int Indent, object Symbol)>();

            for (int idx = 0; idx < maskedLines.Length; idx++)
            {
                int lineNo = idx + 1;
                string mLine = maskedLines[idx];
                string trimmed = mLine.Trim();
                if (trimmed.Length == 0) continue;

                int indent = CountLeadingIndent(mLine);

                // Pop scopes whose indent is >= current indent
                while (stack.Count > 0 && indent <= stack.Peek().Indent)
                {
                    var top = stack.Pop();
                    SetEndLine(top.Symbol, Math.Max(lineNo - 1, GetStartLine(top.Symbol)));
                }

                Match impM = PyImportRegex().Match(trimmed);
                if (impM.Success)
                {
                    string mod = impM.Groups[1].Value.Trim();
                    if (mod.Length > 0) file.Imports.Add(mod);
                    continue;
                }

                Match clsM = PyClassRegex().Match(trimmed);
                if (clsM.Success)
                {
                    string name = clsM.Groups[1].Value;
                    string bases = clsM.Groups[2].Value;
                    var typeSym = new ParsedTypeSymbol
                    {
                        Name = name,
                        Kind = "class",
                        Line = lineNo,
                        EndLine = lineNo,
                        Signature = TruncateSig(rawLines[idx].Trim()),
                    };
                    ParseBaseList(bases, typeSym.BaseTypes);
                    file.Types.Add(typeSym);
                    stack.Push(("type", name, indent, typeSym));
                    continue;
                }

                Match defM = PyDefRegex().Match(trimmed);
                if (defM.Success)
                {
                    string fnName = defM.Groups[1].Value;
                    string owner = stack.FirstOrDefault(static s => s.Kind == "type").Name ?? string.Empty;
                    var fnSym = new ParsedFunctionSymbol
                    {
                        Name = fnName,
                        OwnerType = owner,
                        Kind = owner.Length > 0 ? "method" : "function",
                        Line = lineNo,
                        EndLine = lineNo,
                        Signature = TruncateSig(rawLines[idx].Trim()),
                    };
                    CollectTypeRefs(defM.Groups[2].Value, fnSym.ReferencedTypes);
                    file.Functions.Add(fnSym);
                    stack.Push(("fn", fnName, indent, fnSym));
                    continue;
                }

                var activeFn = stack.FirstOrDefault(static s => s.Kind == "fn").Symbol as ParsedFunctionSymbol;
                if (activeFn is not null)
                {
                    CollectCalls(mLine, activeFn.CalledIdentifiers, activeFn.Name);
                    CollectTypeRefs(mLine, activeFn.ReferencedTypes);
                }
            }

            while (stack.Count > 0)
            {
                var top = stack.Pop();
                SetEndLine(top.Symbol, maskedLines.Length);
            }
        }

        private static void ScanTypeScriptOrJavaScript(ParsedFileSymbols file, string[] rawLines, string[] maskedLines)
        {
            var stack = new Stack<ScopeFrame>();
            int braceDepth = 0;

            for (int idx = 0; idx < maskedLines.Length; idx++)
            {
                int lineNo = idx + 1;
                string mLine = maskedLines[idx];
                string rLine = rawLines[idx].Trim();
                string trimmed = mLine.Trim();

                if (trimmed.Length > 0)
                {
                    Match impM = JsImportRegex().Match(rLine);
                    if (impM.Success)
                    {
                        string imp = impM.Groups[1].Value.Trim();
                        if (imp.Length > 0) file.Imports.Add(imp);
                    }

                    Match tm = JsTypeRegex().Match(trimmed);
                    if (tm.Success)
                    {
                        string kind = tm.Groups[1].Value;
                        string name = tm.Groups[2].Value;
                        string baseClause = tm.Groups[3].Value;
                        var typeSym = new ParsedTypeSymbol
                        {
                            Name = name,
                            Kind = kind,
                            Line = lineNo,
                            EndLine = lineNo,
                            Signature = TruncateSig(rLine),
                        };
                        ParseBaseList(baseClause.Replace("extends", ",", StringComparison.Ordinal).Replace("implements", ",", StringComparison.Ordinal), typeSym.BaseTypes);
                        file.Types.Add(typeSym);
                        if (mLine.Contains('{'))
                        {
                            stack.Push(new ScopeFrame("type", name, braceDepth + 1, typeSym));
                        }
                    }
                    else
                    {
                        Match fm = JsFunctionRegex().Match(trimmed);
                        string? ownerType = CurrentTypeName(stack);
                        if (fm.Success)
                        {
                            string fnName = fm.Groups[1].Value;
                            if (!Keywords.Contains(fnName))
                            {
                                var fnSym = new ParsedFunctionSymbol
                                {
                                    Name = fnName,
                                    OwnerType = ownerType ?? string.Empty,
                                    Kind = ownerType is not null ? "method" : "function",
                                    Line = lineNo,
                                    EndLine = lineNo,
                                    Signature = TruncateSig(rLine),
                                };
                                file.Functions.Add(fnSym);
                                if (mLine.Contains('{'))
                                    stack.Push(new ScopeFrame("fn", fnName, braceDepth + 1, fnSym));
                            }
                        }
                        else if (ownerType is not null && !IsInFunction(stack))
                        {
                            Match mm = JsMethodRegex().Match(trimmed);
                            if (mm.Success)
                            {
                                string fnName = mm.Groups[1].Value;
                                if (!Keywords.Contains(fnName))
                                {
                                    var fnSym = new ParsedFunctionSymbol
                                    {
                                        Name = fnName,
                                        OwnerType = ownerType,
                                        Kind = fnName == "constructor" ? "constructor" : "method",
                                        Line = lineNo,
                                        EndLine = lineNo,
                                        Signature = TruncateSig(rLine),
                                    };
                                    file.Functions.Add(fnSym);
                                    if (mLine.Contains('{'))
                                        stack.Push(new ScopeFrame("fn", fnName, braceDepth + 1, fnSym));
                                }
                            }
                        }

                        ParsedFunctionSymbol? activeFn = CurrentFunction(stack);
                        if (activeFn is not null && activeFn.Line != lineNo)
                        {
                            CollectCalls(mLine, activeFn.CalledIdentifiers, activeFn.Name);
                            CollectTypeRefs(mLine, activeFn.ReferencedTypes);
                        }
                    }
                }

                int opens = CountChar(mLine, '{');
                int closes = CountChar(mLine, '}');
                if (opens > 0) PromotePendingFrames(stack, braceDepth + 1);
                braceDepth = Math.Max(0, braceDepth + opens - closes);
                ClosePoppedFrames(stack, braceDepth, lineNo);
            }
            CloseAllFrames(stack, maskedLines.Length);
        }

        private static void ScanRust(ParsedFileSymbols file, string[] rawLines, string[] maskedLines)
        {
            var stack = new Stack<ScopeFrame>();
            var typeLookup = new Dictionary<string, ParsedTypeSymbol>(StringComparer.Ordinal);
            int braceDepth = 0;

            for (int idx = 0; idx < maskedLines.Length; idx++)
            {
                int lineNo = idx + 1;
                string mLine = maskedLines[idx];
                string rLine = rawLines[idx].Trim();
                string trimmed = mLine.Trim();

                if (trimmed.Length > 0)
                {
                    Match um = RustUseRegex().Match(trimmed);
                    if (um.Success)
                    {
                        file.Imports.Add(um.Groups[1].Value.Trim());
                    }

                    Match tm = RustTypeRegex().Match(trimmed);
                    if (tm.Success)
                    {
                        string kind = tm.Groups[1].Value;
                        string name = tm.Groups[2].Value;
                        var typeSym = new ParsedTypeSymbol
                        {
                            Name = name,
                            Kind = kind,
                            Line = lineNo,
                            EndLine = lineNo,
                            Signature = TruncateSig(rLine),
                        };
                        file.Types.Add(typeSym);
                        typeLookup[name] = typeSym;
                        if (mLine.Contains('{'))
                            stack.Push(new ScopeFrame("type", name, braceDepth + 1, typeSym));
                    }
                    else if (RustImplRegex().Match(trimmed) is { Success: true } im)
                    {
                        string traitOrType = im.Groups[1].Value;
                        string forType = im.Groups[2].Value;
                        string targetType = forType.Length > 0 ? forType : traitOrType;
                        if (forType.Length > 0 && typeLookup.TryGetValue(forType, out var existing))
                        {
                            existing.BaseTypes.Add(traitOrType);
                        }
                        else if (forType.Length > 0)
                        {
                            var stub = new ParsedTypeSymbol
                            {
                                Name = forType,
                                Kind = "struct",
                                Line = lineNo,
                                EndLine = lineNo,
                                Signature = TruncateSig(rLine),
                            };
                            stub.BaseTypes.Add(traitOrType);
                            file.Types.Add(stub);
                            typeLookup[forType] = stub;
                        }
                        if (mLine.Contains('{'))
                            stack.Push(new ScopeFrame("type", targetType, braceDepth + 1, typeLookup.GetValueOrDefault(targetType)));
                    }
                    else if (RustFnRegex().Match(trimmed) is { Success: true } fm)
                    {
                        string fnName = fm.Groups[1].Value;
                        string owner = CurrentTypeName(stack) ?? string.Empty;
                        var fnSym = new ParsedFunctionSymbol
                        {
                            Name = fnName,
                            OwnerType = owner,
                            Kind = owner.Length > 0 ? "method" : "function",
                            Line = lineNo,
                            EndLine = lineNo,
                            Signature = TruncateSig(rLine),
                        };
                        CollectTypeRefs(fm.Groups[2].Value, fnSym.ReferencedTypes);
                        file.Functions.Add(fnSym);
                        if (mLine.Contains('{'))
                            stack.Push(new ScopeFrame("fn", fnName, braceDepth + 1, fnSym));
                    }
                    else
                    {
                        ParsedFunctionSymbol? activeFn = CurrentFunction(stack);
                        if (activeFn is not null)
                        {
                            CollectCalls(mLine, activeFn.CalledIdentifiers, activeFn.Name);
                            CollectTypeRefs(mLine, activeFn.ReferencedTypes);
                        }
                    }
                }

                int opens = CountChar(mLine, '{');
                int closes = CountChar(mLine, '}');
                if (opens > 0) PromotePendingFrames(stack, braceDepth + 1);
                braceDepth = Math.Max(0, braceDepth + opens - closes);
                ClosePoppedFrames(stack, braceDepth, lineNo);
            }
            CloseAllFrames(stack, maskedLines.Length);
        }

        private static void ScanCppOrCuda(ParsedFileSymbols file, string[] rawLines, string[] maskedLines)
        {
            var stack = new Stack<ScopeFrame>();
            int braceDepth = 0;

            for (int idx = 0; idx < maskedLines.Length; idx++)
            {
                int lineNo = idx + 1;
                string mLine = maskedLines[idx];
                string rLine = rawLines[idx].Trim();
                string trimmed = mLine.Trim();

                if (trimmed.Length > 0)
                {
                    Match incM = CppIncludeRegex().Match(rLine);
                    if (incM.Success)
                    {
                        file.Imports.Add(incM.Groups[1].Value.Trim());
                        continue;
                    }

                    Match nsM = CppNamespaceRegex().Match(trimmed);
                    if (nsM.Success && file.Namespace.Length == 0)
                    {
                        file.Namespace = nsM.Groups[1].Value.Trim();
                    }

                    Match tm = CppTypeRegex().Match(trimmed);
                    if (tm.Success && !trimmed.EndsWith(';'))
                    {
                        string kind = tm.Groups[1].Value;
                        string name = tm.Groups[2].Value;
                        var typeSym = new ParsedTypeSymbol
                        {
                            Name = name,
                            Kind = kind,
                            Line = lineNo,
                            EndLine = lineNo,
                            Signature = TruncateSig(rLine),
                        };
                        ParseBaseList(tm.Groups[3].Value, typeSym.BaseTypes);
                        file.Types.Add(typeSym);
                        if (mLine.Contains('{'))
                            stack.Push(new ScopeFrame("type", name, braceDepth + 1, typeSym));
                    }
                    else if (!IsInFunction(stack) && CppFuncRegex().Match(trimmed) is { Success: true } fm)
                    {
                        string qualName = fm.Groups[1].Value;
                        string owner = CurrentTypeName(stack) ?? string.Empty;
                        string fnName = qualName;
                        int sep = qualName.LastIndexOf("::", StringComparison.Ordinal);
                        if (sep >= 0)
                        {
                            owner = qualName[..sep];
                            fnName = qualName[(sep + 2)..];
                        }

                        bool isKernel = rLine.Contains("__global__", StringComparison.Ordinal);
                        bool endsSemi = trimmed.EndsWith(';');
                        if (!Keywords.Contains(fnName) && !endsSemi)
                        {
                            var fnSym = new ParsedFunctionSymbol
                            {
                                Name = fnName,
                                OwnerType = owner,
                                Kind = isKernel ? "kernel" : (owner.Length > 0 ? "method" : "function"),
                                Line = lineNo,
                                EndLine = lineNo,
                                Signature = TruncateSig(rLine),
                            };
                            CollectTypeRefs(fm.Groups[2].Value, fnSym.ReferencedTypes);
                            file.Functions.Add(fnSym);
                            if (mLine.Contains('{'))
                                stack.Push(new ScopeFrame("fn", fnName, braceDepth + 1, fnSym));
                            else
                                stack.Push(new ScopeFrame("pending_fn", fnName, braceDepth + 1, fnSym));
                        }
                    }

                    ParsedFunctionSymbol? activeFn = CurrentFunction(stack);
                    if (activeFn is not null && activeFn.Line != lineNo)
                    {
                        CollectCalls(mLine, activeFn.CalledIdentifiers, activeFn.Name);
                        CollectCudaLaunches(mLine, activeFn.CalledIdentifiers);
                        CollectTypeRefs(mLine, activeFn.ReferencedTypes);
                    }
                }

                int opens = CountChar(mLine, '{');
                int closes = CountChar(mLine, '}');
                if (opens > 0) PromotePendingFrames(stack, braceDepth + 1);
                braceDepth = Math.Max(0, braceDepth + opens - closes);
                ClosePoppedFrames(stack, braceDepth, lineNo);
            }
            CloseAllFrames(stack, maskedLines.Length);
        }

        private static void CollectCalls(string text, HashSet<string> target, string selfName)
        {
            foreach (Match m in CallSiteRegex().Matches(text))
            {
                string id = m.Groups[1].Value;
                if (id.Length <= 1 || Keywords.Contains(id) || string.Equals(id, selfName, StringComparison.Ordinal))
                    continue;
                target.Add(id);
            }
        }

        private static void CollectCudaLaunches(string text, HashSet<string> target)
        {
            foreach (Match m in CudaLaunchRegex().Matches(text))
            {
                string id = m.Groups[1].Value;
                if (id.Length > 1 && !Keywords.Contains(id))
                    target.Add(id);
            }
        }

        private static void CollectTypeRefs(string text, HashSet<string> target)
        {
            foreach (Match m in TypeRefRegex().Matches(text))
            {
                string id = m.Groups[1].Value;
                if (id.Length <= 2 || !char.IsUpper(id[0]) || Keywords.Contains(id) || TypeNameIgnore.Contains(id))
                    continue;
                target.Add(id);
            }
        }

        private static void ParseBaseList(string raw, List<string> output)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = part.Trim();
                // Strip C++ access specifiers
                foreach (string spec in new[] { "public ", "private ", "protected ", "virtual " })
                {
                    if (clean.StartsWith(spec, StringComparison.Ordinal))
                        clean = clean[spec.Length..].Trim();
                }
                int generic = clean.IndexOf('<');
                if (generic >= 0) clean = clean[..generic].Trim();
                int paren = clean.IndexOf('(');
                if (paren >= 0) clean = clean[..paren].Trim();
                int dot = clean.LastIndexOf('.');
                if (dot >= 0) clean = clean[(dot + 1)..].Trim();
                int col = clean.LastIndexOf("::", StringComparison.Ordinal);
                if (col >= 0) clean = clean[(col + 2)..].Trim();
                if (clean.Length > 0 && clean.All(c => char.IsLetterOrDigit(c) || c == '_'))
                {
                    output.Add(clean);
                }
            }
        }

        private static string? CurrentTypeName(Stack<ScopeFrame> stack)
        {
            foreach (var frame in stack)
            {
                if (frame.Kind is "type" or "pending_type")
                    return frame.Name;
            }
            return null;
        }

        private static bool IsInFunction(Stack<ScopeFrame> stack)
        {
            foreach (var frame in stack)
            {
                if (frame.Kind is "fn" or "pending_fn") return true;
            }
            return false;
        }

        private static ParsedFunctionSymbol? CurrentFunction(Stack<ScopeFrame> stack)
        {
            foreach (var frame in stack)
            {
                if (frame.Kind == "fn") return frame.Symbol as ParsedFunctionSymbol;
            }
            return null;
        }

        private static void PromotePendingFrames(Stack<ScopeFrame> stack, int newDepth)
        {
            if (stack.Count == 0) return;
            var temp = new List<ScopeFrame>(stack.Count);
            while (stack.Count > 0) temp.Add(stack.Pop());
            temp.Reverse();
            foreach (var f in temp)
            {
                if (f.Kind == "pending_type")
                    stack.Push(f with { Kind = "type", BraceDepth = newDepth });
                else if (f.Kind == "pending_fn")
                    stack.Push(f with { Kind = "fn", BraceDepth = newDepth });
                else
                    stack.Push(f);
            }
        }

        private static void ClosePoppedFrames(Stack<ScopeFrame> stack, int braceDepth, int lineNo)
        {
            while (stack.Count > 0 && stack.Peek().Kind is "type" or "fn" && braceDepth < stack.Peek().BraceDepth)
            {
                var popped = stack.Pop();
                if (popped.Symbol is not null)
                    SetEndLine(popped.Symbol, lineNo);
            }
        }

        private static void CloseAllFrames(Stack<ScopeFrame> stack, int lastLine)
        {
            while (stack.Count > 0)
            {
                var popped = stack.Pop();
                if (popped.Symbol is not null)
                    SetEndLine(popped.Symbol, Math.Max(lastLine, GetStartLine(popped.Symbol)));
            }
        }

        private static int GetStartLine(object sym) => sym switch
        {
            ParsedTypeSymbol t => t.Line,
            ParsedFunctionSymbol f => f.Line,
            _ => 1,
        };

        private static void SetEndLine(object sym, int endLine)
        {
            switch (sym)
            {
                case ParsedTypeSymbol t:
                    t.EndLine = endLine;
                    break;
                case ParsedFunctionSymbol f:
                    f.EndLine = endLine;
                    break;
            }
        }

        private static int CountLeadingIndent(string line)
        {
            int count = 0;
            foreach (char c in line)
            {
                if (c == ' ') count++;
                else if (c == '\t') count += 4;
                else break;
            }
            return count;
        }

        private static int CountChar(string s, char target)
        {
            int c = 0;
            foreach (char ch in s)
            {
                if (ch == target) c++;
            }
            return c;
        }

        private static string TruncateSig(string line)
        {
            string s = line.Trim();
            int brace = s.IndexOf('{');
            if (brace > 0) s = s[..brace].TrimEnd();
            return s.Length > 140 ? s[..137] + "..." : s;
        }

        [GeneratedRegex(@"^using\s+(?:static\s+)?([A-Za-z_][A-Za-z0-9_\.]*)\s*;")]
        private static partial Regex CsUsingRegex();

        [GeneratedRegex(@"^namespace\s+([A-Za-z_][A-Za-z0-9_\.]*)")]
        private static partial Regex CsNamespaceRegex();

        [GeneratedRegex(@"(?:^|\s)(class|interface|struct|enum|record struct|record class|record)\s+([A-Za-z_][A-Za-z0-9_]*)(?:<[^>{]+>)?(?:\s*\([^)]*\))?(?:\s*:\s*([^{;]+))?")]
        private static partial Regex CsTypeRegex();

        [GeneratedRegex(@"^(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|new|unsafe|extern|partial)\s+)*([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)(?:<[^>]+>)?\s*\(([^)]*)\)")]
        private static partial Regex CsMethodRegex();

        [GeneratedRegex(@"^(?:from\s+([A-Za-z0-9_\.]+)\s+import\s+|import\s+([A-Za-z0-9_\.]+))")]
        private static partial Regex PyImportRegex();

        [GeneratedRegex(@"^class\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\(([^)]*)\))?\s*:")]
        private static partial Regex PyClassRegex();

        [GeneratedRegex(@"^(?:async\s+)?def\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)")]
        private static partial Regex PyDefRegex();

        [GeneratedRegex(@"^(?:import|export)\s+.*?from\s+['""]([^'""]+)['""]")]
        private static partial Regex JsImportRegex();

        [GeneratedRegex(@"^(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(class|interface|type|enum)\s+([A-Za-z_][A-Za-z0-9_]*)(?:<[^>]+>)?(?:\s+([^{=]+))?")]
        private static partial Regex JsTypeRegex();

        [GeneratedRegex(@"^(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>]+>)?\s*\(")]
        private static partial Regex JsFunctionRegex();

        [GeneratedRegex(@"^(?:(?:public|private|protected|static|async|override|readonly|get|set)\s+)*([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>]+>)?\s*\([^)]*\)\s*(?::\s*[^{]+)?\{")]
        private static partial Regex JsMethodRegex();

        [GeneratedRegex(@"^(?:pub(?:\([^)]+\))?\s+)?use\s+([^;]+);")]
        private static partial Regex RustUseRegex();

        [GeneratedRegex(@"^(?:pub(?:\([^)]+\))?\s+)?(struct|enum|trait)\s+([A-Za-z_][A-Za-z0-9_]*)")]
        private static partial Regex RustTypeRegex();

        [GeneratedRegex(@"^impl(?:<[^>]+>)?\s+([A-Za-z_][A-Za-z0-9_]*)(?:<[^>]+>)?(?:\s+for\s+([A-Za-z_][A-Za-z0-9_]*))?")]
        private static partial Regex RustImplRegex();

        [GeneratedRegex(@"^(?:pub(?:\([^)]+\))?\s+)?(?:async\s+)?(?:unsafe\s+)?(?:const\s+)?fn\s+([A-Za-z_][A-Za-z0-9_]*)(?:<[^>]+>)?\s*\(([^)]*)\)")]
        private static partial Regex RustFnRegex();

        [GeneratedRegex(@"^#\s*include\s+[<""]([^"">]+)["">]")]
        private static partial Regex CppIncludeRegex();

        [GeneratedRegex(@"^namespace\s+([A-Za-z_][A-Za-z0-9_:]*)")]
        private static partial Regex CppNamespaceRegex();

        [GeneratedRegex(@"^(?:template\s*<[^>]+>\s*)?(class|struct|enum)\s+(?:alignas\([^)]+\)\s+)?([A-Za-z_][A-Za-z0-9_]*)(?:\s*final)?(?:\s*:\s*([^{;]+))?")]
        private static partial Regex CppTypeRegex();

        [GeneratedRegex(@"^(?:(?:__global__|__device__|__host__|__forceinline__|__inline__|inline|static|virtual|constexpr|explicit|extern|const)\s+)*[A-Za-z_][A-Za-z0-9_:<>,\s\*&]*\s+([A-Za-z_][A-Za-z0-9_:]*)\s*\(([^)]*)\)")]
        private static partial Regex CppFuncRegex();

        [GeneratedRegex(@"\b([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^<>;()]+>)?\s*\(")]
        private static partial Regex CallSiteRegex();

        [GeneratedRegex(@"\b([A-Za-z_][A-Za-z0-9_]*)\s*<<<")]
        private static partial Regex CudaLaunchRegex();

        [GeneratedRegex(@"\b([A-Z][A-Za-z0-9_]{2,})\b")]
        private static partial Regex TypeRefRegex();
    }
}
