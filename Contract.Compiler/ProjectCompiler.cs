using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.StandardLibrary;

namespace Contract.Compiler;

/// <summary>Options for <see cref="ProjectCompiler"/>.</summary>
public class ProjectCompileOptions
{
    /// <summary>Optional in-memory overlay consulted with the absolute path before
    /// reading disk (the language server supplies open buffers). Return null to
    /// fall back to disk.</summary>
    public Func<string, string?>? SourceProvider { get; init; }

    /// <summary>Additional already-loaded runtime binding assemblies (custom host bindings).
    /// Their metadata is snapshotted without loading any new files.</summary>
    public IEnumerable<Assembly>? ExtraBindingAssemblies { get; init; }

    /// <summary>Additional binding assembly file paths (read metadata-only and
    /// disposed after compile, never pinned in the process).</summary>
    public IEnumerable<string>? ExtraBindingAssemblyPaths { get; init; }

    /// <summary>Load the project's installed <c>.coi</c> binding assemblies.</summary>
    public bool LoadBindingAssemblies { get; init; } = true;

    /// <summary>Register installed <c>.coi</c> package namespaces/search roots.</summary>
    public bool RegisterPackages { get; init; } = true;

    /// <summary>Extra source files to include even when not matched by Sources/Main
    /// (e.g. an LSP document open inside the project).</summary>
    public IEnumerable<string>? ExtraSourceFiles { get; init; }

    /// <summary>Extra import search roots in addition to the project's own
    /// (<c>ImportRoots</c>, package roots, source dirs).</summary>
    public IEnumerable<string>? ExtraImportRoots { get; init; }

    /// <summary>Run semantic analysis even when parse/link errors exist, so the editor
    /// still gets partial symbol information while typing.</summary>
    public bool AnalyzeWithErrors { get; init; }

    /// <summary>Generate ObjektIR text when the compilation succeeds.</summary>
    public bool GenerateCode { get; init; }

    /// <summary>File passed to the analyzer as the program's main source for
    /// entry-point / dead-code diagnostics (defaults to the project's Main file).</summary>
    public string? AnalysisMainFile { get; init; }

    /// <summary>Override the project's executable/library mode.</summary>
    public bool? IsExecutableOverride { get; init; }

    /// <summary>Previous compile result for the same project/file to reuse parsed
    /// ASTs and semantic analysis for unchanged files. Incremental analysis only
    /// runs when changed files keep their public declaration signatures.</summary>
    public ProjectCompileResult? PreviousResult { get; init; }
}

/// <summary>The outcome of compiling a project or single file through the shared pipeline.</summary>
public class ProjectCompileResult
{
    public required ContractProject? Project { get; init; }
    public required Program Program { get; init; }
    /// <summary>Parsed per-file artifacts keyed by normalized path.</summary>
    public required Dictionary<string, ParsedSourceFile> Files { get; init; }
    public required DiagnosticBag Diagnostics { get; init; }
    public required SymbolTable SymbolTable { get; init; }
    public string? IrText { get; init; }
    public List<Assembly> BindingAssemblies { get; init; } = new();
    public List<string> BindingAssemblyPaths { get; init; } = new();
    public string? MainFilePath { get; init; }
    /// <summary>Per-file public-declaration signature hashes (computed from the
    /// freshly parsed AST before analysis) used to validate incremental reuse.</summary>
    public Dictionary<string, string> FileSignatures { get; init; } = new();
    /// <summary>Expanded source per file after compile-time attribute hooks ran
    /// (identical to the input sources when no hooks emitted code).</summary>
    public Dictionary<string, string> ExpandedSources { get; init; } = new();
    /// <summary>The original source per file before compile-time expansion.</summary>
    public Dictionary<string, string> OriginalSources { get; init; } = new();
    /// <summary>True when at least one compile-time attribute hook ran.</summary>
    public bool HadCompileTimeHooks { get; init; }
    /// <summary>Expanded line -> original line per source file (when expanded).</summary>
    public Dictionary<string, IReadOnlyList<int>> SourceLineMaps { get; init; } = new();
    /// <summary>True for expanded lines inserted by compile-time hooks.</summary>
    public Dictionary<string, IReadOnlyList<bool>> GeneratedSourceLines { get; init; } = new();
    /// <summary>Generated expanded line -> original attribute-application line.</summary>
    public Dictionary<string, IReadOnlyList<int>> GeneratedLineToOriginal { get; init; } = new();
    /// <summary>Generated expanded line -> original attribute-name column.</summary>
    public Dictionary<string, IReadOnlyList<int>> GeneratedColumnToOriginal { get; init; } = new();
    /// <summary>Generated expanded line -> attribute name that produced it.</summary>
    public Dictionary<string, IReadOnlyList<string?>> GeneratedBy { get; init; } = new();
    public bool Success => !Diagnostics.HasErrors;
    public string? ProjectRoot => Project?.RootPath;
}

/// <summary>
/// The single project compilation pipeline shared by <c>ccl build</c>, solution
/// builds, the compiler test runner and the language server:
/// load sources (+ imports) → assembly-link → analyze → (optionally) emit IR.
/// </summary>
public static class ProjectCompiler
{
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Normalized dictionary key for a path (case-folded on Windows).</summary>
    public static string PathKey(string path)
    {
        string full = ImportResolver.NormalizeAbsolutePath(path);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    /// <summary>Expands the project's Sources globs plus its Main file when it exists.</summary>
    public static List<string> CollectProjectSources(ContractProject project)
    {
        var files = new List<string>();
        if (project.Sources != null)
        {
            foreach (var pattern in project.Sources)
            {
                files.AddRange(ContractProject.ExpandGlob(project.RootPath!, pattern)
                    .Where(f => f.EndsWith(".ct", StringComparison.OrdinalIgnoreCase)));
            }
        }
        if (!string.IsNullOrEmpty(project.Main) && project.MainPath != null && File.Exists(project.MainPath))
            files.Add(project.MainPath);

        return files
            .Select(ImportResolver.NormalizeAbsolutePath)
            .Distinct(PathComparer)
            .ToList();
    }

    internal sealed class ProjectEnvironment
    {
        public List<string> PackageRoots { get; } = new();
        public List<string> BindingAssemblyPaths { get; } = new();
        public List<Assembly> RuntimeBindings { get; } = new();
    }

    private static ProjectEnvironment PrepareEnvironment(string? projectRoot, ProjectCompileOptions options)
    {
        var env = new ProjectEnvironment();
        var seenPaths = new HashSet<string>(PathComparer);
        var seenAsm = new HashSet<string>(PathComparer);

        void AddBindingPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            if (!File.Exists(full)) return;
            if (seenPaths.Add(full)) env.BindingAssemblyPaths.Add(full);
        }

        void AddRuntimeBinding(Assembly asm)
        {
            string key;
            try { key = string.IsNullOrEmpty(asm.Location) ? asm.FullName ?? asm.GetHashCode().ToString() : Path.GetFullPath(asm.Location); }
            catch { key = asm.FullName ?? asm.GetHashCode().ToString(); }
            if (seenAsm.Add(key)) env.RuntimeBindings.Add(asm);
        }

        if (projectRoot != null)
        {
            if (options.RegisterPackages)
            {
                try { env.PackageRoots.AddRange(CoiResolver.RegisterPackages(projectRoot)); }
                catch { /* malformed package tree must not break compilation */ }
            }
            if (options.LoadBindingAssemblies)
            {
                foreach (var path in CoiResolver.InstalledBindingAssemblies(projectRoot))
                    AddBindingPath(path);
            }
            // NuGet-restored project assemblies are always part of the
            // reference set (even when the caller pre-registered package
            // binding paths): [ClassBinding] modules register through the
            // symbol table, and every restored DLL is available to
            // <ClrImport>/<AssemblyRef>/LinkAssemblies resolution by name.
            foreach (var path in NuGetResolver.GetRestoredAssemblyPaths(projectRoot))
                AddBindingPath(path);
        }

        if (options.ExtraBindingAssemblyPaths != null)
            foreach (var path in options.ExtraBindingAssemblyPaths)
                AddBindingPath(path);

        if (options.ExtraBindingAssemblies != null)
            foreach (var asm in options.ExtraBindingAssemblies)
                if (asm != null) AddRuntimeBinding(asm);

        return env;
    }

    internal static SymbolTable CreateSymbolTable(ProjectEnvironment env, MetadataAssemblySession metadata)
    {
        var symbolTable = new SymbolTable();
        StdlibCatalog.RegisterInto(symbolTable);
        foreach (var asm in env.RuntimeBindings)
            symbolTable.RegisterAssembly(asm);
        foreach (var path in env.BindingAssemblyPaths)
        {
            var asm = metadata.LoadFromPath(path);
            if (asm != null) symbolTable.RegisterAssembly(asm);
        }
        return symbolTable;
    }

    internal static List<Assembly> LoadLinkAssemblies(IReadOnlyList<string> linkPaths, MetadataAssemblySession metadata)
    {
        var result = new List<Assembly>();
        foreach (var path in linkPaths)
        {
            var asm = metadata.LoadFromPath(path);
            if (asm != null) result.Add(asm);
        }
        return result;
    }

    private sealed class LoadAttempt
    {
        public required DiagnosticBag Diagnostics { get; init; }
        public required CompilerDriver Driver { get; init; }
        public required Program Program { get; init; }
        public required SymbolTable SymbolTable { get; init; }
        public HashSet<string>? ChangedFiles { get; set; }
        public Dictionary<string, string>? Signatures { get; set; }
        public ProjectCompileResult? ReusableResult { get; set; }
    }

    private static LoadAttempt ExecuteLoad(
        string? mainFilePath,
        string projectRoot,
        IReadOnlyList<string> sourceFiles,
        bool hasMain,
        ProjectEnvironment env,
        MetadataAssemblySession metadata,
        IReadOnlyList<Diagnostic> linkErrors,
        ProjectCompileOptions options,
        ProjectCompileResult? previous,
        bool allowReuse)
    {
        var diagnostics = new DiagnosticBag();
        foreach (var d in linkErrors) diagnostics.AddDiagnostic(d);
        var symbolTable = CreateSymbolTable(env, metadata);

        var extraRoots = env.PackageRoots.Concat(options.ExtraImportRoots ?? Array.Empty<string>());
        var reuseMap = allowReuse && previous != null ? previous.Files : null;
        var driver = new CompilerDriver(diagnostics, options.SourceProvider, extraRoots, reuseMap);

        // mainFilePath is the raw MainPath default (src/main.ct) even when no
        // such file exists — branch on hasMain so library projects (no Main)
        // take the glob overload instead of erroring on a phantom entry file.
        Program program = hasMain && mainFilePath != null
            ? driver.Compile(mainFilePath, sourceFiles)
            : driver.Compile(sourceFiles, projectRoot);

        var attempt = new LoadAttempt
        {
            Diagnostics = diagnostics,
            Driver = driver,
            Program = program,
            SymbolTable = symbolTable,
        };

        // Index the current per-file artifacts by normalized key.
        var currentByKey = new Dictionary<string, ParsedSourceFile>(PathComparer);
        foreach (var (path, file) in driver.Files)
            currentByKey[PathKey(path)] = file;

        if (allowReuse && previous != null)
        {
            // File set (including compiled references/imports) must be identical;
            // otherwise a new/removed import invalidates the incremental state.
            if (currentByKey.Count != previous.Files.Count
                || !previous.Files.Keys.All(currentByKey.ContainsKey))
                return attempt; // ChangedFiles stays null => caller retries fresh.

            var changed = new HashSet<string>(PathComparer);
            var signatures = new Dictionary<string, string>(previous.FileSignatures, PathComparer);
            foreach (var (key, file) in currentByKey)
            {
                if (driver.ReusedSourceFileKeys.Contains(key))
                    continue; // unchanged content, cached AST reused
                if (!driver.SourceFileKeys.Contains(key))
                    continue; // compiled reference handled by module cache

                changed.Add(key);
                string sig = ComputeFileSignature(file);
                if (!previous.FileSignatures.TryGetValue(key, out var oldSig) || oldSig != sig)
                    return attempt; // public declarations changed => full re-analysis
                signatures[key] = sig;
            }

            attempt.ChangedFiles = changed;
            attempt.Signatures = signatures;
            if (changed.Count == 0)
                attempt.ReusableResult = previous;
            return attempt;
        }

        // Full compile: record pre-analysis signatures for future incremental runs.
        attempt.Signatures = currentByKey.ToDictionary(kv => kv.Key, kv => ComputeFileSignature(kv.Value), PathComparer);
        attempt.ChangedFiles = null;
        return attempt;
    }

    /// <summary>Compiles a Contract project (Sources globs / Main / imports) into a
    /// merged program with assembly-link and analysis.</summary>
    public static ProjectCompileResult Compile(ContractProject project, ProjectCompileOptions? options = null)
    {
        options ??= new ProjectCompileOptions();
        if (project.RootPath == null)
            throw new ArgumentException("Project must be loaded with a root path.", nameof(project));

        var env = PrepareEnvironment(project.RootPath, options);

        string? mainPath = project.MainPath;
        bool hasMain = !string.IsNullOrEmpty(mainPath)
            && (File.Exists(mainPath) || options.SourceProvider != null);

        var sourceFiles = CollectProjectSources(project);
        if (options.ExtraSourceFiles != null)
        {
            foreach (var extra in options.ExtraSourceFiles)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                string normalized = ImportResolver.NormalizeAbsolutePath(extra);
                if (!sourceFiles.Contains(normalized, PathComparer))
                    sourceFiles.Add(normalized);
            }
        }
        if (hasMain && !sourceFiles.Contains(mainPath!, PathComparer) && options.SourceProvider != null)
            sourceFiles.Add(ImportResolver.NormalizeAbsolutePath(mainPath!));

        var linkErrors = new DiagnosticBag();
        var linkPaths = ClrReferenceLoader.ResolveProjectLinkAssemblyPaths(project, env.BindingAssemblyPaths, linkErrors);
        var linkErrorList = linkErrors.Diagnostics.ToList();

        using var metadata = new MetadataAssemblySession(env.BindingAssemblyPaths.Concat(linkPaths));

        if (project.IsExecutable && !hasMain)
        {
            var diagnostics = new DiagnosticBag();
            foreach (var d in linkErrorList) diagnostics.AddDiagnostic(d);
            var symbolTable = CreateSymbolTable(env, metadata);
            diagnostics.AddError($"Project main file not found: {project.Main}", 0, 0);
            var driver = new CompilerDriver(diagnostics, options.SourceProvider,
                env.PackageRoots.Concat(options.ExtraImportRoots ?? Array.Empty<string>()));
            return BuildResult(project, new Program(1, 1), driver, diagnostics, symbolTable, env, metadata,
                mainPath: null, options, analysisMain: options.AnalysisMainFile ?? project.RootPath);
        }
        if (!hasMain && sourceFiles.Count == 0)
        {
            var diagnostics = new DiagnosticBag();
            foreach (var d in linkErrorList) diagnostics.AddDiagnostic(d);
            var symbolTable = CreateSymbolTable(env, metadata);
            diagnostics.AddError("No source files matched the project Sources globs.", 0, 0);
            var driver = new CompilerDriver(diagnostics, options.SourceProvider,
                env.PackageRoots.Concat(options.ExtraImportRoots ?? Array.Empty<string>()));
            return BuildResult(project, new Program(1, 1), driver, diagnostics, symbolTable, env, metadata,
                mainPath: null, options, analysisMain: options.AnalysisMainFile ?? project.RootPath);
        }

        var previous = options.PreviousResult;
        bool sameProject = previous != null && previous.ProjectRoot != null
            && PathKey(previous.ProjectRoot) == PathKey(project.RootPath)
            && previous.Project != null && previous.Project.IsExecutable == project.IsExecutable
            && !previous.HadCompileTimeHooks;

        LoadAttempt? attempt = null;
        if (sameProject)
            attempt = ExecuteLoad(mainPath, project.RootPath, sourceFiles, hasMain, env, metadata, linkErrorList,
                options, previous, allowReuse: true);

        if (attempt == null || (sameProject && attempt.ChangedFiles == null))
        {
            // No reusable previous result or declaration signatures changed.
            attempt = ExecuteLoad(mainPath, project.RootPath, sourceFiles, hasMain, env, metadata, linkErrorList,
                options, previous: null, allowReuse: false);
        }

        if (attempt.ReusableResult != null && (!options.GenerateCode || attempt.ReusableResult.IrText != null))
            return attempt.ReusableResult;

        // Assembly-link: project LinkAssemblies + <AssemblyRef(...)> in source,
        // same point in the pipeline as the CLI always did (before analysis).
        var linkedAssemblies = LoadLinkAssemblies(linkPaths, metadata);
        string linkAnchor = hasMain ? mainPath! : project.RootPath;
        ClrReferenceLoader.LinkFromProgram(attempt.Program, linkAnchor, linkedAssemblies, attempt.Diagnostics,
            attempt.SymbolTable.GetBoundClasses(), metadata);

        LoadAttempt Reparse(CompileTimeSourceOverlay overlay, DiagnosticBag diag)
        {
            var localDiag = new DiagnosticBag { SourceCode = diag.SourceCode };
            var symbolTable2 = CreateSymbolTable(env, metadata);
            var extraRoots = env.PackageRoots.Concat(options.ExtraImportRoots ?? Array.Empty<string>());
            var driver2 = new CompilerDriver(
                localDiag,
                path => overlay.GetSource(path) ?? options.SourceProvider?.Invoke(path),
                extraRoots,
                reuseFiles: null,
                diagnosticSourceProvider: path => overlay.GetOriginalSource(path) ?? options.SourceProvider?.Invoke(path));
            Program program2 = hasMain && mainPath != null
                ? driver2.Compile(mainPath, sourceFiles)
                : driver2.Compile(sourceFiles, project.RootPath);
            ClrReferenceLoader.LinkFromProgram(program2, linkAnchor, linkedAssemblies, localDiag,
                symbolTable2.GetBoundClasses(), metadata);
            overlay.AddRemapped(diag, localDiag);
            return new LoadAttempt
            {
                Diagnostics = diag,
                Driver = driver2,
                Program = program2,
                SymbolTable = symbolTable2,
            };
        }

        string? requestedMain = options.AnalysisMainFile ?? (hasMain ? mainPath : null);
        return BuildResult(project, attempt.Program, attempt.Driver, attempt.Diagnostics, attempt.SymbolTable, env, metadata,
            mainPath: hasMain ? mainPath : null, options, analysisMain: requestedMain,
            changedFiles: attempt.ChangedFiles, previous: attempt.ChangedFiles != null ? previous : null,
            signatures: attempt.Signatures, reparse: Reparse);
    }

    /// <summary>Compiles a loaded <see cref="ContractProject"/> given by its root or settings file.</summary>
    public static ProjectCompileResult Compile(string projectRootOrSettingsPath, ProjectCompileOptions? options = null)
    {
        var project = ContractProject.Load(projectRootOrSettingsPath)
            ?? throw new FormatException($"No project found at '{projectRootOrSettingsPath}'.");
        return Compile(project, options);
    }

    /// <summary>Compiles a single source file (and its imports) without a project, e.g. a
    /// standalone editor document or a compiler test. Runs assembly-link from
    /// <c>&lt;AssemblyRef&gt;</c> attributes before analysis.</summary>
    public static ProjectCompileResult CompileFile(string filePath, ProjectCompileOptions? options = null)
    {
        options ??= new ProjectCompileOptions();
        var env = PrepareEnvironment(null, options);
        string projectDir = Path.GetDirectoryName(ImportResolver.NormalizeAbsolutePath(filePath)) ?? Environment.CurrentDirectory;
        var sources = new List<string> { ImportResolver.NormalizeAbsolutePath(filePath) };

        using var metadata = new MetadataAssemblySession(env.BindingAssemblyPaths);

        var previous = options.PreviousResult;
        bool sameFile = previous != null && previous.Project == null
            && previous.MainFilePath != null
            && PathKey(previous.MainFilePath) == PathKey(filePath)
            && !previous.HadCompileTimeHooks;

        LoadAttempt? attempt = null;
        if (sameFile)
            attempt = ExecuteLoad(filePath, projectDir, sources, hasMain: true, env, metadata, Array.Empty<Diagnostic>(),
                options, previous, allowReuse: true);

        if (attempt == null || (sameFile && attempt.ChangedFiles == null))
        {
            attempt = ExecuteLoad(filePath, projectDir, sources, hasMain: true, env, metadata, Array.Empty<Diagnostic>(),
                options, previous: null, allowReuse: false);
        }

        if (attempt.ReusableResult != null && (!options.GenerateCode || attempt.ReusableResult.IrText != null))
            return attempt.ReusableResult;

        ClrReferenceLoader.LinkFromProgram(attempt.Program, filePath, null, attempt.Diagnostics,
            attempt.SymbolTable.GetBoundClasses(), metadata);

        LoadAttempt Reparse(CompileTimeSourceOverlay overlay, DiagnosticBag diag)
        {
            var localDiag = new DiagnosticBag { SourceCode = diag.SourceCode };
            var symbolTable2 = CreateSymbolTable(env, metadata);
            var extraRoots = env.PackageRoots.Concat(options.ExtraImportRoots ?? Array.Empty<string>());
            var driver2 = new CompilerDriver(
                localDiag,
                path => overlay.GetSource(path) ?? options.SourceProvider?.Invoke(path),
                extraRoots,
                reuseFiles: null,
                diagnosticSourceProvider: path => overlay.GetOriginalSource(path) ?? options.SourceProvider?.Invoke(path));
            var program2 = driver2.Compile(filePath, sources);
            ClrReferenceLoader.LinkFromProgram(program2, filePath, null, localDiag,
                symbolTable2.GetBoundClasses(), metadata);
            overlay.AddRemapped(diag, localDiag);
            return new LoadAttempt
            {
                Diagnostics = diag,
                Driver = driver2,
                Program = program2,
                SymbolTable = symbolTable2,
            };
        }

        string analysisMain = options.AnalysisMainFile ?? filePath;
        return BuildResult(project: null, attempt.Program, attempt.Driver, attempt.Diagnostics, attempt.SymbolTable, env, metadata,
            mainPath: filePath, options, analysisMain: analysisMain,
            isExecutable: options.IsExecutableOverride ?? true,
            changedFiles: attempt.ChangedFiles, previous: attempt.ChangedFiles != null ? previous : null,
            signatures: attempt.Signatures, reparse: Reparse);
    }

    private static ProjectCompileResult BuildResult(
        ContractProject? project,
        Program program,
        CompilerDriver driver,
        DiagnosticBag diagnostics,
        SymbolTable symbolTable,
        ProjectEnvironment env,
        MetadataAssemblySession metadata,
        string? mainPath,
        ProjectCompileOptions options,
        string? analysisMain,
        bool? isExecutable = null,
        HashSet<string>? changedFiles = null,
        ProjectCompileResult? previous = null,
        Dictionary<string, string>? signatures = null,
        Func<CompileTimeSourceOverlay, DiagnosticBag, LoadAttempt>? reparse = null)
    {
        bool executable = isExecutable ?? options.IsExecutableOverride ?? project?.IsExecutable ?? true;
        var currentProgram = program;
        var currentDriver = driver;
        var currentSymbolTable = symbolTable;
        var currentSignatures = signatures;

        void AnalyzeInto(DiagnosticBag bag, Program p, SymbolTable st, HashSet<string>? changed)
        {
            var analyzer = new Semantics.SemanticAnalyzer(st, bag, analysisMain, executable, metadata);
            analyzer.Analyze(p, changed);
        }

        void AnalyzeCurrent(Program p, SymbolTable st, HashSet<string>? changed)
        {
            DiagnosticBag analysisDiagnostics = diagnostics;
            if (options.AnalyzeWithErrors && diagnostics.HasErrors)
                analysisDiagnostics = new DiagnosticBag { SourceCode = diagnostics.SourceCode };

            AnalyzeInto(analysisDiagnostics, p, st, changed);
        }

        bool hooksCandidate = !diagnostics.HasErrors && reparse != null
            && CompileTimeHookRunner.HasHooks(currentProgram);

        if (hooksCandidate)
        {
            // Pre-analysis is kept in a scratch bag: hooks may synthesize
            // members that user code already calls, so "unknown member" errors
            // from this pass are expected to disappear after expansion.
            var preAnalysis = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
            AnalyzeInto(preAnalysis, currentProgram, currentSymbolTable, null);
        }
        else if (!diagnostics.HasErrors || options.AnalyzeWithErrors)
        {
            AnalyzeCurrent(currentProgram, currentSymbolTable, changedFiles);
        }

        // Carry forward diagnostics for files whose cached, analyzed AST was not
        // re-run. Global validation passes already re-emitted anything they own
        // (deduped by DiagnosticBag); analysis diagnostics come from here.
        if (previous != null && changedFiles != null)
        {
            foreach (var d in previous.Diagnostics.Diagnostics)
            {
                if (d.SourceFile == null) continue;
                string key;
                try { key = PathKey(d.SourceFile); } catch { continue; }
                if (changedFiles.Contains(key)) continue;
                diagnostics.AddDiagnostic(d);
            }
        }

        // Compile-time attribute hooks: run Contract hook bodies in an embedded
        // VM, apply their source edits to the overlay, and reparse/re-analyze
        // until a pass produces no edits (bounded fixpoint).
        CompileTimeSourceOverlay? overlay = null;
        bool hadCompileTimeHooks = false;
        if (hooksCandidate)
        {
            var initialSources = new Dictionary<string, string>(PathComparer);
            foreach (var file in currentDriver.Files.Values)
                initialSources[file.Path] = file.Source;
            overlay = new CompileTimeSourceOverlay(initialSources);

            const int maxHookPasses = 8;
            for (int pass = 0; pass < maxHookPasses; pass++)
            {
                if (!CompileTimeHookRunner.HasHooks(currentProgram)) break;
                bool changed = CompileTimeHookRunner.RunPass(currentProgram, diagnostics, overlay, env.RuntimeBindings);
                if (overlay.HooksExecuted > 0) hadCompileTimeHooks = true;
                if (!changed) break;

                var next = reparse(overlay, diagnostics);
                currentProgram = next.Program;
                currentDriver = next.Driver;
                currentSymbolTable = next.SymbolTable;
                currentSignatures = null;
                if (diagnostics.HasErrors) break;

                // Scratch analysis for the next hook pass; final diagnostics
                // are produced once after expansion reaches a fixpoint.
                var passAnalysis = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                AnalyzeInto(passAnalysis, currentProgram, currentSymbolTable, null);
            }

            if (!diagnostics.HasErrors)
            {
                var finalAnalysis = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                AnalyzeInto(finalAnalysis, currentProgram, currentSymbolTable, null);
                overlay.AddRemapped(diagnostics, finalAnalysis);
            }
        }

        string? irText = null;
        if (options.GenerateCode && !diagnostics.HasErrors)
        {
            if (overlay != null)
            {
                var codegenBag = new DiagnosticBag { SourceCode = diagnostics.SourceCode };
                var codeGenerator = new CodeGen.IRCodeGenerator(codegenBag);
                codeGenerator.Generate(currentProgram);
                overlay.AddRemapped(diagnostics, codegenBag);
                if (!diagnostics.HasErrors)
                    irText = codeGenerator.GetIRText();
            }
            else
            {
                var codeGenerator = new CodeGen.IRCodeGenerator(diagnostics);
                codeGenerator.Generate(currentProgram);
                if (!diagnostics.HasErrors)
                    irText = codeGenerator.GetIRText();
            }
        }

        var files = new Dictionary<string, ParsedSourceFile>(PathComparer);
        foreach (var file in currentDriver.Files.Values)
            files[PathKey(file.Path)] = file;

        var expandedSources = new Dictionary<string, string>(PathComparer);
        var originalSources = new Dictionary<string, string>(PathComparer);
        var sourceLineMaps = new Dictionary<string, IReadOnlyList<int>>(PathComparer);
        var generatedSourceLines = new Dictionary<string, IReadOnlyList<bool>>(PathComparer);
        var generatedLineToOriginal = new Dictionary<string, IReadOnlyList<int>>(PathComparer);
        var generatedColumnToOriginal = new Dictionary<string, IReadOnlyList<int>>(PathComparer);
        var generatedBy = new Dictionary<string, IReadOnlyList<string?>>(PathComparer);
        if (overlay != null)
        {
            foreach (var (path, src) in overlay.ExpandedSources) expandedSources[path] = src;
            foreach (var (path, src) in overlay.OriginalSources) originalSources[path] = src;
            foreach (var (path, map) in overlay.LineMaps) sourceLineMaps[path] = map;
            foreach (var (path, map) in overlay.GeneratedLineMaps) generatedSourceLines[path] = map;
            foreach (var (path, map) in overlay.GeneratedLineToOriginalMaps) generatedLineToOriginal[path] = map;
            foreach (var (path, map) in overlay.GeneratedColumnToOriginalMaps) generatedColumnToOriginal[path] = map;
            foreach (var (path, map) in overlay.GeneratedByMaps) generatedBy[path] = map;
        }
        else
        {
            foreach (var file in currentDriver.Files.Values)
            {
                expandedSources[file.Path] = file.Source;
                originalSources[file.Path] = file.Source;
            }
        }

        return new ProjectCompileResult
        {
            Project = project,
            Program = currentProgram,
            Files = files,
            Diagnostics = diagnostics,
            SymbolTable = currentSymbolTable,
            IrText = irText,
            BindingAssemblies = env.RuntimeBindings,
            BindingAssemblyPaths = env.BindingAssemblyPaths,
            MainFilePath = mainPath,
            FileSignatures = currentSignatures ?? files.ToDictionary(kv => kv.Key, kv => ComputeFileSignature(kv.Value), PathComparer),
            ExpandedSources = expandedSources,
            OriginalSources = originalSources,
            HadCompileTimeHooks = hadCompileTimeHooks,
            SourceLineMaps = sourceLineMaps,
            GeneratedSourceLines = generatedSourceLines,
            GeneratedLineToOriginal = generatedLineToOriginal,
            GeneratedColumnToOriginal = generatedColumnToOriginal,
            GeneratedBy = generatedBy,
        };
    }

    // ── File-level public signature fingerprints (incremental safety check) ──

    /// <summary>
    /// Hashes a file's imports and public declaration surface (names, bases,
    /// fields, method/ctor signatures, attributes). Body-only edits keep the same
    /// signature; edits that could affect other files invalidate incremental reuse.
    /// </summary>
    private static string ComputeFileSignature(ParsedSourceFile file)
    {
        var sb = new StringBuilder();
        var p = file.Program;

        foreach (var imp in p.Imports)
            sb.Append("I:").Append(imp).Append('\n');
        foreach (var ns in p.NamespaceImports)
            sb.Append("N:").Append(ns).Append('\n');

        foreach (var c in p.Contracts) AppendContractSignature(sb, c);
        foreach (var s in p.Structs) AppendStructSignature(sb, s);
        foreach (var e in p.Enums) AppendEnumSignature(sb, e);
        foreach (var f in p.Functions) AppendFunctionSignature(sb, f);
        foreach (var ext in p.Extensions)
        {
            sb.Append("X:").Append(ext.TargetType).Append('\n');
            foreach (var m in ext.Methods) AppendFunctionSignature(sb, m);
        }
        foreach (var module in p.ExternalModules)
            sb.Append("M:").Append(module.Name).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void AppendContractSignature(StringBuilder sb, ContractDeclaration c)
    {
        sb.Append("C:").Append(c.FullName).Append('|').Append(c.Namespace).Append('|')
          .Append(c.BaseTypeName).Append('|').Append(c.IsExternal ? '1' : '0').Append('|');
        foreach (var tp in c.TypeParameters) sb.Append(tp).Append(',');
        sb.Append('|');
        foreach (var iface in c.InterfaceNames) sb.Append(iface).Append(',');
        sb.Append('\n');
        AppendAttributesSignature(sb, c.Attributes);
        foreach (var f in c.Fields)
            sb.Append("F:").Append(f.Name).Append(':').Append(f.Type).Append('|')
              .Append(f.IsStatic ? '1' : '0').Append(f.IsConst ? '1' : '0')
              .Append(f.Access).Append('|').Append(f.ConstantValue ?? "").Append('\n');
        foreach (var ctor in c.Constructors)
        {
            sb.Append("K:");
            foreach (var p in ctor.Parameters) sb.Append(p.Name).Append(':').Append(p.Type).Append(',');
            sb.Append('\n');
        }
        foreach (var member in c.Members)
        {
            if (member is FunctionDeclaration fn) AppendFunctionSignature(sb, fn);
            else if (member is StructDeclaration st) AppendStructSignature(sb, st);
            else if (member is EnumDeclaration en) AppendEnumSignature(sb, en);
        }
    }

    private static void AppendStructSignature(StringBuilder sb, StructDeclaration s)
    {
        sb.Append("S:").Append(s.FullName).Append('|').Append(s.Namespace).Append('\n');
        AppendAttributesSignature(sb, s.Attributes);
        foreach (var f in s.Fields)
            sb.Append("F:").Append(f.Name).Append(':').Append(f.Type)
              .Append('|').Append(f.Access).Append('\n');
    }

    private static void AppendEnumSignature(StringBuilder sb, EnumDeclaration e)
    {
        sb.Append("E:").Append(e.FullName).Append('|').Append(e.Namespace).Append('|');
        foreach (var m in e.Members) sb.Append(m).Append(',');
        sb.Append('\n');
    }

    private static void AppendFunctionSignature(StringBuilder sb, FunctionDeclaration f)
    {
        sb.Append("fn:").Append(f.Name).Append('|').Append(f.ContractName).Append('|')
          .Append(f.ReturnType).Append('|').Append(f.IsStatic ? '1' : '0')
          .Append(f.IsInstance ? '1' : '0').Append(f.IsExtension ? '1' : '0')
          .Append('|').Append(f.Access).Append('|').Append(f.ExtensionTargetType).Append('|');
        foreach (var tp in f.TypeParameters) sb.Append(tp).Append(',');
        sb.Append('|');
        foreach (var p in f.Parameters) sb.Append(p.Name).Append(':').Append(p.Type).Append(',');
        sb.Append('\n');
        AppendAttributesSignature(sb, f.Attributes);
    }

    private static void AppendAttributesSignature(StringBuilder sb, IEnumerable<AttributeUsage> attributes)
    {
        foreach (var a in attributes)
        {
            sb.Append("A:").Append(a.Name).Append('(');
            foreach (var arg in a.Arguments) sb.Append(arg).Append(',');
            foreach (var kv in a.NamedArguments.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
            sb.Append(")\n");
        }
    }
}
