using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Glacier.Graph.CodeGraph;

namespace Glacier.Graph.Roslyn
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string? target = null;
            string? output = null;
            string? root = null;
            int maxFiles = 10_000;
            var extraRefs = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--project" when i + 1 < args.Length:
                    case "--directory" when i + 1 < args.Length:
                    case "--target" when i + 1 < args.Length:
                        target = args[++i];
                        break;
                    case "--output" when i + 1 < args.Length:
                    case "-o" when i + 1 < args.Length:
                        output = args[++i];
                        break;
                    case "--root" when i + 1 < args.Length:
                        root = args[++i];
                        break;
                    case "--ref" when i + 1 < args.Length:
                        extraRefs.Add(args[++i]);
                        break;
                    case "--max-files" when i + 1 < args.Length && int.TryParse(args[++i], out int mf):
                        maxFiles = Math.Clamp(mf, 1, 50_000);
                        break;
                    case "--help":
                    case "-h":
                        PrintUsage();
                        return 0;
                    default:
                        if (target is null && !args[i].StartsWith('-'))
                            target = args[i];
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(target))
            {
                PrintUsage();
                return 2;
            }

            RoslynAnalysisResult result = RoslynSemanticAnalyzer.AnalyzePath(target, root, extraRefs, maxFiles);
            string json = CodeGraphSemanticOverlay.SerializeOverlay(
                result.SourceRoot,
                result.Edges,
                result.ResolvedCallers,
                result.DiagnosticsCount);

            if (!string.IsNullOrWhiteSpace(output))
            {
                string fullOut = Path.GetFullPath(output);
                string? outDir = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                File.WriteAllText(fullOut, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                Console.Error.WriteLine($"Wrote {result.Edges.Count} semantic edges ({result.ResolvedCallers.Count} resolved callers, {result.FilesAnalyzed} files, {result.DiagnosticsCount} diag errors) to '{fullOut}'.");
            }
            else
            {
                Console.Write(json);
            }

            return 0;
        }

        private static void PrintUsage()
        {
            Console.Error.WriteLine("Usage: glacier-codegraph-roslyn --project|--directory <path> [--root <workspaceRoot>] [--output <overlay.json>] [--ref <dll-or-dir>] [--max-files <n>]");
        }
    }
}
