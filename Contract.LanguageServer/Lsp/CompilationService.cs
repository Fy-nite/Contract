using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Contract.Compiler;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.Parsing;
using Contract.Compiler.Semantics;
using Contract.Compiler.StandardLibrary;

namespace Contract.LanguageServer.Lsp;

/// <summary>One parsed source file (main document or an import).</summary>
public class ParsedFile
{
    public required string Path { get; init; }   // absolute path, or uri key for untitled docs
    public required string Source { get; init; }
    public required List<Token> Tokens { get; init; }
    public required Program Program { get; init; }
    /// <summary>True for lines in <see cref="Program"/> inserted by compile-time hooks.</summary>
    public IReadOnlyList<bool>? GeneratedLines { get; init; }
    /// <summary>Generated expanded line (1-based) -> original attribute-application line.</summary>
    public IReadOnlyList<int>? GeneratedLineToOriginal { get; init; }
    /// <summary>Generated expanded line -> original attribute-name column.</summary>
    public IReadOnlyList<int>? GeneratedColumnToOriginal { get; init; }
    /// <summary>Generated expanded line -> attribute name that produced it.</summary>
    public IReadOnlyList<string?>? GeneratedBy { get; init; }
}

/// <summary>The outcome of compiling one document: merged program, per-file artifacts, diagnostics.</summary>
public class CompilationResult
{
    public required string MainUri { get; init; }
    public required List<Token> MainTokens { get; init; }
    public required Program Program { get; init; }
    public required Dictionary<string, ParsedFile> Files { get; init; }   // normalized path -> parsed file
    public required DiagnosticBag Diagnostics { get; init; }
    public required SymbolTable SymbolTable { get; init; }
    public int Version { get; init; }

    public ParsedFile? MainFile { get; init; }

    public List<Token>? TokensFor(string? filePathOrUri)
    {
        if (filePathOrUri == null) return MainTokens;
        string key = TextUtility.NormalizePath(filePathOrUri);
        return Files.TryGetValue(key, out var f) ? f.Tokens : null;
    }
}

/// <summary>
/// Runs the lex → parse → analyze pipeline for a document and its imports, all in
/// memory. Keeps per-file tokens and programs so the language server can attribute
/// diagnostics and build a symbol index. Code generation is intentionally skipped —
/// the editor only needs semantic diagnostics, not IR.
/// </summary>
public class CompilationService
{
    private readonly DocumentStore _store;
    private readonly List<System.Reflection.Assembly> _extraBindings = new();
    private readonly List<string> _bindingPaths = new();
    private string? _projectRoot;  // Project root for namespace import resolution

    /// <summary>Extra search roots (installed <c>.coi</c> package dirs) that
    /// compiled references can be found in by path.</summary>
    public static readonly List<string> PackageSearchRoots = new();

    public CompilationService(DocumentStore store)
    {
        _store = store;
    }

    /// <summary>Last successful/failed project compile keyed by project root (or
    /// standalone file path) for incremental reuse of parsed ASTs/analysis.</summary>
    private readonly Dictionary<string, ProjectCompileResult> _lastCompiled =
        new(StringComparer.OrdinalIgnoreCase);

    private static T? LookupMap<T>(Dictionary<string, T> maps, string path) where T : class
    {
        if (maps.TryGetValue(path, out var direct)) return direct;
        string key = ProjectCompiler.PathKey(path);
        foreach (var kv in maps)
        {
            if (ProjectCompiler.PathKey(kv.Key) == key) return kv.Value;
        }
        return null;
    }

    /// <summary>Drops cached incremental state (e.g. after installing/removing packages).</summary>
    public void InvalidateCache() => _lastCompiled.Clear();

    /// <summary>Sets the project root directory for namespace import resolution.</summary>
    public void SetProjectRoot(string projectRoot)
    {
        _projectRoot = projectRoot;
        PrepareProject(projectRoot);
    }

    /// <summary>Project roots whose <c>.coi</c> packages/bindings are already registered.</summary>
    private readonly HashSet<string> _preparedProjects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ensures the project's installed <c>.coi</c> packages (namespace →
    /// module maps and <c>[ClassBinding]</c> assemblies) are registered —
    /// the same environment the CLI sets up before compiling. Idempotent.
    /// </summary>
    private void PrepareProject(string projectRoot)
    {
        string rootKey = Path.GetFullPath(projectRoot);
        if (!_preparedProjects.Add(rootKey)) return;

        try
        {
            foreach (var root in CoiResolver.RegisterPackages(rootKey))
                AddPackageSearchRoot(root);

            foreach (var bindingPath in CoiResolver.InstalledBindingAssemblies(rootKey))
                AddBindingAssemblyPath(bindingPath);
        }
        catch { /* a malformed package tree must not break compilation */ }
    }

    /// <summary>Registers a binding assembly file path for metadata-only
    /// compile-time inspection (the file is never loaded/pinned in the LSP).</summary>
    public void AddBindingAssemblyPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full;
        try { full = Path.GetFullPath(path); } catch { return; }
        if (!File.Exists(full)) return;
        if (!_bindingPaths.Contains(full, StringComparer.OrdinalIgnoreCase))
            _bindingPaths.Add(full);
    }

    /// <summary>Walks up from a directory to the nearest <c>contract.ctproj</c>.</summary>
    private static string? FindProjectRoot(string? startDir)
    {
        if (string.IsNullOrEmpty(startDir)) return null;
        var dir = new DirectoryInfo(startDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ContractProject.FileName)))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    public void AddPackageSearchRoot(string root)
    {
        if (!PackageSearchRoots.Contains(root)) PackageSearchRoots.Add(root);
    }

    /// <summary>Registers a custom host binding assembly so its
    /// <c>[ClassBinding]</c> modules resolve in editor diagnostics.</summary>
    public void RegisterBindingAssembly(System.Reflection.Assembly assembly)
    {
        string? location = string.IsNullOrEmpty(assembly.Location) ? null : Path.GetFullPath(assembly.Location);
        if (location != null && _extraBindings.Any(a =>
                string.Equals(a.Location, location, StringComparison.OrdinalIgnoreCase)))
            return;
        _extraBindings.Add(assembly);
    }

    public CompilationResult Compile(Document doc)
    {
        // One project compilation path shared with `ccl build`: the nearest
        // contract.ctproj decides sources, assembly-link and package bindings.
        string? projectRoot = doc.Path != null
            ? FindProjectRoot(Path.GetDirectoryName(doc.Path))
            : null;
        projectRoot ??= _projectRoot;

        ContractProject? project = null;
        if (projectRoot != null)
        {
            PrepareProject(projectRoot);
            try { project = ContractProject.Load(projectRoot); }
            catch (FormatException) { project = null; }
        }

        if (doc.Path != null)
        {
            var options = new ProjectCompileOptions
            {
                SourceProvider = path => _store.GetSourceByPath(path),
                ExtraBindingAssemblies = _extraBindings,
                ExtraBindingAssemblyPaths = _bindingPaths,
                RegisterPackages = false,      // PrepareProject already did this
                LoadBindingAssemblies = false,
                ExtraImportRoots = PackageSearchRoots,
                AnalyzeWithErrors = true,       // keep symbols while typing
            };

            ProjectCompileResult compiled;
            string cacheKey = project != null
                ? "project:" + ProjectCompiler.PathKey(project.RootPath!)
                : "file:" + ProjectCompiler.PathKey(doc.Path);
            ProjectCompileResult? previous = _lastCompiled.TryGetValue(cacheKey, out var cachedResult)
                ? cachedResult
                : null;

            if (project != null)
            {
                compiled = ProjectCompiler.Compile(project, new ProjectCompileOptions
                {
                    SourceProvider = options.SourceProvider,
                    ExtraBindingAssemblies = options.ExtraBindingAssemblies,
                    ExtraBindingAssemblyPaths = options.ExtraBindingAssemblyPaths,
                    RegisterPackages = false,
                    LoadBindingAssemblies = false,
                    ExtraImportRoots = options.ExtraImportRoots,
                    AnalyzeWithErrors = true,
                    ExtraSourceFiles = new[] { doc.Path },
                    AnalysisMainFile = project.MainPath != null && File.Exists(project.MainPath)
                        ? project.MainPath
                        : doc.Path,
                    PreviousResult = previous,
                });
            }
            else
            {
                options = new ProjectCompileOptions
                {
                    SourceProvider = options.SourceProvider,
                    ExtraBindingAssemblies = options.ExtraBindingAssemblies,
                    ExtraBindingAssemblyPaths = options.ExtraBindingAssemblyPaths,
                    RegisterPackages = false,
                    LoadBindingAssemblies = false,
                    ExtraImportRoots = options.ExtraImportRoots,
                    AnalyzeWithErrors = true,
                    PreviousResult = previous,
                };
                compiled = ProjectCompiler.CompileFile(doc.Path, options);
            }
            _lastCompiled[cacheKey] = compiled;

            var files = new Dictionary<string, ParsedFile>(StringComparer.Ordinal);
            foreach (var (key, file) in compiled.Files)
            {
                string sourceForEditor = file.Source;
                var tokensForEditor = file.Tokens;
                if (compiled.OriginalSources.TryGetValue(file.Path, out var originalSource)
                    && !string.Equals(originalSource, file.Source, StringComparison.Ordinal))
                {
                    // Compile-time attribute hooks expanded the source; the editor
                    // still shows the original text, so index/highlight against it.
                    sourceForEditor = originalSource;
                    var discard = new DiagnosticBag();
                    tokensForEditor = new Lexer(originalSource, discard, file.Path).Tokenize().ToList();
                }
                files[key] = new ParsedFile
                {
                    Path = file.Path,
                    Source = sourceForEditor,
                    Tokens = tokensForEditor,
                    Program = file.Program,
                    GeneratedLines = LookupMap(compiled.GeneratedSourceLines, file.Path),
                    GeneratedLineToOriginal = LookupMap(compiled.GeneratedLineToOriginal, file.Path),
                    GeneratedColumnToOriginal = LookupMap(compiled.GeneratedColumnToOriginal, file.Path),
                    GeneratedBy = LookupMap(compiled.GeneratedBy, file.Path),
                };
            }

            var mainKey = TextUtility.NormalizePath(doc.Path);
            var mainFile = files.GetValueOrDefault(mainKey);

            return new CompilationResult
            {
                MainUri = doc.Uri,
                MainTokens = mainFile?.Tokens ?? new List<Token>(),
                Program = compiled.Program,
                Files = files,
                Diagnostics = compiled.Diagnostics,
                SymbolTable = compiled.SymbolTable,
                Version = doc.Version,
                MainFile = mainFile,
            };
        }

        // Untitled document: parse standalone in memory (no import resolution).
        var diagnostics = new DiagnosticBag { SourceCode = doc.Text };
        var symbolTable = new SymbolTable();
        StdlibCatalog.RegisterInto(symbolTable);
        foreach (var asm in _extraBindings)
            symbolTable.RegisterAssembly(asm);
        using var metadata = new MetadataAssemblySession(_bindingPaths);
        foreach (var path in _bindingPaths)
        {
            var bindingAsm = metadata.LoadFromPath(path);
            if (bindingAsm != null) symbolTable.RegisterAssembly(bindingAsm);
        }

        var loader = new ProgramLoader(_store, diagnostics);
        var untitledFiles = loader.Load(doc);
        var merged = new Program(1, 1);
        foreach (var file in untitledFiles.Values)
        {
            merged.Contracts.AddRange(file.Program.Contracts);
            merged.Structs.AddRange(file.Program.Structs);
            merged.Enums.AddRange(file.Program.Enums);
            merged.Functions.AddRange(file.Program.Functions);
            merged.Imports.AddRange(file.Program.Imports);
            merged.NamespaceImports.AddRange(file.Program.NamespaceImports);
        }
        foreach (var extModule in untitledFiles.Values.SelectMany(f => f.Program.ExternalModules))
            Contract.Compiler.CompiledReferenceLoader.Synthesize(extModule, merged);

        var analyzer = new SemanticAnalyzer(symbolTable, diagnostics, null, isExecutable: true, metadata);
        analyzer.Analyze(merged);

        var mainUntitled = untitledFiles.GetValueOrDefault(doc.Uri);
        return new CompilationResult
        {
            MainUri = doc.Uri,
            MainTokens = mainUntitled?.Tokens ?? new List<Token>(),
            Program = merged,
            Files = untitledFiles,
            Diagnostics = diagnostics,
            SymbolTable = symbolTable,
            Version = doc.Version,
            MainFile = mainUntitled,
        };
    }

    /// <summary>
    /// Incremental compile: returns the cached result when the document
    /// hasn't changed; otherwise recompiles. Compilation is project-scoped
    /// (like `ccl build`), so a change can affect any file in the project and
    /// the old per-file merge is no longer valid.
    /// </summary>
    public CompilationResult CompileIncremental(Document doc, CompilationResult? cached)
    {
        if (cached != null && cached.Version == doc.Version && cached.MainUri == doc.Uri)
            return cached;
        return Compile(doc);
    }
}

/// <summary>
/// Recursively loads a document and its imports (from the document store first,
/// falling back to disk), mirroring CompilerDriver's merge behavior but retaining
/// per-file artifacts.
/// </summary>
public class ProgramLoader
{
    private readonly DocumentStore _store;
    private readonly DiagnosticBag _diagnostics;
    private readonly Dictionary<string, ParsedFile> _files = new();
    private string? _mainPath;
    private string? _projectRoot;  // Project root for scanning all source directories

    // Parsed compiled modules (.orbt/.oil), keyed by normalized path and
    // validated against (last-write-time, length). A ProgramLoader instance
    // lives for one compilation, so without this cache every compile —
    // including every keystroke-triggered incremental compile — re-reads and
    // re-deserializes every imported module from disk. With an installed
    // facade package that is dozens of modules and measured ~90% of compile
    // time. ModuleNode instances are treated read-only downstream
    // (synthesis only reads them; the analyzer works on the synthesized
    // declarations), so sharing one parsed module across compilations is
    // safe. Static because loaders are per-compile.
    private static readonly Dictionary<string, (long Ticks, long Length, ObjektRT.Core.AST.ModuleNode Module)> _moduleCache = new();
    private static readonly object _moduleCacheGate = new();

    private static ObjektRT.Core.AST.ModuleNode ParseModuleCached(string normalizedPath)
    {
        var info = new FileInfo(normalizedPath);
        long ticks = info.LastWriteTimeUtc.Ticks;
        long length = info.Length;
        lock (_moduleCacheGate)
        {
            if (_moduleCache.TryGetValue(normalizedPath, out var hit)
                && hit.Ticks == ticks && hit.Length == length)
                return hit.Module;
        }
        var module = Contract.Compiler.CompiledReferenceLoader.ParseModule(normalizedPath);
        lock (_moduleCacheGate)
        {
            if (_moduleCache.Count > 512)
                _moduleCache.Clear();
            _moduleCache[normalizedPath] = (ticks, length, module);
        }
        return module;
    }

    public ProgramLoader(DocumentStore store, DiagnosticBag diagnostics)
    {
        _store = store;
        _diagnostics = diagnostics;
    }

    /// <summary>Sets the project root directory for namespace import resolution.</summary>
    public void SetProjectRoot(string projectRoot)
    {
        _projectRoot = projectRoot;
    }

    /// <summary>
    /// Loads the document and all files in scope. When
    /// <paramref name="projectSourceFiles"/> is supplied (a project build),
    /// every project source is loaded too — matching <c>ccl build</c>, where
    /// the compiler sees the whole project rather than just the open file's
    /// import graph. Open buffers in the document store win over disk for any
    /// path, so unsaved edits in sibling files are honored.
    /// </summary>
    public Dictionary<string, ParsedFile> Load(Document main, IEnumerable<string>? projectSourceFiles = null)
    {
        _mainPath = main.Path;
        if (main.Path != null)
        {
            if (projectSourceFiles != null)
            {
                foreach (var projectFile in projectSourceFiles)
                {
                    string abs = Contract.Compiler.ImportResolver.NormalizeAbsolutePath(projectFile);
                    LoadPath(abs, null);
                }
            }
            LoadPath(main.Path, main.Text); // main doc always comes from memory
        }
        else
        {
            // Untitled document: parse it standalone (no import resolution).
            var file = ParseFile(main.Uri, main.Text, main.Uri);
            _files[main.Uri] = file;
        }
        return _files;
    }

    /// <summary>
    /// Search roots for Python-style namespace imports, after the importing
    /// file's own directory: the main document's directory, then the CWD,
    /// and optionally the project root for library projects.
    /// </summary>
    private IEnumerable<string> ExtraSearchRoots()
    {
        string? mainDir = _mainPath != null
            ? Path.GetDirectoryName(Contract.Compiler.ImportResolver.NormalizeAbsolutePath(_mainPath))
            : null;
        if (!string.IsNullOrEmpty(mainDir)) yield return mainDir;

        // Add project root to search all source directories (library projects)
        if (!string.IsNullOrEmpty(_projectRoot) && Directory.Exists(_projectRoot))
            yield return _projectRoot;

        foreach (var root in CompilationService.PackageSearchRoots)
            yield return root;
        yield return Environment.CurrentDirectory;
    }

    private void LoadPath(string absolutePath, string? inMemorySource)
    {
        string normalized = Contract.Compiler.ImportResolver.NormalizeAbsolutePath(absolutePath);
        string key = TextUtility.NormalizePath(normalized);
        if (_files.ContainsKey(key)) return;

        // Compiled module reference (.orbt/.oil/.oir) — parse the module and
        // record it for static linking + synthetic declarations. Not source text.
        if (inMemorySource == null && Contract.Compiler.CompiledReferenceLoader.IsCompiledReference(normalized))
        {
            if (!File.Exists(normalized))
            {
                _diagnostics.AddError($"Imported module not found: {absolutePath}", 0, 0);
                return;
            }
            try
            {
                var module = ParseModuleCached(normalized);
                var prog = new Program(1, 1);
                prog.ExternalModules.Add(module);
                _files[key] = new ParsedFile { Path = normalized, Source = "", Tokens = new List<Token>(), Program = prog };
            }
            catch (Exception ex)
            {
                _diagnostics.AddError($"Error loading module {absolutePath}: {ex.Message}", 0, 0);
            }
            return;
        }

        string? source = inMemorySource
            ?? _store.GetSourceByPath(normalized)
            ?? (File.Exists(normalized) ? File.ReadAllText(normalized) : null);

        if (source == null)
        {
            _diagnostics.AddError($"Imported file not found: {absolutePath}", 0, 0);
            return;
        }

        var file = ParseFile(normalized, source, normalized);
        _files[key] = file;

        // Quoted file imports resolve relative to this file's directory.
        foreach (var import in file.Program.Imports)
        {
            string? importedFilePath = Contract.Compiler.ImportResolver.ResolveImport(import, normalized, ExtraSearchRoots());
            if (importedFilePath == null)
            {
                _diagnostics.AddError($"Imported file not found: {import}", 0, 0);
                continue;
            }
            LoadPath(importedFilePath, null);
        }

        // Namespace imports (`import ovh.finite.hello.Terminal;`) also map to
        // files by location (dots → directory separators), Python-style.
        // A namespace may span several files/modules (a .coi package maps one
        // namespace to a whole module tree, Java `import pkg.*`-style), so every
        // module that populates it is loaded. Stdlib-only namespace imports have
        // no file — that's fine, they still register for name resolution.
        foreach (var ns in file.Program.NamespaceImports)
        {
            foreach (string nsFile in Contract.Compiler.ImportResolver.ResolveNamespaceFiles(ns, normalized, ExtraSearchRoots()))
            {
                if (!File.Exists(nsFile)) continue;
                LoadPath(nsFile, null);
            }
        }
    }

    private ParsedFile ParseFile(string path, string source, string diagnosticFile)
    {
        _diagnostics.SetSource(diagnosticFile, source);
        var lexer = new Lexer(source, _diagnostics, diagnosticFile);
        var tokens = lexer.Tokenize().ToList();
        var parser = new Parser(tokens, _diagnostics, diagnosticFile);
        var program = parser.Parse();
        return new ParsedFile { Path = path, Source = source, Tokens = tokens, Program = program };
    }
}
