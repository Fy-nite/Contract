using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.Parsing;
using Contract.Compiler.StandardLibrary;

namespace Contract.LanguageServer.Lsp;

/// <summary>
/// LSP method handlers. State is per-document: text is kept in the DocumentStore,
/// and every didChange re-runs the lex → parse → analyze pipeline and publishes
/// fresh diagnostics (parser error recovery means all errors report while typing).
/// </summary>
public class LspServer
{
    private const string LanguageId = "contract";

    private readonly DocumentStore _store = new();
    private readonly CompilationService _compiler;
    private readonly SymbolIndex _index;
    private JsonRpcServer? _rpc;
    private bool _shutdownRequested;

    /// <summary>Project root discovered at initialize (walks up to the nearest
    /// <c>contract.ctproj</c>). Used to re-register installed packages.</summary>
    private string? _projectRoot;
    private DateTime _lastPackageScanUtc;

    /// <summary>Workspace root directories from initialize (rootUri/rootPath or
    /// <c>workspaceFolders</c>). The project may live in a subfolder of a
    /// multi-project workspace root, so these are extra fallback candidates.</summary>
    private readonly List<string> _workspaceRoots = new();

    /// <summary>Background task for indexing non-open files.</summary>
    private Task? _backgroundIndexTask;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    /// <summary>Serializes compiles: a debounced background compile and a
    /// request-driven compile (completion/hover forcing freshness) must never
    /// run the pipeline — or rebuild the shared symbol index — concurrently.</summary>
    private readonly SemaphoreSlim _compileGate = new(1, 1);

    /// <summary>Per-document debounce tokens for didChange compiles. Typing
    /// produces a didChange per keystroke; compiling on each one queues a full
    /// pipeline run per keystroke ahead of any completion request (measured:
    /// seconds of latency with facade packages installed). Debouncing to a
    /// quiet-window compile — while requests still force a fresh compile of
    /// the latest text via <see cref="EnsureCompiledAsync"/> — collapses a
    /// typing burst into a single compile.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _debounceCts = new();
    private const int DebounceMs = 300;

    public LspServer()
    {
        _compiler = new CompilationService(_store);
        _index = new SymbolIndex(new XmlDocProvider());
    }

    public void Register(JsonRpcServer rpc)
    {
        _rpc = rpc;
        rpc.OnRequest("initialize", Initialize);
        rpc.OnRequest("shutdown", Shutdown);
        rpc.OnRequest("textDocument/documentSymbol", DocumentSymbols);
        rpc.OnRequest("textDocument/hover", Hover);
        rpc.OnRequest("textDocument/definition", Definition);
        rpc.OnRequest("textDocument/completion", Completion);
        rpc.OnRequest("textDocument/signatureHelp", SignatureHelp);
        rpc.OnRequest("textDocument/documentHighlight", DocumentHighlights);
        rpc.OnRequest("textDocument/references", References);
        rpc.OnRequest("textDocument/foldingRange", FoldingRanges);
        rpc.OnRequest("textDocument/semanticTokens/full", SemanticTokens);
        rpc.OnRequest("textDocument/codeAction", CodeActions);
        rpc.OnRequest("textDocument/rename", Rename);
        rpc.OnRequest("textDocument/prepareRename", PrepareRename);
        rpc.OnRequest("textDocument/formatting", FormatDocument);
        rpc.OnRequest("workspace/symbol", WorkspaceSymbols);
        rpc.OnRequest("textDocument/codeLens", CodeLens);
        rpc.OnRequest("textDocument/inlayHint", InlayHints);
        rpc.OnNotification("initialized", (_, _) => Task.CompletedTask);
        rpc.OnNotification("exit", Exit);
        rpc.OnNotification("textDocument/didOpen", DidOpen);
        rpc.OnNotification("textDocument/didChange", DidChange);
        rpc.OnNotification("textDocument/didClose", DidClose);
    }

    /// <summary>Registers a custom host binding assembly so its
    /// <c>[ClassBinding]</c> modules (Ui, Host, …) resolve in editor
    /// diagnostics, completion, hover. Call before the first document opens.</summary>
    public void RegisterBindingAssembly(System.Reflection.Assembly assembly)
        => _compiler.RegisterBindingAssembly(assembly);

    /// <summary>
    /// Discovers the workspace's <c>contract.ctproj</c> (walking up from the root
    /// folder), then registers every installed <c>.coi</c> package: its compiled
    /// namespaces (so <c>import PkgNs;</c> resolves) and its binding assemblies
    /// (so <c>[ClassBinding]</c> modules resolve in editor diagnostics). The
    /// package module directories are also added to the loader's search roots.
    /// </summary>
    private void RegisterProjectPackages(string rootPath)
    {
        try
        {
            string? projectRoot = FindProjectRoot(rootPath);
            if (projectRoot == null) return;

            var roots = Contract.Compiler.CoiResolver.RegisterPackages(projectRoot);
            foreach (var root in roots)
                _compiler.AddPackageSearchRoot(root);

            foreach (var bindingPath in Contract.Compiler.CoiResolver.InstalledBindingAssemblies(projectRoot))
                _compiler.AddBindingAssemblyPath(bindingPath);
        }
        catch (Exception)
        {
            // A malformed package or workspace must not take down the language
            // server; just degrade to no package awareness.
        }
    }

    private static string? FindProjectRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "contract.ctproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>
    /// Re-registers the installed <c>.coi</c> packages when the project's
    /// <c>.purr/packages</c> tree changes — so a package installed (or removed)
    /// while the server is already running is picked up without a restart.
    /// Cost is one directory walk; the namespace/binding registration itself is
    /// idempotent, so this just re-runs it when the packages tree changed.
    /// The project root is re-derived from the document being compiled first:
    /// a workspace opened above the project (or a multi-root workspace) still
    /// discovers the nearest <c>contract.ctproj</c> walking up from the file.
    /// </summary>
    private void RefreshProjectPackages(Document? doc)
    {
        // Resolve the project root: walk up from the document (most precise),
        // then fall back to the initialized project/workspace roots.
        string? candidate = null;
        if (doc?.Path != null && File.Exists(doc.Path))
            candidate = FindProjectRoot(GetDirectoryNameOrRoot(doc.Path));
        if (candidate == null) candidate = _projectRoot;
        if (candidate == null)
        {
            foreach (var wsRoot in _workspaceRoots)
            {
                candidate = FindProjectRoot(wsRoot);
                if (candidate != null) break;
            }
        }
        if (candidate == null) return;

        try
        {
            string packagesDir = Path.Combine(candidate, ".purr", "packages");
            DateTime newest = !Directory.Exists(packagesDir)
                ? DateTime.MinValue
                : Directory.GetLastWriteTimeUtc(packagesDir);
            if (Directory.Exists(packagesDir))
            {
                foreach (var dir in Directory.GetDirectories(packagesDir))
                {
                    DateTime t = Directory.GetLastWriteTimeUtc(dir);
                    if (t > newest) newest = t;
                }
            }
            if (newest != DateTime.MinValue && newest <= _lastPackageScanUtc)
                return; // unchanged since last scan

            _lastPackageScanUtc = newest;
            _projectRoot = candidate;
            RegisterProjectPackages(candidate);
            _compiler.SetProjectRoot(candidate);
            _compiler.InvalidateCache();
        }
        catch (Exception)
        {
            // Never take down the server on a malformed packages tree.
        }
    }

    private static string GetDirectoryNameOrRoot(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(dir) ? dir : path;
        }
        catch
        {
            return path;
        }
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────

    private Task<object?> Initialize(JsonElement rootParams, CancellationToken _2)
    {
        // Read the workspace root(s) so we can discover the project's installed
        // .coi packages and register their namespaces/bindings before documents
        // open (contract.ctproj + .purr/packages). Clients vary: some send
        // rootUri/rootPath, others only workspaceFolders — handle all three.
        string? rootPath = null;
        if (rootParams.TryGetProperty("rootUri", out var rootUriElem)
            && rootUriElem.ValueKind == JsonValueKind.String
            && rootUriElem.GetString() is string rootUri
            && TextUtility.UriToPath(rootUri) is string rootUriPath
            && Directory.Exists(rootUriPath))
        {
            rootPath = rootUriPath;
            RegisterProjectPackages(rootPath);
        }
        else if (rootParams.TryGetProperty("rootPath", out var rootPathElem)
            && rootPathElem.ValueKind == JsonValueKind.String
            && rootPathElem.GetString() is string rootPathStr
            && Directory.Exists(rootPathStr))
        {
            rootPath = rootPathStr;
            RegisterProjectPackages(rootPath);
        }

        if (rootParams.TryGetProperty("workspaceFolders", out var foldersElem)
            && foldersElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var folderEl in foldersElem.EnumerateArray())
            {
                if (folderEl.TryGetProperty("uri", out var uriEl)
                    && uriEl.ValueKind == JsonValueKind.String
                    && uriEl.GetString() is string folderUri
                    && TextUtility.UriToPath(folderUri) is string folderPath
                    && Directory.Exists(folderPath))
                {
                    _workspaceRoots.Add(folderPath);
                    RegisterProjectPackages(folderPath);
                }
            }
        }
        else if (rootPath != null)
        {
            _workspaceRoots.Add(rootPath);
        }

        // Remember the resolved project root so installed-package changes (a
        // `ccl install foo.coi` run while the server is up) can be re-registered.
        if (rootPath != null && _projectRoot == null)
            _projectRoot = FindProjectRoot(rootPath);

        // Tell the compiler about the project root for namespace import resolution
        if (_projectRoot != null)
            _compiler.SetProjectRoot(_projectRoot);

        // Load index cache if available (for faster subsequent startups)
        if (_projectRoot != null)
        {
            LoadIndexCache(_projectRoot);
        }

        var result = new InitializeResult
        {
            Capabilities = new ServerCapabilities
            {
                TextDocumentSync = new TextDocumentSyncOptions { OpenClose = true, Change = 1 }, // full sync
                HoverProvider = true,
                DefinitionProvider = true,
                DocumentSymbolProvider = true,
                CompletionProvider = new CompletionOptions
                {
                    TriggerCharacters = new List<string> { ".", ":", "::" },
                    ResolveProvider = false,
                },
                SignatureHelpProvider = new SignatureHelpOptions
                {
                    TriggerCharacters = new List<string> { "(", "," },
                },
                DocumentHighlightProvider = true,
                ReferencesProvider = true,
                FoldingRangeProvider = true,
                SemanticTokensProvider = new SemanticTokensOptions
                {
                    Legend = new SemanticTokensLegend
                    {
                        TokenTypes = SemanticTokensBuilder.TokenTypes,
                        TokenModifiers = SemanticTokensBuilder.TokenModifiers,
                    },
                    Full = true,
                },
                CodeActionProvider = new CodeActionOptions
                {
                    CodeActionKinds = new List<string> { CodeActionKind.QuickFix },
                },
                RenameProvider = true,
                PrepareRenameProvider = true,
                DocumentFormattingProvider = true,
                WorkspaceSymbolProvider = true,
                CodeLensProvider = new CodeLensOptions { ResolveProvider = false },
                InlayHintProvider = true,
            },
            ServerInfo = new ServerInfo { Name = "contract-language-server", Version = "0.2.0" },
        };
        return Task.FromResult<object?>(result);
    }

    /// <summary>
    /// Save the symbol index to disk for faster subsequent startups.
    /// Uses JSON serialization for portability.
    /// </summary>
    public void SaveIndexCache(string projectRoot)
    {
        try
        {
            string cacheDir = Path.Combine(projectRoot, ".commandcode", "lsp-cache");
            Directory.CreateDirectory(cacheDir);
            string cachePath = Path.Combine(cacheDir, "symbol-index.json");

            // Serialize the index state (simplified - just save file versions and basic info)
            var cacheData = new Dictionary<string, object>
            {
                ["projectRoot"] = projectRoot,
                ["timestamp"] = DateTime.UtcNow.ToString("o"),
                ["documentCount"] = _store.All().Count,
            };

            // Add document versions for cache invalidation
            foreach (var doc in _store.All())
            {
                cacheData[$"doc:{doc.Uri}"] = new
                {
                    version = doc.Version,
                    lastModified = File.Exists(doc.Path) ? File.GetLastWriteTimeUtc(doc.Path) : DateTime.MinValue,
                };
            }

            string json = System.Text.Json.JsonSerializer.Serialize(cacheData, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(cachePath, json);
        }
        catch (Exception ex)
        {
            // Don't crash on cache save errors
            Console.Error.WriteLine($"Failed to save LSP cache: {ex.Message}");
        }
    }

    /// <summary>
    /// Load symbol index cache from disk. Returns true if cache was loaded successfully.
    /// </summary>
    public bool LoadIndexCache(string projectRoot)
    {
        try
        {
            string cachePath = Path.Combine(projectRoot, ".commandcode", "lsp-cache", "symbol-index.json");
            if (!File.Exists(cachePath)) return false;

            // For now, just load the cache metadata (full index deserialization is complex)
            var json = File.ReadAllText(cachePath);
            var cacheData = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json);

            if (cacheData == null) return false;

            // Validate cache is for the same project
            if (cacheData.TryGetValue("projectRoot", out var cachedRoot) && cachedRoot is string cachedRootStr)
            {
                string normalizedRoot = TextUtility.NormalizePath(projectRoot);
                string normalizedCached = TextUtility.NormalizePath(cachedRootStr);
                if (normalizedRoot != normalizedCached) return false; // different project
            }

            // Mark all documents as indexed (we'll revalidate on next compile)
            foreach (var doc in _store.All())
            {
                doc.IsIndexed = true;
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load LSP cache: {ex.Message}");
            return false;
        }
    }

    private Task<object?> Shutdown(JsonElement _1, CancellationToken _2)
    {
        _shutdownRequested = true;

        // Save index cache before shutdown
        if (_projectRoot != null)
        {
            SaveIndexCache(_projectRoot);
        }

        return Task.FromResult<object?>(null);
    }

    private Task Exit(JsonElement _1, CancellationToken _2)
    {
        Environment.Exit(_shutdownRequested ? 0 : 1);
        return Task.CompletedTask;
    }

    // ── Document sync ────────────────────────────────────────────────────────

    private async Task DidOpen(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<DidOpenTextDocumentParams>(LspJson.Options);
        if (prms == null) return;
        var item = prms.TextDocument;
        _store.Open(item.Uri, item.Text, item.Version);
        await CompileAndPublishAsync(_store.Get(item.Uri));
    }

    private Task DidChange(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<DidChangeTextDocumentParams>(LspJson.Options);
        if (prms == null || prms.ContentChanges.Count == 0) return Task.CompletedTask;
        var doc = _store.Get(prms.TextDocument.Uri);
        if (doc == null) return Task.CompletedTask;
        _store.Change(prms.TextDocument.Uri, prms.ContentChanges[^1].Text, prms.TextDocument.Version ?? 0);
        // Do NOT compile inline: dispatch is sequential, so an inline compile
        // per keystroke blocks every following request (completion included)
        // behind a full pipeline run each. Schedule a debounced compile
        // instead; requests force freshness through EnsureCompiledAsync.
        ScheduleDebouncedCompile(doc);
        return Task.CompletedTask;
    }

    /// <summary>Coalesces typing bursts into one compile after a short quiet
    /// window. Each new change cancels the previous timer for that document,
    /// so only the latest text is ever compiled by the background path.</summary>
    private void ScheduleDebouncedCompile(Document doc)
    {
        CancellationTokenSource cts;
        lock (_debounceCts)
        {
            if (_debounceCts.TryGetValue(doc.Uri, out var prior))
                prior.Cancel();
            cts = new CancellationTokenSource();
            _debounceCts[doc.Uri] = cts;
        }
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceMs, token);
                await CompileAndPublishAsync(doc);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Debounced compile failed for {doc.Uri}: {ex.Message}");
            }
        });
    }

    private async Task DidClose(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<DidCloseTextDocumentParams>(LspJson.Options);
        if (prms == null) return;
        _store.Close(prms.TextDocument.Uri);
        // Clear any diagnostics for the closed document.
        await _rpc!.NotifyAsync("textDocument/publishDiagnostics",
            new PublishDiagnosticsParams { Uri = prms.TextDocument.Uri, Diagnostics = new List<Diagnostic>() });
    }

    // ── Compilation + diagnostics ────────────────────────────────────────────

    private async Task CompileAndPublishAsync(Document? doc)
    {
        if (doc == null || _rpc == null) return;
        await _compileGate.WaitAsync();
        try { await CompileAndPublishLockedAsync(doc); }
        finally { _compileGate.Release(); }
    }

    private async Task CompileAndPublishLockedAsync(Document? doc)
    {
        // A package may have been installed/removed since the last compile.
        RefreshProjectPackages(doc);

        CompilationResult result;
        try
        {
            // Use incremental compilation if we have a cached result
            result = _compiler.CompileIncremental(doc, doc.LastCompilation);
        }
        catch (Exception ex)
        {
            // Never crash the server on a document that breaks the compiler.
            result = new CompilationResult
            {
                MainUri = doc.Uri,
                MainTokens = new List<Token>(),
                Program = new Program(1, 1),
                Files = new Dictionary<string, ParsedFile>(),
                Diagnostics = new DiagnosticBag { SourceCode = doc.Text },
                SymbolTable = new SymbolTable(),
                Version = doc.Version,
                MainFile = null,
            };
            result.Diagnostics.AddError($"Internal compiler error: {ex.Message}", 1, 1, doc.Path);
        }

        doc.LastCompilation = result;
        _index.Build(result);

        string? mainPathNorm = result.MainFile != null ? TextUtility.NormalizePath(result.MainFile.Path) : null;
        string mainSource = doc.Text;

        // Always publish for the main document (empty list clears stale squiggles).
        var mainDiags = result.Diagnostics.Diagnostics
            .Where(d => d.SourceFile == null
                        || (mainPathNorm != null && TextUtility.NormalizePath(d.SourceFile) == mainPathNorm))
            .Select(d => ToLspDiagnostic(d, result.MainTokens, mainSource))
            .ToList();
        await _rpc.NotifyAsync("textDocument/publishDiagnostics",
            new PublishDiagnosticsParams { Uri = doc.Uri, Diagnostics = mainDiags });

        // Publish per imported file (attributed via SourceFile, set by Lexer/Parser).
        foreach (var file in result.Files.Values.Where(f =>
                     mainPathNorm == null || TextUtility.NormalizePath(f.Path) != mainPathNorm))
        {
            var fileDiags = result.Diagnostics.Diagnostics
                .Where(d => d.SourceFile != null && TextUtility.NormalizePath(d.SourceFile) == TextUtility.NormalizePath(file.Path))
                .Select(d => ToLspDiagnostic(d, file.Tokens, file.Source))
                .ToList();
            await _rpc.NotifyAsync("textDocument/publishDiagnostics",
                new PublishDiagnosticsParams { Uri = TextUtility.PathToUri(file.Path), Diagnostics = fileDiags });
        }

        // Mark document as indexed
        doc.IsIndexed = true;

        // Start background indexing for other files if not already running
        if (_backgroundIndexTask == null || _backgroundIndexTask.IsCompleted)
        {
            _backgroundIndexTask = Task.Run(() => BackgroundIndexAsync());
        }
    }

    /// <summary>
    /// Background task to index all non-open files in the project. This runs
    /// after the main document is compiled, so the user gets immediate feedback
    /// while indexing happens in the background.
    /// </summary>
    private async Task BackgroundIndexAsync()
    {
        await _indexLock.WaitAsync();
        try
        {
            var docsNeedingIndex = _store.GetDocumentsNeedingIndex();
            if (docsNeedingIndex.Count == 0) return;

            // Compile each document in the background
            foreach (var doc in docsNeedingIndex)
            {
                try
                {
                    var result = _compiler.Compile(doc);
                    doc.LastCompilation = result;
                    doc.IsIndexed = true;
                }
                catch (Exception ex)
                {
                    // Don't crash on background indexing errors
                    Console.Error.WriteLine($"Background indexing error for {doc.Path}: {ex.Message}");
                }
            }
        }
        finally
        {
            _indexLock.Release();
            _backgroundIndexTask = null;
        }
    }

    private static Diagnostic ToLspDiagnostic(Contract.Compiler.Diagnostics.Diagnostic d, IReadOnlyList<Token>? tokens, string source)
        => new()
        {
            Range = TextUtility.DiagnosticRange(d, tokens, source),
            Severity = d.Severity switch
            {
                DiagnosticSeverity.Error => LspSeverity.Error,
                DiagnosticSeverity.Warning => LspSeverity.Warning,
                _ => LspSeverity.Information,
            },
            Source = "contract",
            Code = d.Code,
            Message = d.Message,
        };

    // ── Requests ─────────────────────────────────────────────────────────────

    private async Task<object?> EnsureCompiledAsync(string uri)
    {
        var doc = _store.Get(uri);
        if (doc == null) return null;
        if (doc.LastCompilation == null || doc.LastCompilation.Version != doc.Version)
            await CompileAndPublishAsync(doc);
        return doc;
    }

    private async Task<object?> DocumentSymbols(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<DocumentSymbolParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return _index.DocumentSymbols(doc.Uri);
    }

    private async Task<object?> Hover(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<TextDocumentPositionParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var target = _index.Resolve(doc.LastCompilation, prms.Position);
        if (target == null) return null;

        var hover = new Hover();
        if (target.Symbol != null)
        {
            hover.Contents.Value = SymbolIndex.SymbolHoverText(target.Symbol);
            hover.Range = target.Symbol.SelectionRange;
        }
        else if (target.HoverText != null)
        {
            hover.Contents.Value = target.HoverText;
            var tok = TextUtility.FindTokenAt(doc.Tokens!, prms.Position);
            if (tok != null) hover.Range = TextUtility.TokenRange(tok);
        }
        return hover;
    }

    private async Task<object?> Definition(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<TextDocumentPositionParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var target = _index.Resolve(doc.LastCompilation, prms.Position);
        // External (compiled-module) symbols have no source declaration to jump to.
        if (target?.Symbol == null || target.Symbol.IsExternal) return null;
        return new Location { Uri = target.Symbol.Uri, Range = target.Symbol.SelectionRange };
    }

    // ── Completion ───────────────────────────────────────────────────────────

    private async Task<object?> Completion(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<CompletionParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return _index.Completions(doc.LastCompilation, prms.Position);
    }

    // ── Signature help ───────────────────────────────────────────────────────

    private async Task<object?> SignatureHelp(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<SignatureHelpParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return _index.SignatureHelp(doc.LastCompilation, prms.Position);
    }

    // ── Document highlight ───────────────────────────────────────────────────

    private async Task<object?> DocumentHighlights(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<TextDocumentPositionParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return _index.DocumentHighlights(doc.LastCompilation, prms.Position);
    }

    // ── References ───────────────────────────────────────────────────────────

    private async Task<object?> References(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<ReferenceParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return _index.References(doc.LastCompilation, prms.Position, prms.Context.IncludeDeclaration);
    }

    // ── Folding ──────────────────────────────────────────────────────────────

    private async Task<object?> FoldingRanges(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<FoldingRangeParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return SemanticTokensBuilder.FoldingRanges(doc.LastCompilation.MainTokens);
    }

    // ── Semantic tokens ──────────────────────────────────────────────────────

    private async Task<object?> SemanticTokens(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<SemanticTokensParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;
        return SemanticTokensBuilder.Build(doc.LastCompilation, doc.Uri, _index);
    }

    // ── Code actions ─────────────────────────────────────────────────────────

    private Task<object?> CodeActions(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<CodeActionParams>(LspJson.Options);
        if (prms == null) return Task.FromResult<object?>(null);
        var doc = _store.Get(prms.TextDocument.Uri);
        if (doc == null) return Task.FromResult<object?>(null);

        var actions = new List<CodeAction>();
        foreach (var d in prms.Context.Diagnostics)
        {
            if (d.Message.Contains("Expected ';'") && d.Range.Start.Line > 0)
            {
                int prevLine = d.Range.Start.Line - 1;
                string prevLineText = TextUtility.GetLine(doc.Text, prevLine + 1);
                if (prevLineText.TrimEnd().EndsWith(';') || prevLineText.TrimEnd().EndsWith('}'))
                    continue; // already terminated; inserting would be noise
                actions.Add(new CodeAction
                {
                    Title = "Add missing ';'",
                    Kind = CodeActionKind.QuickFix,
                    Diagnostics = new List<Diagnostic> { d },
                    Edit = new WorkspaceEdit
                    {
                        Changes = new Dictionary<string, List<TextEdit>>
                        {
                            [prms.TextDocument.Uri] = new()
                            {
                                new TextEdit
                                {
                                    Range = new Range(new Position(prevLine, prevLineText.Length),
                                                       new Position(prevLine, prevLineText.Length)),
                                    NewText = ";",
                                },
                            },
                        },
                    },
                });
            }
        }
        return Task.FromResult<object?>(actions.Count > 0 ? actions : null);
    }

    // ── Rename ───────────────────────────────────────────────────────────────

    private async Task<object?> PrepareRename(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<TextDocumentPositionParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var target = _index.Resolve(doc.LastCompilation, prms.Position);
        // Library code from a compiled module can't be renamed.
        if (target?.Symbol == null || target.Symbol.IsExternal) return null;

        return new PrepareRenameResult
        {
            Range = target.Symbol.SelectionRange,
            PlaceHolder = target.Symbol.Name,
        };
    }

    private async Task<object?> Rename(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<RenameParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var target = _index.Resolve(doc.LastCompilation, prms.Position);
        // Library code from a compiled module can't be renamed.
        if (target?.Symbol == null || target.Symbol.IsExternal) return null;

        var refs = _index.References(doc.LastCompilation, prms.Position, true);
        if (refs.Count == 0) return null;

        var changes = new Dictionary<string, List<TextEdit>>();
        foreach (var loc in refs)
        {
            if (!changes.TryGetValue(loc.Uri, out var edits))
            {
                edits = new List<TextEdit>();
                changes[loc.Uri] = edits;
            }
            edits.Add(new TextEdit
            {
                Range = loc.Range,
                NewText = prms.NewName,
            });
        }
        return new WorkspaceEdit { Changes = changes };
    }

    // ── Formatting ───────────────────────────────────────────────────────────

    private async Task<object?> FormatDocument(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<DocumentFormattingParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        string formatted = ContractFormatter.Format(
            doc.Text, doc.LastCompilation.MainTokens, prms.Options);

        // The edit must span the whole document: comments live outside the
        // token stream, so a token-bounded range would leave stale tail text.
        int lastLine = 0;
        int lastCol = 0;
        if (doc.Text.Length > 0)
        {
            lastLine = doc.Text.Count(c => c == '\n');
            int lastNewline = doc.Text.LastIndexOf('\n');
            lastCol = doc.Text.Length - lastNewline - 1;
        }

        return new List<TextEdit>
        {
            new TextEdit
            {
                Range = new Range(new Position(0, 0), new Position(lastLine, lastCol)),
                NewText = formatted,
            },
        };
    }

    // ── Workspace symbols ────────────────────────────────────────────────────

    private Task<object?> WorkspaceSymbols(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<WorkspaceSymbolParams>(LspJson.Options);
        if (prms == null) return Task.FromResult<object?>(null);

        var results = _index.WorkspaceSymbols(prms.Query);
        return Task.FromResult<object?>(results.Count > 0 ? results : null);
    }

    // ── Code lens ────────────────────────────────────────────────────────────

    private async Task<object?> CodeLens(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<CodeLensParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var lenses = new List<CodeLens>();
        var symbols = _index.DocumentSymbols(prms.TextDocument.Uri);

        foreach (var sym in symbols)
            CollectCodeLenses(sym, prms.TextDocument.Uri, doc.LastCompilation, lenses);

        return lenses.Count > 0 ? lenses : null;
    }

    private void CollectCodeLenses(DocumentSymbol sym, string uri, CompilationResult result, List<CodeLens> lenses)
    {
        if (sym.Kind is SymbolKind.Function or SymbolKind.Method
            or SymbolKind.Class or SymbolKind.Struct
            or SymbolKind.Field or SymbolKind.Enum)
        {
            var refs = _index.References(result, sym.SelectionRange.Start, false);
            if (refs.Count > 0)
            {
                lenses.Add(new CodeLens
                {
                    Range = sym.SelectionRange,
                    Command = new Command
                    {
                        Title = $"{refs.Count} reference{(refs.Count == 1 ? "" : "s")}",
                        CommandId = "contract.showReferences",
                        Arguments = new List<object>
                        {
                            uri,
                            sym.SelectionRange.Start,
                            refs,
                        },
                    },
                });
            }
        }

        if (sym.Children != null)
            foreach (var child in sym.Children)
                CollectCodeLenses(child, uri, result, lenses);
    }

    // ── Inlay hints ──────────────────────────────────────────────────────────

    private async Task<object?> InlayHints(JsonElement p, CancellationToken _)
    {
        var prms = p.Deserialize<InlayHintParams>(LspJson.Options);
        if (prms == null) return null;
        var doc = await EnsureCompiledAsync(prms.TextDocument.Uri) as Document;
        if (doc?.LastCompilation == null) return null;

        var hints = _index.InlayHints(prms.TextDocument.Uri, prms.Range);

        // Filter out hints where the type annotation is already visible in source
        // (i.e. a Colon token immediately follows the name token).
        if (doc.Tokens != null)
        {
            var filtered = new List<InlayHint>();
            foreach (var hint in hints)
            {
                int line = hint.Position.Line + 1;
                int col = hint.Position.Character + 1;
                var tok = TextUtility.FindTokenAt(doc.Tokens, line, col);
                if (tok != null && tok.Type == TokenType.Identifier)
                {
                    bool hasColonAfter = false;
                    for (int ti = 0; ti < doc.Tokens.Count; ti++)
                    {
                        if (ReferenceEquals(doc.Tokens[ti], tok) && ti + 1 < doc.Tokens.Count)
                        {
                            hasColonAfter = doc.Tokens[ti + 1].Type == TokenType.Colon;
                            break;
                        }
                    }
                    if (hasColonAfter) continue;
                }
                filtered.Add(hint);
            }
            hints = filtered;
        }

        return hints.Count > 0 ? hints : null;
    }
}
