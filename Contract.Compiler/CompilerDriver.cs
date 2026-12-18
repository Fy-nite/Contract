using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Contract.Compiler.Parsing;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;

namespace Contract.Compiler
{
    /// <summary>Per-file artifacts collected while loading a compilation: source text,
    /// tokens and the file's own parsed AST (before merging into the program).</summary>
    public class ParsedSourceFile
    {
        public required string Path { get; init; }
        public required string Source { get; init; }
        public required List<Token> Tokens { get; init; }
        public required Program Program { get; init; }
    }

    public class CompilerDriver
    {
        private readonly DiagnosticBag _diagnostics;
        // Windows paths are case-insensitive: project Main ("scripts/main.ct")
        // and the glob result ("scripts/Main.ct") name the same file. Without
        // a case-insensitive set the same source is parsed twice.
        private readonly HashSet<string> _loadedFiles = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly Dictionary<string, ParsedSourceFile> _files = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly List<string> _extraSearchRoots = new();
        private readonly Func<string, string?>? _sourceProvider;
        private readonly Func<string, IReadOnlyList<int>?>? _lineMapProvider;
        private readonly Func<string, string?>? _diagnosticSourceProvider;
        private readonly IReadOnlyDictionary<string, ParsedSourceFile>? _reuseFiles;
        private readonly HashSet<string> _reusedSourceFileKeys = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly HashSet<string> _sourceFileKeys = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private string? _mainFileDir;
        /// <summary>Normalized keys of source files (not compiled references) loaded.</summary>
        public IReadOnlySet<string> SourceFileKeys => _sourceFileKeys;
        /// <summary>Normalized keys of source files whose parsed AST was reused
        /// from a previous compilation (unchanged content).</summary>
        public IReadOnlySet<string> ReusedSourceFileKeys => _reusedSourceFileKeys;

        /// <summary>Per-file parsed artifacts collected by this driver, keyed by normalized path.</summary>
        public IReadOnlyDictionary<string, ParsedSourceFile> Files => _files;

        /// <summary>
        /// When <paramref name="sourceProvider"/> is set, it is consulted (with the absolute file path)
        /// before reading from disk. Return null to fall back to disk. This lets embedders (e.g. a
        /// language server) compile documents that only exist in memory.
        /// <paramref name="reuseFiles"/> optionally supplies previously parsed files; a file is
        /// reused only when its source text is byte-for-byte identical.
        /// </summary>
        public CompilerDriver(DiagnosticBag diagnostics, Func<string, string?>? sourceProvider = null,
            IEnumerable<string>? extraSearchRoots = null,
            IReadOnlyDictionary<string, ParsedSourceFile>? reuseFiles = null,
            Func<string, IReadOnlyList<int>?>? lineMapProvider = null,
            Func<string, string?>? diagnosticSourceProvider = null)
        {
            _diagnostics = diagnostics;
            _sourceProvider = sourceProvider;
            _lineMapProvider = lineMapProvider;
            _diagnosticSourceProvider = diagnosticSourceProvider;
            _reuseFiles = reuseFiles;
            if (extraSearchRoots != null)
            {
                foreach (var root in extraSearchRoots)
                {
                    if (!string.IsNullOrWhiteSpace(root) && !_extraSearchRoots.Contains(root, StringComparer.OrdinalIgnoreCase))
                        _extraSearchRoots.Add(root);
                }
            }
        }

        public Program Compile(string mainFilePath)
        {
            _mainFileDir = Path.GetDirectoryName(ImportResolver.NormalizeAbsolutePath(mainFilePath));
            var fullProgram = new Program(1, 1);
            LoadFile(mainFilePath, fullProgram);
            return fullProgram;
        }

        /// <summary>
        /// Compiles a main file together with additional source files (glob-compile mode).
        /// The additional files are loaded first so they're recognized when reached via
        /// import statements, and all top-level declarations are merged.
        /// </summary>
        public Program Compile(string mainFilePath, IEnumerable<string> additionalFiles)
        {
            _mainFileDir = Path.GetDirectoryName(ImportResolver.NormalizeAbsolutePath(mainFilePath));
            var fullProgram = new Program(1, 1);

            // Pre-load additional files so they're known to the dedup set
            foreach (var file in additionalFiles)
            {
                string abs = ImportResolver.NormalizeAbsolutePath(file);
                if (!_loadedFiles.Contains(abs) && File.Exists(abs))
                    LoadFile(abs, fullProgram);
            }

            LoadFile(mainFilePath, fullProgram);
            return fullProgram;
        }

        /// <summary>
        /// Compiles only the given source files with no main entry point (library glob mode).
        /// <paramref name="projectRoot"/> is used as the base directory for import resolution.
        /// </summary>
        public Program Compile(IEnumerable<string> sourceFiles, string projectRoot)
        {
            _mainFileDir = projectRoot;
            var fullProgram = new Program(1, 1);

            foreach (var file in sourceFiles)
            {
                string abs = ImportResolver.NormalizeAbsolutePath(file);
                if (!_loadedFiles.Contains(abs) && File.Exists(abs))
                    LoadFile(abs, fullProgram);
            }

            return fullProgram;
        }

        /// <summary>
        /// Search roots for Python-style namespace imports, after the importing
        /// file's own directory: the main file's directory, any declared
        /// <c>ImportRoots</c> from the project's <c>contract.ctproj</c> (a
        /// C#/Java "classpath" so <c>import Some.Namespace;</c> finds a library
        /// source by its DECLARED namespace wherever it lives), then the CWD,
        /// then any Purr package directories.
        /// </summary>
        private IEnumerable<string> ExtraSearchRoots()
        {
            if (!string.IsNullOrEmpty(_mainFileDir))
            {
                yield return _mainFileDir;

                // Find the nearest contract.ctproj (the project root).
                string? projectRoot = _mainFileDir;
                while (projectRoot != null && !File.Exists(Path.Combine(projectRoot, ContractProject.FileName)))
                    projectRoot = Path.GetDirectoryName(projectRoot);

                if (projectRoot != null)
                {
                    // Yield the project's declared extra import roots first.
                    ContractProject? project = null;
                    try { project = ContractProject.Load(projectRoot); }
                    catch { project = null; }
                    if (project?.ImportRoots is { Count: > 0 })
                    {
                        string projectBase = project.RootPath ?? projectRoot;
                        foreach (var impRoot in project.ImportRoots)
                        {
                            string full = ImportResolver.NormalizeAbsolutePath(
                                Path.IsPathRooted(impRoot) ? impRoot : Path.Combine(projectBase, impRoot));
                            if (!string.IsNullOrEmpty(full)) yield return full;
                        }
                    }

                    string purrPackages = Path.Combine(projectRoot, ".purr", "packages");
                    if (Directory.Exists(purrPackages))
                    {
                        foreach (var pkgDir in Directory.GetDirectories(purrPackages))
                            yield return pkgDir;
                    }
                }
            }
            yield return Environment.CurrentDirectory;
            foreach (var root in _extraSearchRoots)
                yield return root;
        }

        private void LoadFile(string filePath, Program fullProgram)
        {
            string absolutePath = ImportResolver.NormalizeAbsolutePath(filePath);
            if (_loadedFiles.Contains(absolutePath)) return;
            _loadedFiles.Add(absolutePath);

            string? source = _sourceProvider?.Invoke(absolutePath);
            if (source == null)
            {
                if (!File.Exists(absolutePath))
                {
                    _diagnostics.AddError($"Imported file not found: {filePath}", 0, 0);
                    return;
                }

                source = File.ReadAllText(absolutePath);
            }

            try
            {
                _diagnostics.SetSource(absolutePath, _diagnosticSourceProvider?.Invoke(absolutePath) ?? source);
                string sourceKey = ProjectCompiler.PathKey(absolutePath);
                _sourceFileKeys.Add(sourceKey);

                ParsedSourceFile parsed;
                if (_reuseFiles != null
                    && _reuseFiles.TryGetValue(sourceKey, out var cached)
                    && string.Equals(cached.Source, source, StringComparison.Ordinal))
                {
                    parsed = cached;
                    _reusedSourceFileKeys.Add(sourceKey);
                }
                else
                {
                    var lexer = new Lexer(source, _diagnostics, absolutePath);
                    var tokens = lexer.Tokenize().ToList();

                    var parser = new Parser(tokens, _diagnostics, absolutePath);
                    var parsedProgram = parser.Parse();

                    parsed = new ParsedSourceFile
                    {
                        Path = absolutePath,
                        Source = source,
                        Tokens = tokens,
                        Program = parsedProgram,
                    };
                }

                _files[absolutePath] = parsed;
                var program = parsed.Program;

                // Merge into full program
                foreach (var contract in program.Contracts)
                    fullProgram.Contracts.Add(contract);
                foreach (var func in program.Functions)
                    fullProgram.Functions.Add(func);
                foreach (var structDecl in program.Structs)
                    fullProgram.Structs.Add(structDecl);
                foreach (var enumDecl in program.Enums)
                    fullProgram.Enums.Add(enumDecl);
                foreach (var ns in program.NamespaceImports)
                    fullProgram.NamespaceImports.Add(ns);
                foreach (var ext in program.Extensions)
                    fullProgram.Extensions.Add(ext);

                // Recursively load imports.
                //
                // Quoted file imports (`import "path/to/file.ct";`) resolve
                // relative to this file's directory, like Python's script-dir
                // lookup. A compiled reference (.orbt/.oil/.oir) is loaded as a
                // DLL-style include; anything else is a .ct source file import.
                foreach (var import in program.Imports)
                {
                    string? importedFilePath = ImportResolver.ResolveImport(import, absolutePath, ExtraSearchRoots());
                    if (importedFilePath == null)
                    {
                        _diagnostics.AddError($"Imported file not found: {import}", 0, 0);
                        continue;
                    }
                    if (CompiledReferenceLoader.IsCompiledReference(importedFilePath))
                        LoadCompiledReference(importedFilePath, fullProgram);
                    else
                        LoadFile(importedFilePath, fullProgram);
                }

                // Namespace imports (`import ovh.finite.hello.Terminal;`) also
                // map to files by location (dots → directory separators), like
                // Python modules. A namespace may span several files
                // (OwnAudio.ct + Chip.ct both declaring `namespace OwnAudioSharp;`),
                // so every module that declares the namespace is loaded. Stdlib-only
                // namespace imports simply have no file, which is fine — they still
                // register for name resolution.
                foreach (var ns in program.NamespaceImports)
                {
                    foreach (var nsFile in ImportResolver.ResolveNamespaceFiles(ns, absolutePath, ExtraSearchRoots()))
                    {
                        if (CompiledReferenceLoader.IsCompiledReference(nsFile))
                            LoadCompiledReference(nsFile, fullProgram);
                        else
                            LoadFile(nsFile, fullProgram);
                    }
                }
            }
            catch (Exception ex)
            {
                _diagnostics.AddError($"Error loading file {filePath}: {ex.Message}", 0, 0);
            }
        }

        /// <summary>
        /// Loads a compiled module (.orbt / .oil / .oir) as a static reference:
        /// its types are synthesized into the program for analysis, and the raw
        /// module body is retained for the codegen to link into the output.
        /// </summary>
        private void LoadCompiledReference(string filePath, Program fullProgram)
        {
            string absolutePath = ImportResolver.NormalizeAbsolutePath(filePath);
            if (_loadedFiles.Contains(absolutePath)) return;
            _loadedFiles.Add(absolutePath);

            if (!File.Exists(absolutePath))
            {
                _diagnostics.AddError($"Imported module not found: {filePath}", 0, 0);
                return;
            }

            try
            {
                var module = ParseModuleCached(absolutePath);
                var fileProgram = new Program(1, 1);
                fileProgram.ExternalModules.Add(module);
                _files[absolutePath] = new ParsedSourceFile
                {
                    Path = absolutePath,
                    Source = "",
                    Tokens = new List<Token>(),
                    Program = fileProgram,
                };
                CompiledReferenceLoader.Synthesize(module, fullProgram);
            }
            catch (Exception ex)
            {
                _diagnostics.AddError($"Error loading module {filePath}: {ex.Message}", 0, 0);
            }
        }

        // Parsed compiled modules (.orbt/.oil/.oir) are immutable and shared
        // read-only downstream, so cache them by (path, mtime, length) across
        // compilations — re-deserializing every imported facade on each compile
        // used to dominate LSP latency.
        private static readonly Dictionary<string, (long Ticks, long Length, ObjektRT.Core.AST.ModuleNode Module)> _moduleCache = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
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

            var module = CompiledReferenceLoader.ParseModule(normalizedPath);
            lock (_moduleCacheGate)
            {
                if (_moduleCache.Count > 512) _moduleCache.Clear();
                _moduleCache[normalizedPath] = (ticks, length, module);
            }
            return module;
        }
    }
}
