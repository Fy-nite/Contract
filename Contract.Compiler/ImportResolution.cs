using System;
using System.Collections.Generic;
using System.IO;

namespace Contract.Compiler
{
    /// <summary>
    /// Python-style import resolution. An <c>import</c> statement names either a
    /// quoted file path (<c>import "terminal.ct";</c>) or a dotted namespace
    /// (<c>import ovh.finite.hello.Terminal;</c>). Both resolve to a file on
    /// disk:
    ///
    /// <list type="bullet">
    /// <item>The quoted path resolves relative to the importing file's directory.</item>
    /// <item>
    /// The dotted name maps dots to directory separators, like Python modules:
    /// <c>ovh.finite.hello.Terminal</c> → <c>ovh/finite/hello/Terminal.ct</c>.
    /// </item>
    /// </list>
    ///
    /// Search roots, in order: the importing file's directory, then the main
    /// file's directory, then the current working directory.
    /// </summary>
    public static class ImportResolver
    {
        /// <summary>Resolves an import spec to an existing file path, or null when nothing matches.</summary>
        public static string? ResolveImport(string importSpec, string importingFile, IEnumerable<string> extraSearchRoots)
        {
            string spec = importSpec.Trim();
            if (spec.Length >= 2 && spec[0] == '"' && spec[^1] == '"')
                return ResolveRelativePath(spec.Substring(1, spec.Length - 2), importingFile, extraSearchRoots);
            return ResolveNamespace(spec, importingFile, extraSearchRoots);
        }

        // Memoizes the declared-namespace of an already-scanned .ct file so a
        // multi-library build scanning the same roots repeatedly does not re-read.
        // Validated against the file's last-write time: a cached entry whose
        // file changed since is recomputed (the previous forever-cache could
        // serve a stale namespace after an edit in a long-running LSP).
        private static readonly Dictionary<string, (long Ticks, string? Ns)> s_namespaceCache = new(StringComparer.OrdinalIgnoreCase);

        // Memoized per-root .ct file enumeration for content scans. The scan
        // itself (walking every directory under each search root) dominated
        // LSP compile latency when a root is large (a monorepo CWD, or a
        // .purr/packages tree): it ran in full on every keystroke-triggered
        // compile. Entries are reused while fresh (5s), or longer (30s) when
        // the root directory's own mtime is unchanged; the TTL bounds how
        // long a file added in a nested directory can stay invisible.
        private static readonly Dictionary<string, (DateTime RootMtimeUtc, DateTime ScannedUtc, string[] Files)> s_ctFileListCache = new(StringComparer.OrdinalIgnoreCase);

        // Maps a dotted namespace to the compiled modules (.orbt/.oil) provided by an
        // installed .coi package. One namespace can span several modules — e.g. every
        // stdlib sub-module under `ObjektRT.std` — so the value is a list and reading
        // it merges the whole namespace tree, Java `import pkg.*`-style. Consulted
        // ahead of path-based resolution so `import OwnAudioSharp;` finds the compiled
        // modules inside the package even though there is no OwnAudioSharp.ct file.
        private static readonly Dictionary<string, List<string>> s_compiledNamespaces = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registers a dotted namespace → compiled module file mapping
        /// (used by installed <c>.coi</c> packages). Compiles to the fully
        /// qualified path so a <c>import</c> of that namespace returns the module.
        /// Repeated registration of the same file is a no-op.</summary>
        public static void RegisterCompiledNamespace(string ns, string moduleFile)
        {
            if (string.IsNullOrWhiteSpace(ns)) return;
            string abs;
            try { abs = NormalizeAbsolutePath(Path.GetFullPath(moduleFile)); }
            catch { abs = moduleFile; }
            lock (s_compiledNamespaces)
            {
                if (!s_compiledNamespaces.TryGetValue(ns, out var list))
                {
                    list = new List<string>();
                    s_compiledNamespaces[ns] = list;
                }
                if (!list.Contains(abs, StringComparer.OrdinalIgnoreCase))
                    list.Add(abs);
            }
        }

        /// <summary>Snapshot of every registered namespace → compiled-module map
        /// (the installed <c>.coi</c> packages). Used by the language server to
        /// offer package namespaces, types and modules in completion even before
        /// the importing file names them.</summary>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> GetCompiledNamespaces()
        {
            lock (s_compiledNamespaces)
            {
                var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, list) in s_compiledNamespaces)
                    result[key] = list.ToArray();
                return result;
            }
        }

        /// <summary>Every still-existing compiled module file registered by any
        /// namespace (deduped, deterministic path order).</summary>
        public static IReadOnlyList<string> GetCompiledModules()
        {
            lock (s_compiledNamespaces)
            {
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var list in s_compiledNamespaces.Values)
                    foreach (var p in list)
                        if (File.Exists(p)) files.Add(Path.GetFullPath(p));
                var sorted = new List<string>(files);
                sorted.Sort(StringComparer.OrdinalIgnoreCase);
                return sorted;
            }
        }

        /// <summary>Resolves a registered compiled-module namespace, or null.
        /// Returns the first still-existing module for single-file consumers that
        /// only need one path. Sub-namespaces are aggregated, matching
        /// <see cref="TryResolveCompiledModules"/>.</summary>
        public static string? TryResolveCompiledNamespace(string ns)
        {
            var modules = TryResolveCompiledModules(ns);
            return modules.Count > 0 ? modules[0] : null;
        }

        /// <summary>Every registered compiled module backing <paramref name="ns"/>
        /// (deterministic path order), or an empty set when none are registered.
        /// A namespace import also aggregates the compiled modules registered
        /// under any sub-namespace (<c>import ObjektRT.std</c> pulls in modules
        /// from <c>ObjektRT.std.Generics</c>, <c>ObjektRT.std.Debugging</c>, …),
        /// so one import brings in the whole compiled package tree.</summary>
        public static IReadOnlyList<string> TryResolveCompiledModules(string ns)
        {
            lock (s_compiledNamespaces)
            {
                var existing = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, list) in s_compiledNamespaces)
                {
                    if (!key.Equals(ns, StringComparison.OrdinalIgnoreCase)
                        && !key.StartsWith(ns + ".", StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (var p in list)
                        if (File.Exists(p)) existing[p] = true;
                }
                return existing.Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();
            }
        }

        /// <summary>
        /// Maps a dotted namespace to a file path: dots become directory
        /// separators and the last segment becomes the file name. Tries source
        /// (<c>.ct</c>) then compiled-reference (<c>.oir</c>/<c>.oil</c>/<c>.orbt</c>)
        /// extensions. When no file matches by location, falls back to a
        /// content search: any <c>.ct</c> under the search roots whose first
        /// declared <c>namespace</c> equals <paramref name="ns"/> is returned,
        /// regardless of its file name. Returns null when no candidate exists.
        /// </summary>
        public static string? ResolveNamespace(string ns, string importingFile, IEnumerable<string> extraSearchRoots)
        {
            // An installed .coi package may map this namespace directly to a
            // compiled module; that takes precedence so precompiled libraries
            // resolve without shipping .ct source.
            string? compiled = TryResolveCompiledNamespace(ns);
            if (compiled != null) return compiled;

            string relative = ns.Replace('.', Path.DirectorySeparatorChar);

            foreach (var ext in new[] { ".ct", ".oir", ".oil", ".orbt" })
            {
                string? hit = ResolveRelativePath(relative + ext, importingFile, extraSearchRoots);
                if (hit != null) return hit;
            }

            // No file at the expected dotted-path location. C#/Java-style
            // namespace imports don't require a type-named file: find the
            // source that DECLARES this namespace, by content. Only the
            // implicit bootstrap namespace (__builtin.*) and the pure runtime
            // .NET namespaces (System.*) are never source-located; ObjektRT.*
            // and any user/library namespaces are genuine source
            // namespaces and are scanned by content so files like ManagedPtr.ct
            // (declaring `namespace ObjektRT.std.Memory;`) resolve on name.
            return IsRuntimeBindingNamespace(ns)
                ? null
                : ResolveNamespaceByContent(ns, importingFile, extraSearchRoots);
        }

        /// <summary>True for namespace conventions that resolve at runtime /
        /// by bootstrap, never by a source file's declared namespace: the
        /// implicit <c>__builtin.*</c> bootstrap and pure .NET runtime
        /// <c>System.*</c> namespaces.</summary>
        private static bool IsRuntimeBindingNamespace(string ns)
        {
            return ns.StartsWith("__builtin", StringComparison.OrdinalIgnoreCase)
                || ns.StartsWith("System", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Scans every search root recursively for a <c>.ct</c> source whose
        /// first declared <c>namespace ...;</c> equals <paramref name="ns"/>.
        /// Returns the first (deterministic, breadth-first by directory) match,
        /// or null. This lets <c>import OwnAudioSharp;</c> resolve an
        /// arbitrarily-named file that declares <c>namespace OwnAudioSharp;</c>.
        /// Scans are memoized per namespace so a build touching the roots more
        /// than once stays cheap.
        /// </summary>
        public static string? ResolveNamespaceByContent(string ns, string importingFile, IEnumerable<string> extraSearchRoots)
        {
            if (string.IsNullOrWhiteSpace(ns)) return null;

            // Deterministic root order: importing file's dir first, then main, then extras.
            string? importingDir = SafeGetDirectoryName(importingFile);
            var roots = new List<string>();
            if (importingDir != null) roots.Add(importingDir);
            foreach (var root in extraSearchRoots)
                if (!string.IsNullOrEmpty(root) && !roots.Contains(root))
                    roots.Add(root);

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                string? hit = ScanRootForNamespace(root, ns);
                if (hit != null) return hit;
            }
            return null;
        }

        private static string? ScanRootForNamespace(string root, string ns)
        {
            // Breadth-first by depth, then by path, so results are deterministic.
            foreach (var file in EnumerateCtFilesCached(root))
            {
                if (DeclaredNamespace(file) == ns)
                    return file;
            }
            return null;
        }

        /// <summary>
        /// All <c>.ct</c> files under a root whose declared namespace equals
        /// <paramref name="ns"/> (deterministic: breadth-first by depth, then by
        /// path, so <c>Chip.ct</c> precedes <c>OwnAudio.ct</c> in the same dir).
        /// </summary>
        private static IEnumerable<string> ScanRootForFilesWithNamespace(string root, string ns)
        {
            foreach (var file in EnumerateCtFilesCached(root))
            {
                if (DeclaredNamespace(file) == ns)
                    yield return file;
            }
        }

        /// <summary>
        /// Every source module that POPULATES a namespace import — the
        /// directory-located file (dots → path separators) plus every
        /// content-matched <c>.ct</c> under the search roots that declares the
        /// namespace. <see cref="ResolveNamespace"/> keeps resolving the single
        /// first hit for single-file consumers; this variant lets a namespace
        /// span multiple files (e.g. <c>OwnAudio.ct</c> + <c>Chip.ct</c> both
        /// declaring <c>namespace OwnAudioSharp;</c>), each of which is loaded
        /// into the consuming program so all declared members resolve.
        /// </summary>
        public static IEnumerable<string> ResolveNamespaceFiles(string ns, string importingFile, IEnumerable<string> extraSearchRoots)
        {
            // Collect compiled modules from the namespace → module map (from .coi packages).
            var compiledModules = TryResolveCompiledModules(ns);

            var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in compiledModules)
                if (yielded.Add(m)) yield return m;

            // Always also check for source .ct files — they provide full Contract
            // declarations with actual bodies and member definitions that compiled
            // modules alone cannot provide. This ensures dot accessor completions
            // work even when compiled-module bindings exist.
            string relative = ns.Replace('.', Path.DirectorySeparatorChar);
            foreach (var ext in new[] { ".ct", ".oir", ".oil", ".orbt" })
            {
                string? hit = ResolveRelativePath(relative + ext, importingFile, extraSearchRoots);
                if (hit != null && yielded.Add(hit)) yield return hit;
            }

            if (IsRuntimeBindingNamespace(ns)) yield break;

            // Content search: every source declaring this namespace.
            string? importingDir = SafeGetDirectoryName(importingFile);
            var roots = new List<string>();
            if (importingDir != null) roots.Add(importingDir);
            foreach (var root in extraSearchRoots)
                if (!string.IsNullOrEmpty(root) && !roots.Contains(root))
                    roots.Add(root);

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var file in ScanRootForFilesWithNamespace(root, ns))
                {
                    if (yielded.Add(file)) yield return file;
                }
            }
        }

        /// <summary>Cached wrapper over <see cref="EnumerateCtFilesBfsUncached"/>:
        /// reuses the per-root file list while it is fresh (5s window, or 30s
        /// while the root directory mtime is unchanged) instead of re-walking
        /// the whole tree for every namespace import of every compile.</summary>
        private static string[] EnumerateCtFilesCached(string root)
        {
            DateTime rootMtime;
            try { rootMtime = Directory.GetLastWriteTimeUtc(root); }
            catch { rootMtime = DateTime.MinValue; }

            DateTime now = DateTime.UtcNow;
            lock (s_ctFileListCache)
            {
                if (s_ctFileListCache.TryGetValue(root, out var hit))
                {
                    double ageSeconds = (now - hit.ScannedUtc).TotalSeconds;
                    if (ageSeconds < 5 || (hit.RootMtimeUtc == rootMtime && ageSeconds < 30))
                        return hit.Files;
                }
            }

            var files = new List<string>();
            foreach (var f in EnumerateCtFilesBfsUncached(root))
                files.Add(f);
            string[] result = files.ToArray();

            lock (s_ctFileListCache)
            {
                if (s_ctFileListCache.Count > 64)
                    s_ctFileListCache.Clear();
                s_ctFileListCache[root] = (rootMtime, DateTime.UtcNow, result);
            }
            return result;
        }

        private static IEnumerable<string> EnumerateCtFilesBfsUncached(string root)
        {
            var dirs = new Queue<string>();
            dirs.Enqueue(root);
            while (dirs.Count > 0)
            {
                string dir = dirs.Dequeue();
                IEnumerable<string> children;
                try { children = Directory.GetFileSystemEntries(dir); }
                catch { continue; }

                // Emit this directory's .ct files first (deterministic order),
                // then queue its subdirectories for the next breadth level.
                var seenDirs = new List<string>();
                string[] ctFiles;
                try { ctFiles = Directory.GetFiles(dir, "*.ct", SearchOption.TopDirectoryOnly); }
                catch { ctFiles = Array.Empty<string>(); }
                Array.Sort(ctFiles, StringComparer.OrdinalIgnoreCase);
                foreach (var f in ctFiles) yield return f;

                foreach (var entry in children)
                {
                    if (Directory.Exists(entry)) seenDirs.Add(entry);
                }
                seenDirs.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var d in seenDirs) dirs.Enqueue(d);
            }
        }

        /// <summary>
        /// Reads the first <c>namespace</c> declaration of a <c>.ct</c> file,
        /// skipping blank lines and <c>//</c> line comments. Cheap: only reads
        /// up to the first non-comment 'namespace' token, or the first ';'.
        /// Returns the dotted namespace string, or null when the file has none
        /// (e.g. it only imports and declares contracts without a namespace).
        /// </summary>
        public static string? DeclaredNamespace(string file)
        {
            long ticks = 0;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists)
                {
                    lock (s_namespaceCache) { s_namespaceCache[file] = (0, null); }
                    return null;
                }
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch { /* fall through: recompute below */ }

            lock (s_namespaceCache)
            {
                if (ticks != 0 && s_namespaceCache.TryGetValue(file, out var cached) && cached.Ticks == ticks)
                    return cached.Ns;
            }

            string? result = null;
            try
            {
                using var reader = new StreamReader(file);
                while (!reader.EndOfStream)
                {
                    string? line = reader.ReadLine();
                    if (line == null) break;
                    string trimmed = line.TrimStart();
                    if (trimmed.Length == 0) continue;
                    if (trimmed.StartsWith("//", StringComparison.Ordinal))
                    {
                        // Keep scanning; a block comment spanning lines is rare
                        // before a namespace and not worth tracking here.
                        continue;
                    }
                    if (trimmed.StartsWith("namespace", StringComparison.OrdinalIgnoreCase))
                    {
                        string rest = trimmed.Substring("namespace".Length).TrimStart();
                        int semi = rest.IndexOf(';');
                        if (semi > 0)
                        {
                            result = rest.Substring(0, semi).Trim();
                            break;
                        }
                    }
                    // A real statement that isn't a namespace declaration is
                    // enough to stop: imports/contracts follow the namespace.
                    break;
                }
            }
            catch
            {
                result = null;
            }

            lock (s_namespaceCache) { s_namespaceCache[file] = (ticks, result); }
            return result;
        }

        /// <summary>
        /// Resolves a (possibly relative) path against the importing file's
        /// directory, then the extra search roots. Absolute paths are used
        /// directly. Returns null when no candidate exists.
        /// </summary>
        public static string? ResolveRelativePath(string relativePath, string importingFile, IEnumerable<string> extraSearchRoots)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;

            if (Path.IsPathRooted(relativePath))
            {
                string full = NormalizeAbsolutePath(relativePath);
                return File.Exists(full) ? full : null;
            }

            string? importingDir = SafeGetDirectoryName(importingFile);
            if (importingDir != null)
            {
                string candidate = NormalizeAbsolutePath(Path.Combine(importingDir, relativePath));
                if (File.Exists(candidate)) return candidate;
            }

            foreach (var root in extraSearchRoots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                string candidate = NormalizeAbsolutePath(Path.Combine(root, relativePath));
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }

        /// <summary>
        /// Normalizes a path to an absolute form without throwing. Repairs
        /// drive-relative paths like <c>foo.ct</c> (a leading separator
        /// before a drive letter) that some editors/clients produce.
        /// </summary>
        public static string NormalizeAbsolutePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.Length >= 3 && (path[0] == '\\' || path[0] == '/') && char.IsLetter(path[1]) && path[2] == ':')
                path = path.Substring(1);
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static string? SafeGetDirectoryName(string file)
        {
            try { return Path.GetDirectoryName(NormalizeAbsolutePath(file)); }
            catch { return Path.GetDirectoryName(file); }
        }
    }
}
