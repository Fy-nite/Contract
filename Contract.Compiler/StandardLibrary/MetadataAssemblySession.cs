using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Contract.Compiler.StandardLibrary;

/// <summary>
/// Disposable metadata-only view over the assemblies a compilation references.
/// Uses <see cref="MetadataLoadContext"/> so compile-time reflection reads type
/// tables without loading/executing host code or permanently pinning DLLs in
/// the compiler/LSP process. Dispose after the compile finishes: no <see cref="Type"/>,
/// <see cref="MethodInfo"/> or <see cref="Assembly"/> object escapes into the
/// retained AST/symbol table (those hold <see cref="MetadataTypeRef"/> snapshots).
/// </summary>
public sealed class MetadataAssemblySession : IDisposable
{
    private readonly MetadataLoadContext _context;
    private readonly Dictionary<string, string> _pathsBySimpleName;
    private readonly Dictionary<string, Assembly> _loadedByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Assembly> _loadedBySimpleName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Assembly> _loaded = new();

    public IReadOnlyList<Assembly> LoadedAssemblies => _loaded;

    public MetadataAssemblySession(IEnumerable<string> assemblyPaths)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void AddPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            if (!File.Exists(full)) return;
            string ext = Path.GetExtension(full);
            if (!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) return;
            string simple = Path.GetFileNameWithoutExtension(full);
            if (!map.ContainsKey(simple)) map[simple] = full;
        }

        // Framework/runtime assemblies first so host copies never shadow them.
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                AddPath(p);
        }
        string? runtimeDir = null;
        try { runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location); } catch { }
        if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
        {
            foreach (var dll in Directory.GetFiles(runtimeDir, "*.dll")) AddPath(dll);
        }

        // Explicit reference assemblies and every sibling in their directories
        // (host dependencies such as Origami.dll live beside Paper.dll).
        foreach (var spec in assemblyPaths)
        {
            if (string.IsNullOrWhiteSpace(spec)) continue;
            if (Directory.Exists(spec))
            {
                foreach (var dll in Directory.GetFiles(spec, "*.dll")) AddPath(dll);
                continue;
            }
            if (!File.Exists(spec)) continue;
            AddPath(spec);
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(spec));
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    foreach (var dll in Directory.GetFiles(dir, "*.dll")) AddPath(dll);
            }
            catch { }
        }

        _pathsBySimpleName = map;
        _context = new MetadataLoadContext(new PathAssemblyResolver(map.Values), "System.Private.CoreLib");
    }

    /// <summary>Loads a metadata-only assembly from an explicit file path.</summary>
    public Assembly? LoadFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = Path.GetFullPath(path); } catch { return null; }
        if (_loadedByPath.TryGetValue(full, out var existing)) return existing;
        if (!File.Exists(full)) return null;
        try
        {
            var asm = _context.LoadFromAssemblyPath(full);
            _loadedByPath[full] = asm;
            string? simple = null;
            try { simple = asm.GetName().Name; } catch { }
            if (!string.IsNullOrEmpty(simple))
            {
                _loadedBySimpleName.TryAdd(simple!, asm);
                _pathsBySimpleName.TryAdd(simple!, full);
            }
            _loaded.Add(asm);
            return asm;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves a project <c>LinkAssemblies</c>/<c>&lt;AssemblyRef&gt;</c> spec:
    /// a path relative to <paramref name="sourceDir"/> or a simple assembly name
    /// already loaded or present in the candidate reference set.
    /// </summary>
    public Assembly? ResolveAssembly(string nameOrPath, string? sourceDir)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return null;
        string name = nameOrPath.Trim().Trim('"');
        if (name.Length == 0) return null;

        bool pathLike = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || name.Contains('/') || name.Contains('\\');
        if (pathLike)
        {
            string candidate = Path.IsPathRooted(name)
                ? name
                : Path.Combine(sourceDir ?? Environment.CurrentDirectory, name);
            if (File.Exists(candidate)) return LoadFromPath(candidate);

            // Compiled facades carry a bare file name (Path: "V12.dll") that
            // was valid where they were generated, but not relative to the
            // consuming script. Fall back to the same-named assembly in the
            // project's reference set (installed .coi bindings, NuGet-restored
            // packages, linked/binding assemblies).
            string simple = Path.GetFileNameWithoutExtension(name);
            if (_loadedBySimpleName.TryGetValue(simple, out var loadedByPath)) return loadedByPath;
            if (_pathsBySimpleName.TryGetValue(simple, out var knownPath)) return LoadFromPath(knownPath);
            return null;
        }

        if (_loadedBySimpleName.TryGetValue(name, out var loaded)) return loaded;
        if (_pathsBySimpleName.TryGetValue(name, out var path)) return LoadFromPath(path);
        return null;
    }

    /// <summary>Finds a public/internal type by full name among loaded metadata
    /// assemblies and core framework assemblies (for <c>&lt;ClrImport&gt;</c>
    /// validation without touching runtime <c>Type.GetType</c> loads).</summary>
    public Type? FindType(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        foreach (var asm in _loaded)
        {
            try
            {
                var t = asm.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }
            catch { }
        }
        foreach (var simple in new[] { "System.Runtime", "System.Private.CoreLib", "mscorlib", "netstandard", "System.Collections" })
        {
            if (!_pathsBySimpleName.TryGetValue(simple, out var path)) continue;
            var asm = LoadFromPath(path);
            if (asm == null) continue;
            try
            {
                var t = asm.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }
            catch { }
        }
        return null;
    }

    public void Dispose() => _context.Dispose();
}
