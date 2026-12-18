using System.Reflection;
using Contract.Compiler;
using Contract.Compiler.CodeGen;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.Parsing;
using Contract.Compiler.Semantics;
using Contract.Compiler.StandardLibrary;
using ObjektRT.Core.Model;
using ObjektRT.Core.Parsing;
using ObjektRT.Core.Serialization;

namespace Contract.Runtime;

/// <summary>
/// The Contract source compiler pipeline, exposed as a library: lex -> parse ->
/// analyze -> emit ObjektIR text, or compile straight to ORBT binary bytes.
/// </summary>
public static class ContractCompiler
{
    /// <summary>Compiles a .ct file to ObjektIR text (.oil).</summary>
    /// <returns>The IR text, or null when compilation failed (errors on <paramref name="diagnostics"/>).</returns>
    public static string? CompileFile(string path, out DiagnosticBag diagnostics, IEnumerable<Assembly>? bindingAssemblies = null, bool isExecutable = true, IEnumerable<Assembly>? linkedAssemblies = null)
        => CompileFileWithSources(path, out diagnostics, out _, bindingAssemblies, isExecutable, linkedAssemblies);

    /// <summary>Compiles a .ct file and also returns the expanded source per file
    /// after compile-time attribute hooks ran.</summary>
    public static string? CompileFileWithSources(string path, out DiagnosticBag diagnostics,
        out Dictionary<string, string> expandedSources, IEnumerable<Assembly>? bindingAssemblies = null,
        bool isExecutable = true, IEnumerable<Assembly>? linkedAssemblies = null)
    {
        var source = File.ReadAllText(path);
        return CompileSourceWithSources(source, path, out diagnostics, out expandedSources, bindingAssemblies, isExecutable, linkedAssemblies);
    }

    /// <summary>Compiles a .ct source string to ObjektIR text (.oil).</summary>
    public static string? CompileSource(string source, string? fileName, out DiagnosticBag diagnostics, IEnumerable<Assembly>? bindingAssemblies = null, bool isExecutable = true, IEnumerable<Assembly>? linkedAssemblies = null)
        => CompileSourceWithSources(source, fileName, out diagnostics, out _, bindingAssemblies, isExecutable, linkedAssemblies);

    /// <summary>Compiles a .ct source string and returns expanded sources after
    /// compile-time attribute hooks ran.</summary>
    public static string? CompileSourceWithSources(string source, string? fileName, out DiagnosticBag diagnostics,
        out Dictionary<string, string> expandedSources, IEnumerable<Assembly>? bindingAssemblies = null,
        bool isExecutable = true, IEnumerable<Assembly>? linkedAssemblies = null)
    {
        diagnostics = new DiagnosticBag { SourceCode = source };
        expandedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string inlineKey = "<inline>";

        SymbolTable NewSymbolTable()
        {
            var st = new SymbolTable();
            StdlibCatalog.RegisterInto(st);
            if (bindingAssemblies != null)
            {
                foreach (var asm in bindingAssemblies)
                    st.RegisterAssembly(asm);
            }
            return st;
        }

        string? NormalizedFile()
        {
            if (fileName == null) return null;
            try { return ImportResolver.NormalizeAbsolutePath(fileName); } catch { return fileName; }
        }

        var symbolTable = NewSymbolTable();
        var normFile = NormalizedFile();
        Func<string, string?> initialSourceProvider = path =>
        {
            if (normFile == null) return null;
            try
            {
                return string.Equals(Path.GetFullPath(path), Path.GetFullPath(normFile), StringComparison.OrdinalIgnoreCase)
                    ? source
                    : null;
            }
            catch { return null; }
        };
        var driver = new CompilerDriver(diagnostics, fileName != null ? initialSourceProvider : null);
        var program = fileName != null ? driver.Compile(fileName) : ParseProgram(source, diagnostics);

        if (diagnostics.HasErrors) return null;

        LinkAssemblies(program, fileName, linkedAssemblies, diagnostics, symbolTable.GetBoundClasses());
        if (diagnostics.HasErrors) return null;

        bool hooksCandidate = CompileTimeHookRunner.HasHooks(program);
        var preAnalysis = hooksCandidate ? new DiagnosticBag { SourceCode = diagnostics.SourceCode } : diagnostics;
        var analyzer = new SemanticAnalyzer(symbolTable, preAnalysis, fileName, isExecutable);
        analyzer.Analyze(program);
        if (!hooksCandidate && diagnostics.HasErrors) return null;

        CompileTimeSourceOverlay? overlay = null;
        if (hooksCandidate)
        {
            var initialSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in driver.Files.Values)
                initialSources[file.Path] = file.Source;
            if (initialSources.Count == 0)
                initialSources[normFile ?? inlineKey] = source;
            overlay = new CompileTimeSourceOverlay(initialSources);

            for (int pass = 0; pass < 8; pass++)
            {
                if (!CompileTimeHookRunner.HasHooks(program)) break;
                bool changed = CompileTimeHookRunner.RunPass(program, diagnostics, overlay, bindingAssemblies);
                if (!changed) break;

                var st2 = NewSymbolTable();
                var localDiag = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                Contract.Compiler.AST.Program program2;
                if (fileName != null)
                {
                    var driver2 = new CompilerDriver(
                        localDiag,
                        path => overlay.GetSource(path),
                        extraSearchRoots: null,
                        reuseFiles: null,
                        diagnosticSourceProvider: path => overlay.GetOriginalSource(path));
                    program2 = driver2.Compile(fileName);
                }
                else
                {
                    string text2 = overlay.GetSource(inlineKey) ?? source;
                    program2 = ParseProgramMapped(text2, fileName, localDiag);
                }
                program = program2;
                symbolTable = st2;
                LinkAssemblies(program, fileName, linkedAssemblies, localDiag, symbolTable.GetBoundClasses());
                overlay.AddRemapped(diagnostics, localDiag);
                if (diagnostics.HasErrors) break;

                var passAnalysis = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                var analyzer2 = new SemanticAnalyzer(symbolTable, passAnalysis, fileName, isExecutable);
                analyzer2.Analyze(program);
            }

            if (!diagnostics.HasErrors)
            {
                var finalAnalysis = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                var finalAnalyzer = new SemanticAnalyzer(symbolTable, finalAnalysis, fileName, isExecutable);
                finalAnalyzer.Analyze(program);
                overlay.AddRemapped(diagnostics, finalAnalysis);
            }
            if (diagnostics.HasErrors) return null;
        }

        if (overlay != null)
        {
            foreach (var (path, text) in overlay.ExpandedSources)
                expandedSources[path] = text;
        }
        else
        {
            foreach (var file in driver.Files.Values)
                expandedSources[file.Path] = file.Source;
            if (expandedSources.Count == 0 && fileName != null && normFile != null)
                expandedSources[normFile] = source;
            if (expandedSources.Count == 0)
                expandedSources[inlineKey] = source;
        }

        if (diagnostics.HasErrors) return null;

        if (overlay != null)
        {
            var codegenBag = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
            var codeGenerator = new IRCodeGenerator(codegenBag);
            codeGenerator.Generate(program);
            overlay.AddRemapped(diagnostics, codegenBag);
            if (diagnostics.HasErrors) return null;
            return codeGenerator.GetIRText();
        }
        else
        {
            var codeGenerator = new IRCodeGenerator(diagnostics);
            codeGenerator.Generate(program);
            if (diagnostics.HasErrors) return null;
            return codeGenerator.GetIRText();
        }
    }

    /// <summary>
    /// Links explicit assemblies plus any declared in the source via
    /// <c>&lt;AssemblyRef("Name")&gt;</c> / <c>&lt;AssemblyRef(Path: "x.dll")&gt;</c>.
    /// </summary>
    private static void LinkAssemblies(
        Contract.Compiler.AST.Program program,
        string? fileName,
        IEnumerable<Assembly>? linkedAssemblies,
        DiagnosticBag diagnostics,
        IEnumerable<string> reservedNames)
        => ClrReferenceLoader.LinkFromProgram(program, fileName, linkedAssemblies, diagnostics, reservedNames);

    private static Contract.Compiler.AST.Program ParseProgram(string source, DiagnosticBag diagnostics)
    {
        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.Tokenize().ToList();
        var parser = new Parser(tokens, diagnostics);
        return parser.Parse();
    }

    private static Contract.Compiler.AST.Program ParseProgramMapped(string source, string? fileName,
        DiagnosticBag diagnostics)
    {
        var lexer = new Lexer(source, diagnostics, fileName);
        var tokens = lexer.Tokenize().ToList();
        var parser = new Parser(tokens, diagnostics, fileName);
        return parser.Parse();
    }

    /// <summary>
    /// Compiles a .ct file to ORBT binary bytes (.orbt).
    /// </summary>
    public static byte[]? CompileFileToBinary(string path, out DiagnosticBag diagnostics, IEnumerable<Assembly>? bindingAssemblies = null, IEnumerable<Assembly>? linkedAssemblies = null)
    {
        var text = CompileFile(path, out diagnostics, bindingAssemblies, linkedAssemblies: linkedAssemblies);
        if (text == null) return null;
        var module = OilFileReader.ParseString(text);
        return new ORBTWriter().WriteModule(module);
    }

    /// <summary>Compiles a .ct file to an ORBT module object.</summary>
    public static ObjektRT.Core.Model.ORBTModule? CompileFileToModule(string path, out DiagnosticBag diagnostics, IEnumerable<Assembly>? bindingAssemblies = null, IEnumerable<Assembly>? linkedAssemblies = null)
    {
        var text = CompileFile(path, out diagnostics, bindingAssemblies, linkedAssemblies: linkedAssemblies);
        if (text == null) return null;
        return OilFileReader.ParseString(text);
    }

    /// <summary>
    /// Compiles a .ct source string to an ORBT module object. Pass a
    /// <paramref name="fileName"/> to resolve <c>import</c>s relative to that
    /// path; pass null to compile a self-contained inline source.
    /// </summary>
    public static ObjektRT.Core.Model.ORBTModule? CompileSourceToModule(string source, string? fileName, out DiagnosticBag diagnostics, IEnumerable<Assembly>? bindingAssemblies = null, IEnumerable<Assembly>? linkedAssemblies = null)
    {
        var text = CompileSource(source, fileName, out diagnostics, bindingAssemblies, linkedAssemblies: linkedAssemblies);
        if (text == null) return null;
        return OilFileReader.ParseString(text);
    }
}
