using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using Glacier.Graph.CodeGraph;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Glacier.Graph.Roslyn
{
    public sealed record RoslynAnalysisResult(
        string SourceRoot,
        List<SemanticEdgeOverride> Edges,
        HashSet<string> ResolvedCallers,
        int FilesAnalyzed,
        int DiagnosticsCount);

    /// <summary>
    /// Roslyn-backed semantic resolver for C# interface dispatches, extension methods,
    /// overloaded constructors, method calls, and inheritance/interface implementation edges.
    /// </summary>
    public static class RoslynSemanticAnalyzer
    {
        private static readonly HashSet<string> ExcludedDirs = new(CodeGraphIndexOptions.DefaultExcludedDirectories, StringComparer.OrdinalIgnoreCase);

        public static RoslynAnalysisResult AnalyzePath(
            string targetPath,
            string? workspaceRoot = null,
            IEnumerable<string>? extraReferences = null,
            int maxFiles = 10_000)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
            string fullTarget = Path.GetFullPath(targetPath);
            string fullRoot;
            var csFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var defines = new HashSet<string>(StringComparer.Ordinal);

            if (File.Exists(fullTarget) && fullTarget.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                string projDir = Path.GetDirectoryName(fullTarget) ?? Environment.CurrentDirectory;
                fullRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? Path.GetFullPath(workspaceRoot) : projDir;
                var visitedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectProjectSources(fullTarget, visitedProjects, csFiles, defines, maxFiles);
            }
            else if (Directory.Exists(fullTarget))
            {
                fullRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? Path.GetFullPath(workspaceRoot) : fullTarget;
                CollectDirectorySources(fullTarget, csFiles, maxFiles);
            }
            else
            {
                throw new FileNotFoundException($"Target path not found: '{fullTarget}'.");
            }

            var parseOptions = CSharpParseOptions.Default
                .WithLanguageVersion(LanguageVersion.Preview)
                .WithPreprocessorSymbols(defines);

            var syntaxTrees = new List<SyntaxTree>(csFiles.Count);
            var treePaths = new Dictionary<SyntaxTree, string>();
            foreach (string file in csFiles.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                string text;
                try { text = File.ReadAllText(file, Encoding.UTF8); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                SyntaxTree tree = CSharpSyntaxTree.ParseText(text, parseOptions, path: file);
                syntaxTrees.Add(tree);
                treePaths[tree] = file;
            }

            var references = LoadFrameworkReferences(extraReferences);
            var compilation = CSharpCompilation.Create(
                assemblyName: "Glacier.CodeGraph.RoslynAnalysis",
                syntaxTrees: syntaxTrees,
                references: references,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

            // Index interface member -> concrete implementing method(s) inside this compilation
            var interfaceImpls = BuildInterfaceImplementationIndex(compilation);

            var edges = new List<SemanticEdgeOverride>();
            var edgeDedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolvedCallers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void EmitEdge(SemanticEdgeOverride edge)
            {
                string key = $"{edge.SourceFile}|{edge.SourceOwner}|{edge.SourceName}|{edge.SourceLine}|{edge.Relation}|{edge.TargetFile}|{edge.TargetOwner}|{edge.TargetName}|{edge.TargetLine}";
                if (edgeDedup.Add(key))
                {
                    edges.Add(edge);
                }
            }

            string RelPath(string absolutePath)
            {
                try
                {
                    string rel = Path.GetRelativePath(fullRoot, absolutePath).Replace('\\', '/');
                    return rel.StartsWith("..", StringComparison.Ordinal) ? absolutePath.Replace('\\', '/') : rel;
                }
                catch
                {
                    return absolutePath.Replace('\\', '/');
                }
            }

            bool TryGetSourceLocation(ISymbol sym, out string relFile, out int line)
            {
                relFile = string.Empty;
                line = 0;
                foreach (Location loc in sym.Locations)
                {
                    if (!loc.IsInSource || loc.SourceTree is null) continue;
                    string path = loc.SourceTree.FilePath;
                    if (string.IsNullOrEmpty(path)) continue;
                    relFile = RelPath(path);
                    line = loc.GetLineSpan().StartLinePosition.Line + 1;
                    return true;
                }
                return false;
            }

            string FormatSymbolKind(ISymbol sym) => sym switch
            {
                IMethodSymbol m when m.MethodKind == MethodKind.Constructor => "constructor",
                IMethodSymbol => "method",
                INamedTypeSymbol t => t.TypeKind switch
                {
                    TypeKind.Interface => "interface",
                    TypeKind.Struct => t.IsRecord ? "record" : "struct",
                    TypeKind.Enum => "enum",
                    _ => t.IsRecord ? "record" : "class",
                },
                _ => "method",
            };

            string FormatSignature(ISymbol sym) => sym switch
            {
                IMethodSymbol m => m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                INamedTypeSymbol t => t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                _ => sym.Name,
            };

            void EmitMethodEdge(IMethodSymbol caller, IMethodSymbol rawTarget, string dispatchKind)
            {
                IMethodSymbol target = rawTarget.ReducedFrom ?? rawTarget;
                target = target.OriginalDefinition;

                if (!TryGetSourceLocation(caller, out string srcFile, out int srcLine)) return;
                if (!TryGetSourceLocation(target, out string dstFile, out int dstLine)) return;

                string srcOwner = caller.ContainingType?.Name ?? string.Empty;
                string srcName = caller.MethodKind == MethodKind.Constructor ? srcOwner : caller.Name;
                string dstOwner = target.ContainingType?.Name ?? string.Empty;
                string dstName = target.MethodKind == MethodKind.Constructor ? dstOwner : target.Name;

                EmitEdge(new SemanticEdgeOverride(
                    srcFile, srcOwner, srcName, srcLine,
                    dstFile, dstOwner, dstName, dstLine,
                    FormatSymbolKind(target),
                    FormatSignature(target),
                    CodeGraphRelation.Calls,
                    dispatchKind));

                // For interface dispatch, also emit concrete implementation edges found in the compilation
                if (target.ContainingType?.TypeKind == TypeKind.Interface &&
                    interfaceImpls.TryGetValue(target, out var impls))
                {
                    foreach (IMethodSymbol impl in impls)
                    {
                        if (!TryGetSourceLocation(impl, out string implFile, out int implLine)) continue;
                        string implOwner = impl.ContainingType?.Name ?? string.Empty;
                        EmitEdge(new SemanticEdgeOverride(
                            srcFile, srcOwner, srcName, srcLine,
                            implFile, implOwner, impl.Name, implLine,
                            FormatSymbolKind(impl),
                            FormatSignature(impl),
                            CodeGraphRelation.Calls,
                            "interface"));
                    }
                }
            }

            foreach (SyntaxTree tree in syntaxTrees)
            {
                SemanticModel model = compilation.GetSemanticModel(tree);
                SyntaxNode root = tree.GetRoot();

                // 1. Inheritance & interface implementation edges
                foreach (TypeDeclarationSyntax typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(typeDecl) is not INamedTypeSymbol typeSym) continue;
                    if (!TryGetSourceLocation(typeSym, out string srcFile, out int srcLine)) continue;

                    if (typeSym.BaseType is { } baseType && baseType.SpecialType != SpecialType.System_Object &&
                        baseType.SpecialType != SpecialType.System_ValueType && baseType.SpecialType != SpecialType.System_Enum &&
                        TryGetSourceLocation(baseType.OriginalDefinition, out string baseFile, out int baseLine))
                    {
                        EmitEdge(new SemanticEdgeOverride(
                            srcFile, typeSym.ContainingNamespace?.ToDisplayString() ?? string.Empty, typeSym.Name, srcLine,
                            baseFile, baseType.OriginalDefinition.ContainingNamespace?.ToDisplayString() ?? string.Empty, baseType.Name, baseLine,
                            FormatSymbolKind(baseType), FormatSignature(baseType),
                            CodeGraphRelation.Inherits, "inheritance"));
                    }

                    foreach (INamedTypeSymbol iface in typeSym.Interfaces)
                    {
                        if (!TryGetSourceLocation(iface.OriginalDefinition, out string ifaceFile, out int ifaceLine)) continue;
                        EmitEdge(new SemanticEdgeOverride(
                            srcFile, typeSym.ContainingNamespace?.ToDisplayString() ?? string.Empty, typeSym.Name, srcLine,
                            ifaceFile, iface.OriginalDefinition.ContainingNamespace?.ToDisplayString() ?? string.Empty, iface.Name, ifaceLine,
                            "interface", FormatSignature(iface),
                            CodeGraphRelation.Inherits, "inheritance"));
                    }
                }

                // 2. Method / constructor call edges (including interface dispatch, extension methods, overloaded ctors)
                foreach (BaseMethodDeclarationSyntax methodDecl in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(methodDecl) is not IMethodSymbol callerSym) continue;
                    if (!TryGetSourceLocation(callerSym, out string callerFile, out int callerLine)) continue;

                    string callerOwner = callerSym.ContainingType?.Name ?? string.Empty;
                    string callerName = callerSym.MethodKind == MethodKind.Constructor ? callerOwner : callerSym.Name;
                    bool resolvedAny = false;

                    // Constructor initializer (: this(...) / : base(...))
                    if (methodDecl is ConstructorDeclarationSyntax ctorDecl && ctorDecl.Initializer is { } init)
                    {
                        if (ResolveSymbol(model.GetSymbolInfo(init)) is IMethodSymbol initTarget)
                        {
                            EmitMethodEdge(callerSym, initTarget, "constructor");
                            resolvedAny = true;
                        }
                    }

                    // Invocations (normal, virtual, interface dispatch, extension methods)
                    foreach (InvocationExpressionSyntax inv in methodDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (ResolveSymbol(model.GetSymbolInfo(inv)) is not IMethodSymbol target) continue;

                        string dispatchKind = target.IsExtensionMethod || target.ReducedFrom is not null
                            ? "extension"
                            : (target.ContainingType?.TypeKind == TypeKind.Interface ? "interface" : "method");
                        EmitMethodEdge(callerSym, target, dispatchKind);
                        resolvedAny = true;
                    }

                    // Explicit and target-typed object creations (overloaded constructors)
                    foreach (BaseObjectCreationExpressionSyntax objCreate in methodDecl.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                    {
                        if (ResolveSymbol(model.GetSymbolInfo(objCreate)) is IMethodSymbol ctorTarget)
                        {
                            EmitMethodEdge(callerSym, ctorTarget, "constructor");
                            resolvedAny = true;
                        }
                    }

                    if (resolvedAny)
                    {
                        resolvedCallers.Add(CodeGraphSemanticOverlay.MakeLineKey(callerFile, callerOwner, callerName, callerLine));
                    }
                }
            }

            int diagErrors = compilation.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error);
            return new RoslynAnalysisResult(fullRoot, edges, resolvedCallers, syntaxTrees.Count, diagErrors);
        }

        private static ISymbol? ResolveSymbol(SymbolInfo info)
        {
            if (info.Symbol is not null) return info.Symbol;
            if (info.CandidateSymbols.Length == 1) return info.CandidateSymbols[0];
            return null;
        }

        private static Dictionary<IMethodSymbol, List<IMethodSymbol>> BuildInterfaceImplementationIndex(CSharpCompilation compilation)
        {
            var index = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
            var stack = new Stack<INamespaceSymbol>();
            stack.Push(compilation.Assembly.GlobalNamespace);

            while (stack.Count > 0)
            {
                INamespaceSymbol ns = stack.Pop();
                foreach (INamespaceSymbol childNs in ns.GetNamespaceMembers())
                    stack.Push(childNs);

                foreach (INamedTypeSymbol type in ns.GetTypeMembers())
                {
                    VisitType(type, index);
                }
            }

            return index;
        }

        private static void VisitType(INamedTypeSymbol type, Dictionary<IMethodSymbol, List<IMethodSymbol>> index)
        {
            if (type.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                foreach (INamedTypeSymbol iface in type.AllInterfaces)
                {
                    foreach (ISymbol member in iface.GetMembers())
                    {
                        if (member is not IMethodSymbol ifaceMethod) continue;
                        if (type.FindImplementationForInterfaceMember(ifaceMethod) is IMethodSymbol implMethod &&
                            implMethod.Locations.Any(static l => l.IsInSource))
                        {
                            IMethodSymbol key = ifaceMethod.OriginalDefinition;
                            if (!index.TryGetValue(key, out var list))
                            {
                                list = [];
                                index[key] = list;
                            }
                            if (!list.Contains(implMethod.OriginalDefinition, SymbolEqualityComparer.Default))
                            {
                                list.Add(implMethod.OriginalDefinition);
                            }
                        }
                    }
                }
            }

            foreach (INamedTypeSymbol nested in type.GetTypeMembers())
                VisitType(nested, index);
        }

        private static void CollectDirectorySources(string rootDir, HashSet<string> csFiles, int maxFiles)
        {
            var pending = new Stack<string>();
            pending.Push(rootDir);

            while (pending.Count > 0 && csFiles.Count < maxFiles)
            {
                string dir = pending.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (string sub in subDirs)
                {
                    string name = Path.GetFileName(sub);
                    if (ExcludedDirs.Contains(name)) continue;
                    pending.Push(sub);
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.cs"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (string file in files)
                {
                    if (csFiles.Count >= maxFiles) break;
                    csFiles.Add(Path.GetFullPath(file));
                }
            }
        }

        private static void CollectProjectSources(
            string csprojPath,
            HashSet<string> visitedProjects,
            HashSet<string> csFiles,
            HashSet<string> defines,
            int maxFiles)
        {
            string fullProj = Path.GetFullPath(csprojPath);
            if (!visitedProjects.Add(fullProj) || !File.Exists(fullProj)) return;

            string projDir = Path.GetDirectoryName(fullProj) ?? Environment.CurrentDirectory;
            CollectDirectorySources(projDir, csFiles, maxFiles);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };

            try
            {
                using var reader = XmlReader.Create(fullProj, settings);
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.LocalName == "DefineConstants")
                    {
                        string raw = reader.ReadElementContentAsString();
                        foreach (string tok in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (!tok.Contains("$(", StringComparison.Ordinal))
                                defines.Add(tok);
                        }
                    }
                    else if (reader.LocalName == "ProjectReference")
                    {
                        string? inc = reader.GetAttribute("Include");
                        if (string.IsNullOrWhiteSpace(inc)) continue;
                        string norm = inc
                            .Replace("$(MSBuildThisFileDirectory)", projDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            .Replace('\\', Path.DirectorySeparatorChar)
                            .Replace('/', Path.DirectorySeparatorChar);
                        if (norm.Contains("$(", StringComparison.Ordinal)) continue;
                        string refPath = Path.GetFullPath(Path.IsPathRooted(norm) ? norm : Path.Combine(projDir, norm));
                        CollectProjectSources(refPath, visitedProjects, csFiles, defines, maxFiles);
                    }
                }
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
            }
        }

        private static List<MetadataReference> LoadFrameworkReferences(IEnumerable<string>? extraReferences)
        {
            var refs = new List<MetadataReference>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddDir(string? dir)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (string dll in Directory.EnumerateFiles(dir, "*.dll"))
                {
                    string name = Path.GetFileNameWithoutExtension(dll);
                    if (!seenNames.Add(name)) continue;
                    try { refs.Add(MetadataReference.CreateFromFile(dll)); }
                    catch { }
                }
            }

            TryAddDir(Path.GetDirectoryName(typeof(object).Assembly.Location));

            if (extraReferences is not null)
            {
                foreach (string path in extraReferences)
                {
                    if (Directory.Exists(path)) TryAddDir(path);
                    else if (File.Exists(path) && seenNames.Add(Path.GetFileNameWithoutExtension(path)))
                    {
                        try { refs.Add(MetadataReference.CreateFromFile(path)); }
                        catch { }
                    }
                }
            }

            return refs;
        }
    }
}
