using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Contract.Compiler.AST;
using Contract.Compiler.CodeGen;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.StandardLibrary;
using ObjektRT.Core.Attributes;
using ObjektRT.Core.Parsing;
using ObjectRT.Runtime;

namespace Contract.Compiler;

/// <summary>Snapshot of one source file while compile-time hooks expand it.</summary>
public sealed class ExpandedSourceFile
{
    public required string Path { get; init; }
    /// <summary>The original text as read from disk / the editor buffer.</summary>
    public required string OriginalSource { get; init; }
    /// <summary>The current expanded text (original plus generated code).</summary>
    public required string Source { get; init; }
    /// <summary>Expanded 1-based line number -> original 1-based line number.</summary>
    public required IReadOnlyList<int> LineToOriginal { get; init; }
    /// <summary>True for lines inserted by compile-time hooks.</summary>
    public IReadOnlyList<bool> GeneratedLines { get; init; } = Array.Empty<bool>();
    /// <summary>Generated line -> original line of the attribute application that produced it.</summary>
    public IReadOnlyList<int> GeneratedLineToOriginal { get; init; } = Array.Empty<int>();
    /// <summary>Generated line -> original column of the attribute name that produced it.</summary>
    public IReadOnlyList<int> GeneratedLineToOriginalColumn { get; init; } = Array.Empty<int>();
    /// <summary>Generated line -> attribute name that produced it.</summary>
    public IReadOnlyList<string?> GeneratedBy { get; init; } = Array.Empty<string?>();
}

/// <summary>
/// Source overlay + line mapping produced by compile-time attribute hooks.
/// Reparse callbacks consult this so generated source is compiled with
/// diagnostics mapped back to the original file and declaration line.
/// </summary>
public sealed class CompileTimeSourceOverlay
{
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly Dictionary<string, MutableFile> _files = new(PathComparer);
    private readonly HashSet<string> _processedHooks = new(StringComparer.OrdinalIgnoreCase);

    internal bool MarkHookProcessed(string key) => _processedHooks.Add(key);

    private sealed class MutableFile
    {
        public required string Path;
        public required string OriginalSource;
        public string Text = "";
        public List<int> LineToOriginal = new();
        public List<bool> Generated = new();
        public List<int> GeneratedLineToOriginal = new();
        public List<int> GeneratedColumnToOriginal = new();
        public List<string?> GeneratedBy = new();
    }

    public CompileTimeSourceOverlay(IReadOnlyDictionary<string, string> sources)
    {
        foreach (var (path, source) in sources)
        {
            string full;
            try { full = ImportResolver.NormalizeAbsolutePath(path); } catch { full = path; }
            int lineCount = CountLines(source);
            var map = new List<int>(lineCount);
            var generated = new List<bool>(lineCount);
            var generatedOrig = new List<int>(lineCount);
            var generatedCol = new List<int>(lineCount);
            var generatedBy = new List<string?>(lineCount);
            for (int i = 1; i <= lineCount; i++)
            {
                map.Add(i);
                generated.Add(false);
                generatedOrig.Add(i);
                generatedCol.Add(1);
                generatedBy.Add(null);
            }
            _files[full] = new MutableFile
            {
                Path = full,
                OriginalSource = source,
                Text = source,
                LineToOriginal = map,
                Generated = generated,
                GeneratedLineToOriginal = generatedOrig,
                GeneratedColumnToOriginal = generatedCol,
                GeneratedBy = generatedBy,
            };
        }
    }

    public bool Changed { get; private set; }
    public int Iterations { get; private set; }
    public int HooksExecuted { get; private set; }

    public IReadOnlyDictionary<string, string> ExpandedSources
        => _files.ToDictionary(kv => kv.Key, kv => kv.Value.Text, PathComparer);

    public IReadOnlyDictionary<string, string> OriginalSources
        => _files.ToDictionary(kv => kv.Key, kv => kv.Value.OriginalSource, PathComparer);

    public IReadOnlyDictionary<string, IReadOnlyList<int>> LineMaps
        => _files.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value.LineToOriginal, PathComparer);

    public IReadOnlyDictionary<string, IReadOnlyList<bool>> GeneratedLineMaps
        => _files.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<bool>)kv.Value.Generated, PathComparer);

    public IReadOnlyDictionary<string, IReadOnlyList<int>> GeneratedLineToOriginalMaps
        => _files.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value.GeneratedLineToOriginal, PathComparer);

    public IReadOnlyDictionary<string, IReadOnlyList<int>> GeneratedColumnToOriginalMaps
        => _files.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value.GeneratedColumnToOriginal, PathComparer);

    public IReadOnlyDictionary<string, IReadOnlyList<string?>> GeneratedByMaps
        => _files.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string?>)kv.Value.GeneratedBy, PathComparer);

    public IReadOnlyList<ExpandedSourceFile> Files
        => _files.Values.Select(f => new ExpandedSourceFile
        {
            Path = f.Path,
            OriginalSource = f.OriginalSource,
            Source = f.Text,
            LineToOriginal = f.LineToOriginal,
            GeneratedLines = f.Generated,
            GeneratedLineToOriginal = f.GeneratedLineToOriginal,
            GeneratedLineToOriginalColumn = f.GeneratedColumnToOriginal,
            GeneratedBy = f.GeneratedBy,
        }).ToList();

    private MutableFile? Find(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = ImportResolver.NormalizeAbsolutePath(path); } catch { full = path; }
        if (_files.TryGetValue(full, out var file)) return file;
        // Fall back to a path-key comparison (handles differently normalized separators/case).
        string key;
        try { key = ProjectCompiler.PathKey(full); } catch { key = full; }
        foreach (var f in _files.Values)
        {
            string fk;
            try { fk = ProjectCompiler.PathKey(f.Path); } catch { fk = f.Path; }
            if (PathComparer.Equals(fk, key)) return f;
        }
        return null;
    }

    /// <summary>True when the overlay tracks edits for this source file.</summary>
    public bool Tracks(string? path) => Find(path) != null;

    public string? GetSource(string path) => Find(path)?.Text;
    public string? GetOriginalSource(string path) => Find(path)?.OriginalSource;
    public IReadOnlyList<int>? GetLineMap(string path) => Find(path)?.LineToOriginal;
    public IReadOnlyList<bool>? GetGeneratedLines(string path) => Find(path)?.Generated;
    public IReadOnlyList<int>? GetGeneratedLineToOriginal(string path) => Find(path)?.GeneratedLineToOriginal;
    public IReadOnlyList<int>? GetGeneratedColumnToOriginal(string path) => Find(path)?.GeneratedColumnToOriginal;
    public IReadOnlyList<string?>? GetGeneratedBy(string path) => Find(path)?.GeneratedBy;

    /// <summary>Maps an expanded 1-based line number back to the original source line.</summary>
    public int MapLineToOriginal(string? path, int expandedLine)
    {
        var file = Find(path);
        if (file == null || expandedLine < 1 || expandedLine > file.LineToOriginal.Count)
            return expandedLine;
        return file.LineToOriginal[expandedLine - 1];
    }

    /// <summary>Copies diagnostics produced against expanded source into
    /// <paramref name="destination"/>, mapping each line back to the original file.</summary>
    public void AddRemapped(DiagnosticBag destination, DiagnosticBag source)
    {
        foreach (var d in source.Diagnostics)
        {
            if (d.SourceFile == null)
            {
                destination.AddDiagnostic(d);
                continue;
            }
            int line = MapLineToOriginal(d.SourceFile, d.Line);
            int endLine = MapLineToOriginal(d.SourceFile, d.EndLine);
            if (line == d.Line && endLine == d.EndLine)
            {
                destination.AddDiagnostic(d);
            }
            else
            {
                destination.AddDiagnostic(new Diagnostic(d.Severity, d.Message, line, d.Column,
                    d.SourceFile, d.Code, endLine, d.EndColumn));
            }
        }
    }

    internal static int CountLines(string text)
    {
        int n = 1;
        foreach (char c in text) if (c == '\n') n++;
        return n;
    }

    internal void MarkChanged() => Changed = true;
    internal void IncrementIterations() => Iterations++;
    internal void AddHooksExecuted(int count) => HooksExecuted += count;

    internal bool ApplyEdits(List<HookEdit> edits, DiagnosticBag diagnostics)
    {
        if (edits.Count == 0) return false;

        // Resolve each edit to a concrete file + insertion offset, then group
        // edits that land at the same offset so their order is preserved.
        var resolved = new List<(MutableFile File, int Offset, List<string> Lines, int MapLine, int GenLine, int GenColumn, string? GenBy, HookEdit Edit)>();
        foreach (var edit in edits)
        {
            string? filePath = edit.Kind == HookEditKind.Declaration ? edit.TargetFile : (edit.AnchorFile ?? edit.TargetFile);
            var file = Find(filePath);
            if (file == null)
            {
                diagnostics.AddError(
                    $"Compile-time hook on @{edit.AttributeName} cannot locate source file for '{edit.TargetKind} {edit.TargetFile}'",
                    edit.TargetLine, edit.TargetColumn, edit.TargetFile, "CT5004");
                continue;
            }

            var normalizedLines = NormalizeSnippetLines(edit.Source);
            if (normalizedLines.Count == 0) continue;

            int offset;
            int baseIndentSpaces;
            if (edit.Kind == HookEditKind.Declaration)
            {
                offset = file.Text.Length;
                baseIndentSpaces = 0;
            }
            else
            {
                if (edit.Kind == HookEditKind.Statement && edit.TargetKind is not ("function" or "constructor"))
                {
                    diagnostics.AddError(
                        $"Compile-time hook on @{edit.AttributeName}: EmitStatement requires a function or constructor target (got {edit.TargetKind})",
                        edit.TargetLine, edit.TargetColumn, edit.TargetFile, "CT5005");
                    continue;
                }
                var located = LocateInsertionPoint(file.Text, edit.AnchorLine, edit.AnchorColumn,
                    allowMissingBody: edit.Kind == HookEditKind.Member);
                if (located == null)
                {
                    diagnostics.AddError(
                        $"Compile-time hook on @{edit.AttributeName}: could not find a block body for {edit.TargetKind} '{edit.AnchorLine}:{edit.AnchorColumn}'",
                        edit.TargetLine, edit.TargetColumn, edit.TargetFile, "CT5005");
                    continue;
                }
                offset = located.Value.LineStart;
                baseIndentSpaces = located.Value.IndentWidth + 4;
            }

            string indent = new string(' ', baseIndentSpaces);
            var emitted = new List<string>
            {
                $"{indent}// <generated by @{edit.AttributeName}>"
            };
            foreach (var line in normalizedLines)
                emitted.Add(line.Length == 0 ? "" : indent + line);

            int mapLine = edit.TargetLine > 0 ? edit.TargetLine : 1;
            int genLine = edit.AttributeLine > 0 ? edit.AttributeLine : mapLine;
            int genCol = edit.AttributeColumn > 0 ? edit.AttributeColumn : 1;
            resolved.Add((file, offset, emitted, mapLine, genLine, genCol, edit.AttributeName, edit));
        }

        if (resolved.Count == 0) return false;

        // Apply from the end of each file backwards so earlier offsets stay valid.
        foreach (var group in resolved.GroupBy(r => r.File.Path, PathComparer))
        {
            var file = group.First().File;
            var byOffset = group
                .GroupBy(r => r.Offset)
                .OrderByDescending(g => g.Key);
            foreach (var sameOffset in byOffset)
            {
                int offset = sameOffset.Key;
                bool append = offset >= file.Text.Length;
                var allLines = new List<string>();
                var allGenLines = new List<int>();
                var allGenCols = new List<int>();
                var allGenBys = new List<string?>();
                int mapLine = 1;
                foreach (var item in sameOffset)
                {
                    if (allLines.Count == 0) mapLine = item.MapLine;
                    foreach (var emittedLine in item.Lines)
                    {
                        allLines.Add(emittedLine);
                        allGenLines.Add(item.GenLine);
                        allGenCols.Add(item.GenColumn);
                        allGenBys.Add(item.GenBy);
                    }
                }

                string prefix = file.Text[..offset];
                string suffix = file.Text[offset..];
                string leadingNewline = "";
                if (prefix.Length > 0 && !prefix.EndsWith("\n", StringComparison.Ordinal))
                {
                    leadingNewline = "\n";
                    prefix += "\n";
                }

                string inserted = leadingNewline + string.Join("\n", allLines) + "\n";
                int insertLineIndex = 0;
                foreach (char c in prefix) if (c == '\n') insertLineIndex++;

                var newMap = new List<int>(file.LineToOriginal.Count + allLines.Count);
                var newGen = new List<bool>(file.Generated.Count + allLines.Count);
                var newGenLine = new List<int>(file.GeneratedLineToOriginal.Count + allLines.Count);
                var newGenCol = new List<int>(file.GeneratedColumnToOriginal.Count + allLines.Count);
                var newGenBy = new List<string?>(file.GeneratedBy.Count + allLines.Count);

                newMap.AddRange(file.LineToOriginal.Take(insertLineIndex));
                newGen.AddRange(file.Generated.Take(insertLineIndex));
                newGenLine.AddRange(file.GeneratedLineToOriginal.Take(insertLineIndex));
                newGenCol.AddRange(file.GeneratedColumnToOriginal.Take(insertLineIndex));
                newGenBy.AddRange(file.GeneratedBy.Take(insertLineIndex));

                for (int i = 0; i < allLines.Count; i++)
                {
                    newMap.Add(Math.Max(1, Math.Min(mapLine, Math.Max(1, file.LineToOriginal.Count))));
                    newGen.Add(true);
                    newGenLine.Add(allGenLines[i]);
                    newGenCol.Add(allGenCols[i]);
                    newGenBy.Add(allGenBys[i]);
                }
                if (insertLineIndex < file.LineToOriginal.Count)
                {
                    newMap.AddRange(file.LineToOriginal.Skip(insertLineIndex));
                    newGen.AddRange(file.Generated.Skip(insertLineIndex));
                    newGenLine.AddRange(file.GeneratedLineToOriginal.Skip(insertLineIndex));
                    newGenCol.AddRange(file.GeneratedColumnToOriginal.Skip(insertLineIndex));
                    newGenBy.AddRange(file.GeneratedBy.Skip(insertLineIndex));
                }

                file.Text = prefix + inserted + suffix;
                file.LineToOriginal = newMap;
                file.Generated = newGen;
                file.GeneratedLineToOriginal = newGenLine;
                file.GeneratedColumnToOriginal = newGenCol;
                file.GeneratedBy = newGenBy;
            }
        }

        MarkChanged();
        return true;
    }

    /// <summary>Strips common indentation from a hook-provided snippet and removes
    /// leading/trailing blank lines.</summary>
    private static List<string> NormalizeSnippetLines(string source)
    {
        string text = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var raw = text.Split('\n').ToList();
        while (raw.Count > 0 && string.IsNullOrWhiteSpace(raw[0])) raw.RemoveAt(0);
        while (raw.Count > 0 && string.IsNullOrWhiteSpace(raw[^1])) raw.RemoveAt(raw.Count - 1);
        if (raw.Count == 0) return raw;

        int minIndent = int.MaxValue;
        foreach (var line in raw)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int n = 0;
            while (n < line.Length && (line[n] == ' ' || line[n] == '\t')) n++;
            minIndent = Math.Min(minIndent, n);
        }
        if (minIndent == int.MaxValue) minIndent = 0;
        var result = new List<string>(raw.Count);
        foreach (var line in raw)
        {
            if (string.IsNullOrWhiteSpace(line)) { result.Add(""); continue; }
            result.Add(line.Length >= minIndent ? line[minIndent..].TrimEnd() : line.TrimEnd());
        }
        return result;
    }

    private readonly struct InsertionPoint
    {
        public int LineStart { get; init; }
        public int IndentWidth { get; init; }
    }

    /// <summary>Finds the line start of the closing brace of the block that starts
    /// at or after the given 1-based source position.</summary>
    private static InsertionPoint? LocateInsertionPoint(string text, int line, int column, bool allowMissingBody)
    {
        int startOffset = LineColumnToOffset(text, line, column);
        if (startOffset < 0 || startOffset >= text.Length) return null;

        // Find the first body '{' in the declaration header, stopping at a ';'
        // (declaration-only / expression-bodied member has no block body).
        int i = startOffset;
        int parenDepth = 0;
        int bracketDepth = 0;
        int openBrace = -1;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i += 2;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                i = SkipQuoted(text, i);
                continue;
            }
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (c == ';' && parenDepth == 0 && bracketDepth == 0)
            {
                if (allowMissingBody) return null;
                return null;
            }
            else if (c == '{' && parenDepth == 0 && bracketDepth == 0)
            {
                openBrace = i;
                break;
            }
            i++;
        }
        if (openBrace < 0) return null;

        int closeBrace = FindMatchingBrace(text, openBrace);
        if (closeBrace < 0) return null;

        int lineStart = closeBrace;
        while (lineStart > 0 && text[lineStart - 1] != '\n') lineStart--;
        int indent = 0;
        int p = lineStart;
        while (p < closeBrace && (text[p] == ' ' || text[p] == '\t'))
        {
            indent += text[p] == '\t' ? 4 : 1;
            p++;
        }
        // If the closing brace shares a line with other code (a one-line
        // contract/function), insert right before the brace; ApplyEdits will
        // prepend a newline so the generated members still start on their own line.
        int offset = p < closeBrace ? closeBrace : lineStart;
        return new InsertionPoint { LineStart = offset, IndentWidth = indent };
    }

    private static int SkipQuoted(string text, int i)
    {
        char quote = text[i++];
        while (i < text.Length)
        {
            char c = text[i++];
            if (c == '\\' && i < text.Length) { i++; continue; }
            if (c == quote) break;
        }
        return i;
    }

    private static int FindMatchingBrace(string text, int openBrace)
    {
        int depth = 0;
        int i = openBrace;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i += 2;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                i = SkipQuoted(text, i);
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
            i++;
        }
        return -1;
    }

    private static int LineColumnToOffset(string text, int line, int column)
    {
        if (line < 1) return -1;
        int currentLine = 1;
        int i = 0;
        while (i < text.Length && currentLine < line)
        {
            if (text[i] == '\n') currentLine++;
            i++;
        }
        if (currentLine != line) return -1;
        int col = 1;
        while (i < text.Length && col < column)
        {
            if (text[i] == '\n') break;
            i++;
            col++;
        }
        return i;
    }
}

/// <summary>
/// Executes compile-time attribute hooks in an embedded ObjektRT VM. Each pass
/// compiles the current program in memory, invokes every <c>&lt;CompileTime&gt;</c>
/// hook on attribute contracts that are applied, collects diagnostics and source
/// edits, and applies those edits to the overlay for the next parse pass.
/// </summary>
public static class CompileTimeHookRunner
{
    private sealed class HookRef
    {
        public required ContractDeclaration DeclaringContract { get; init; }
        public required FunctionDeclaration Method { get; init; }
    }

    private sealed class AttributeTarget
    {
        public required string Kind { get; init; }
        public required string Name { get; init; }
        public required string FullName { get; init; }
        public required string File { get; init; }
        /// <summary>Original 1-based line (mapped back from expanded source).</summary>
        public required int Line { get; init; }
        public required int Column { get; init; }
        /// <summary>Line/column in the current expanded source (used for edit anchors).</summary>
        public int ExpandedLine { get; init; }
        public int ExpandedColumn { get; init; }
        public string? AnchorFile { get; init; }
        /// <summary>Expanded-source anchor line/column for the enclosing contract/struct.</summary>
        public int AnchorLine { get; init; }
        public int AnchorColumn { get; init; }
        /// <summary>Original location of the attribute application (name start).</summary>
        public int AttributeLine { get; init; }
        public int AttributeColumn { get; init; }
        public required AttributeUsage Attribute { get; init; }
        public ContractDeclaration? OwnerContract { get; init; }
        public StructDeclaration? OwnerStruct { get; init; }
    }

    /// <summary>True when any contract declares a <c>&lt;CompileTime&gt;</c> method.</summary>
    public static bool HasHooks(Program program)
    {
        foreach (var contract in program.Contracts)
        {
            foreach (var member in contract.Members)
            {
                if (member is FunctionDeclaration fn && IsCompileTime(fn))
                    return true;
            }
        }
        return false;
    }

    private static bool IsCompileTime(FunctionDeclaration fn)
        => fn.Attributes.Any(a => a.Name.Equals("CompileTime", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs one hook pass over <paramref name="program"/>. Returns true when the
    /// pass changed source (edits applied to <paramref name="overlay"/>), so the
    /// caller must reparse and re-analyze before the next pass.
    /// </summary>
    public static bool RunPass(
        Program program,
        DiagnosticBag diagnostics,
        CompileTimeSourceOverlay overlay,
        IEnumerable<Assembly>? runtimeBindings = null)
    {
        if (!HasHooks(program)) return false;

        var contracts = new Dictionary<string, ContractDeclaration>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in program.Contracts)
        {
            contracts.TryAdd(c.Name, c);
            contracts.TryAdd(c.FullName, c);
        }

        var targets = CollectTargets(program, overlay);
        if (targets.Count == 0) return false;

        // Pre-filter to targets whose attribute contract actually has hooks.
        var work = new List<(AttributeTarget Target, ContractDeclaration AttrContract, List<HookRef> Hooks)>();
        foreach (var target in targets)
        {
            string attrName = StripGenericArgs(target.Attribute.Name);
            if (!contracts.TryGetValue(attrName, out var attrContract)) continue;
            if (!attrContract.IsAttributeType) continue;
            var hooks = CollectHooks(attrContract, contracts);
            if (hooks.Count == 0) continue;
            work.Add((target, attrContract, hooks));
        }
        if (work.Count == 0) return false;

        // Compile the current program to an in-memory module so hook bodies can run.
        var hookCodegenDiagnostics = new DiagnosticBag();
        var codegen = new IRCodeGenerator(hookCodegenDiagnostics);
        codegen.Generate(program);
        if (hookCodegenDiagnostics.HasErrors)
        {
            foreach (var d in hookCodegenDiagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(5))
                diagnostics.AddError($"Failed to compile compile-time hooks: {d.Message}", d.Line, d.Column, d.SourceFile, "CT5000");
            return false;
        }
        string? ir = codegen.GetIRText();
        if (string.IsNullOrEmpty(ir)) return false;

        ObjektRT.Core.Model.ORBTModule module;
        try { module = OilFileReader.ParseString(ir); }
        catch (Exception ex)
        {
            diagnostics.AddError($"Failed to load compile-time hook module: {ex.Message}", 0, 0, null, "CT5000");
            return false;
        }

        var runtime = new ObjectRT.Runtime.Runtime { MaxSteps = 5_000_000 };
        runtime.RegisterClrType("Compile", typeof(CompileBinding));
        if (runtimeBindings != null)
        {
            foreach (var asm in runtimeBindings)
                RegisterBindingAssembly(runtime, asm);
        }
        try
        {
            runtime.LoadModule(module);
        }
        catch (Exception ex)
        {
            diagnostics.AddError($"Failed to initialize compile-time hook runtime: {ex.Message}", 0, 0, null, "CT5000");
            return false;
        }

        var edits = new List<HookEdit>();
        int executed = 0;
        foreach (var (target, _, hooks) in work)
        {
            foreach (var hook in hooks)
            {
                string hookKey = string.Join("\u001f",
                    target.Kind, target.FullName, target.Line.ToString(CultureInfo.InvariantCulture),
                    target.Column.ToString(CultureInfo.InvariantCulture),
                    target.Attribute.Name, string.Join(",", target.Attribute.Arguments),
                    hook.DeclaringContract.FullName, hook.Method.Name);
                if (!overlay.MarkHookProcessed(hookKey)) continue;

                IReadOnlyList<HookFieldInfo> targetFields = Array.Empty<HookFieldInfo>();
                if (target.OwnerContract != null)
                {
                    targetFields = target.OwnerContract.Fields.Select(f => new HookFieldInfo
                    {
                        Name = f.Name,
                        Type = f.Type.ToString(),
                        IsStatic = f.IsStatic,
                        Attributes = f.Attributes.ToList(),
                    }).ToList();
                }
                else if (target.OwnerStruct != null)
                {
                    targetFields = target.OwnerStruct.Fields.Select(f => new HookFieldInfo
                    {
                        Name = f.Name,
                        Type = f.Type.ToString(),
                        IsStatic = f.IsStatic,
                        Attributes = f.Attributes.ToList(),
                    }).ToList();
                }

                IReadOnlyList<string> targetTypeParams = Array.Empty<string>();
                var targetMethods = new List<HookMethodInfo>();
                var targetConstructors = new List<HookConstructorInfo>();
                if (target.OwnerContract != null)
                {
                    targetTypeParams = target.OwnerContract.TypeParameters.ToList();
                    foreach (var m in target.OwnerContract.Members.OfType<FunctionDeclaration>())
                    {
                        targetMethods.Add(new HookMethodInfo
                        {
                            Name = m.Name,
                            IsStatic = m.IsStatic,
                            ReturnType = m.ReturnType?.ToString() ?? "void",
                            Parameters = m.Parameters.Select(p => new HookParameterInfo
                            {
                                Name = p.Name,
                                Type = p.Type.ToString(),
                            }).ToList(),
                            Attributes = m.Attributes.ToList(),
                        });
                    }
                    foreach (var c in target.OwnerContract.Constructors)
                    {
                        targetConstructors.Add(new HookConstructorInfo
                        {
                            Parameters = c.Parameters.Select(p => new HookParameterInfo
                            {
                                Name = p.Name,
                                Type = p.Type.ToString(),
                            }).ToList(),
                            Attributes = c.Attributes.ToList(),
                        });
                    }
                }
                else if (target.OwnerStruct != null)
                {
                    foreach (var m in target.OwnerStruct.Methods)
                    {
                        targetMethods.Add(new HookMethodInfo
                        {
                            Name = m.Name,
                            IsStatic = m.IsStatic,
                            ReturnType = m.ReturnType?.ToString() ?? "void",
                            Parameters = m.Parameters.Select(p => new HookParameterInfo
                            {
                                Name = p.Name,
                                Type = p.Type.ToString(),
                            }).ToList(),
                            Attributes = m.Attributes.ToList(),
                        });
                    }
                }

                var context = new CompileHookContext
                {
                    TargetKind = target.Kind,
                    TargetName = target.Name,
                    TargetFullName = target.FullName,
                    TargetFile = target.File,
                    TargetLine = target.Line,
                    TargetColumn = target.Column,
                    TargetExpandedLine = target.ExpandedLine,
                    TargetExpandedColumn = target.ExpandedColumn,
                    AttributeName = target.Attribute.Name,
                    AttributeLine = target.AttributeLine,
                    AttributeColumn = target.AttributeColumn,
                    Attribute = target.Attribute,
                    AnchorFile = target.AnchorFile,
                    AnchorLine = target.AnchorLine,
                    AnchorColumn = target.AnchorColumn,
                    Fields = targetFields,
                    TypeParameters = targetTypeParams,
                    Methods = targetMethods,
                    Constructors = targetConstructors,
                };

                CompileBinding.Current = context;
                try
                {
                    string qualified = $"{hook.DeclaringContract.FullName}.{hook.Method.Name}";
                    runtime.CallMethod<object?>(qualified);
                    executed++;
                }
                catch (Exception ex)
                {
                    diagnostics.AddError(
                        $"Compile-time hook '{hook.DeclaringContract.FullName}.{hook.Method.Name}' on @{target.Attribute.Name} failed: {ex.Message}",
                        target.Line, target.Column, target.File, "CT5000");
                }
                finally
                {
                    CompileBinding.Current = null;
                }

                foreach (var d in context.Diagnostics)
                {
                    switch (d.Severity)
                    {
                        case HookDiagnosticSeverity.Error:
                            diagnostics.AddError(d.Message, target.Line, target.Column, target.File, "CT5001");
                            break;
                        case HookDiagnosticSeverity.Warning:
                            diagnostics.AddWarning(d.Message, target.Line, target.Column, target.File, "CT5002");
                            break;
                        default:
                            diagnostics.AddInfo(d.Message, target.Line, target.Column, target.File, "CT5003");
                            break;
                    }
                }
                edits.AddRange(context.Edits);
            }
        }

        overlay.AddHooksExecuted(executed);
        if (diagnostics.HasErrors) return false;
        if (edits.Count == 0) return false;

        bool applied = overlay.ApplyEdits(edits, diagnostics);
        if (applied)
        {
            overlay.IncrementIterations();
            return true;
        }
        return false;
    }

    private static void RegisterBindingAssembly(ObjectRT.Runtime.Runtime runtime, Assembly asm)
    {
        try
        {
            foreach (var type in TypeLoader.GetLoadableTypes(asm))
            {
                var attr = type.GetCustomAttribute<ClassBindingAttribute>();
                if (attr != null)
                    runtime.RegisterClrType(attr.Name, type);
            }
        }
        catch { /* custom bindings are best-effort in the hook sandbox */ }
    }

    private static string StripGenericArgs(string name)
    {
        int idx = name.IndexOf('<');
        return idx > 0 ? name[..idx] : name;
    }

    private static List<HookRef> CollectHooks(ContractDeclaration attrContract,
        Dictionary<string, ContractDeclaration> contracts)
    {
        var hooks = new List<HookRef>();
        var seenContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = attrContract;
        while (current != null && seenContracts.Add(current.FullName))
        {
            foreach (var member in current.Members)
            {
                if (member is FunctionDeclaration fn && IsCompileTime(fn))
                {
                    if (fn.Parameters.Count == 0 && fn.IsStatic && seenMethods.Add(fn.Name))
                        hooks.Add(new HookRef { DeclaringContract = current, Method = fn });
                }
            }
            current = current.BaseTypeName != null && contracts.TryGetValue(current.BaseTypeName, out var baseDecl)
                ? baseDecl
                : null;
        }
        return hooks;
    }

    private static List<AttributeTarget> CollectTargets(Program program, CompileTimeSourceOverlay overlay)
    {
        var list = new List<AttributeTarget>();

        void AddAttributes(IEnumerable<AttributeUsage> attributes, string kind, string name, string fullName,
            string file, int line, int column, string? anchorFile, int anchorLine, int anchorColumn,
            ContractDeclaration? ownerContract = null, StructDeclaration? ownerStruct = null)
        {
            // Only declarations from source files participating in this
            // compilation are hook targets. External declarations synthesized
            // from compiled modules (.orbt/.oil) have no source file to edit
            // and were already expanded when they were compiled.
            if (string.IsNullOrEmpty(file) || !overlay.Tracks(file)) return;

            foreach (var attr in attributes)
            {
                if (attr.Name.Equals("CompileTime", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("AttributeUsage", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("NativeBinding", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("DllImport", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("ShadowBinding", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("AssemblyRef", StringComparison.OrdinalIgnoreCase))
                    continue;
                string targetFile = string.IsNullOrEmpty(attr.SourceFile) || !overlay.Tracks(attr.SourceFile)
                    ? file
                    : attr.SourceFile!;
                int attrLine = attr.Line > 0 ? overlay.MapLineToOriginal(targetFile, attr.Line) : overlay.MapLineToOriginal(file, line);
                int attrColumn = attr.Column > 0 ? attr.Column + 1 : column;
                list.Add(new AttributeTarget
                {
                    Kind = kind,
                    Name = name,
                    FullName = fullName,
                    File = targetFile,
                    Line = overlay.MapLineToOriginal(file, line),
                    Column = column,
                    ExpandedLine = line,
                    ExpandedColumn = column,
                    AnchorFile = anchorFile,
                    AnchorLine = anchorLine,
                    AnchorColumn = anchorColumn,
                    AttributeLine = attrLine,
                    AttributeColumn = attrColumn,
                    Attribute = attr,
                    OwnerContract = ownerContract,
                    OwnerStruct = ownerStruct,
                });
            }
        }

        void AddParameters(IEnumerable<Parameter> parameters, string ownerFullName, string ownerFile,
            string? anchorFile, int anchorLine, int anchorColumn)
        {
            foreach (var p in parameters)
            {
                string file = string.IsNullOrEmpty(p.SourceFile) ? ownerFile : p.SourceFile!;
                AddAttributes(p.Attributes, "parameter", p.Name, $"{ownerFullName}({p.Name})",
                    file, p.Line, p.Column, anchorFile, anchorLine, anchorColumn);
            }
        }

        foreach (var contract in program.Contracts)
        {
            if (contract.IsExternal) continue;
            string file = contract.SourceFile ?? "";
            AddAttributes(contract.Attributes, "contract", contract.Name, contract.FullName,
                file, contract.Line, contract.Column, file, contract.Line, contract.Column,
                ownerContract: contract);

            foreach (var field in contract.Fields)
            {
                string ffile = string.IsNullOrEmpty(field.SourceFile) ? file : field.SourceFile!;
                AddAttributes(field.Attributes, "field", field.Name, $"{contract.FullName}.{field.Name}",
                    ffile, field.Line, field.Column, file, contract.Line, contract.Column);
            }

            foreach (var ctor in contract.Constructors)
            {
                string cfile = string.IsNullOrEmpty(ctor.SourceFile) ? file : ctor.SourceFile!;
                AddAttributes(ctor.Attributes, "constructor", contract.Name, $"{contract.FullName}.ctor",
                    cfile, ctor.Line, ctor.Column, file, contract.Line, contract.Column);
                AddParameters(ctor.Parameters, $"{contract.FullName}.ctor", cfile, file, contract.Line, contract.Column);
            }

            foreach (var member in contract.Members)
            {
                if (member is FunctionDeclaration fn)
                {
                    string fnFile = string.IsNullOrEmpty(fn.SourceFile) ? file : fn.SourceFile!;
                    AddAttributes(fn.Attributes, "function", fn.Name, $"{contract.FullName}.{fn.Name}",
                        fnFile, fn.Line, fn.Column, file, contract.Line, contract.Column);
                    AddParameters(fn.Parameters, $"{contract.FullName}.{fn.Name}", fnFile, file, contract.Line, contract.Column);
                }
                else if (member is StructDeclaration nestedStruct)
                {
                    string sfile = nestedStruct.SourceFile ?? file;
                    AddAttributes(nestedStruct.Attributes, "struct", nestedStruct.Name, nestedStruct.FullName,
                        sfile, nestedStruct.Line, nestedStruct.Column, sfile, nestedStruct.Line, nestedStruct.Column,
                        ownerStruct: nestedStruct);
                    foreach (var field in nestedStruct.Fields)
                    {
                        string ffile = string.IsNullOrEmpty(field.SourceFile) ? sfile : field.SourceFile!;
                        AddAttributes(field.Attributes, "field", field.Name, $"{nestedStruct.FullName}.{field.Name}",
                            ffile, field.Line, field.Column, sfile, nestedStruct.Line, nestedStruct.Column);
                    }
                }
                else if (member is EnumDeclaration nestedEnum)
                {
                    string efile = nestedEnum.SourceFile ?? file;
                    AddAttributes(nestedEnum.Attributes, "enum", nestedEnum.Name, nestedEnum.FullName,
                        efile, nestedEnum.Line, nestedEnum.Column, null, 0, 0);
                }
            }

            foreach (var indexer in contract.Indexers)
            {
                AddAttributes(indexer.Attributes, "indexer", contract.Name, $"{contract.FullName}.this",
                    file, indexer.Line, indexer.Column, file, contract.Line, contract.Column);
                AddParameters(indexer.Parameters, $"{contract.FullName}.this", file, file, contract.Line, contract.Column);
            }
        }

        foreach (var structDecl in program.Structs)
        {
            if (structDecl.IsExternal) continue;
            string file = structDecl.SourceFile ?? "";
            AddAttributes(structDecl.Attributes, "struct", structDecl.Name, structDecl.FullName,
                file, structDecl.Line, structDecl.Column, file, structDecl.Line, structDecl.Column,
                ownerStruct: structDecl);
            foreach (var field in structDecl.Fields)
            {
                string ffile = string.IsNullOrEmpty(field.SourceFile) ? file : field.SourceFile!;
                AddAttributes(field.Attributes, "field", field.Name, $"{structDecl.FullName}.{field.Name}",
                    ffile, field.Line, field.Column, file, structDecl.Line, structDecl.Column);
            }
            foreach (var method in structDecl.Methods)
            {
                string mfile = method.SourceFile ?? file;
                AddAttributes(method.Attributes, "function", method.Name, $"{structDecl.FullName}.{method.Name}",
                    mfile, method.Line, method.Column, file, structDecl.Line, structDecl.Column);
                AddParameters(method.Parameters, $"{structDecl.FullName}.{method.Name}", mfile, file, structDecl.Line, structDecl.Column);
            }
        }

        foreach (var enumDecl in program.Enums)
        {
            if (enumDecl.IsExternal) continue;
            string file = enumDecl.SourceFile ?? "";
            AddAttributes(enumDecl.Attributes, "enum", enumDecl.Name, enumDecl.FullName,
                file, enumDecl.Line, enumDecl.Column, null, 0, 0);
        }

        foreach (var fn in program.Functions)
        {
            if (fn.IsExternal) continue;
            string file = fn.SourceFile ?? "";
            AddAttributes(fn.Attributes, "function", fn.Name, fn.Name,
                file, fn.Line, fn.Column, null, 0, 0);
            AddParameters(fn.Parameters, fn.Name, file, null, 0, 0);
        }

        foreach (var ext in program.Extensions)
        {
            string file = ext.SourceFile ?? "";
            foreach (var fn in ext.Methods)
            {
                string fnFile = fn.SourceFile ?? file;
                AddAttributes(fn.Attributes, "function", fn.Name, $"{ext.TargetType}.{fn.Name}",
                    fnFile, fn.Line, fn.Column, null, 0, 0);
                AddParameters(fn.Parameters, $"{ext.TargetType}.{fn.Name}", fnFile, null, 0, 0);
            }
        }

        return list;
    }
}
