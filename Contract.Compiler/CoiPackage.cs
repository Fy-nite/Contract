using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace Contract.Compiler
{
    /// <summary>
    /// A Contract Overlay/Intermediate package (<c>.coi</c>): a ZIP archive that
    /// bundles precompiled Contract modules (<c>.orbt</c>/<c>.oil</c>) together with
    /// the binding assemblies (and their transitive managed + native dependencies)
    /// needed to consume them, plus a <c>manifest.json</c> that describes the
    /// package. This is Contract's analogue of Java's <c>.jar</c> or .NET's
    /// <c>.nupkg</c>.
    ///
    /// <para>Unlike a Purr git-clone package, a <c>.coi</c> is a single self-contained
    /// binary artifact: a consumer installs one file and can import its namespaces
    /// and call its (shadow/native) bindings without passing <c>--bind</c>.</para>
    /// </summary>
    public sealed class CoiManifest
    {
        /// <summary>Package name. Matches the archive stem by convention.</summary>
        public string Name { get; set; } = "";

        /// <summary>Semver version of the package.</summary>
        public string Version { get; set; } = "";

        /// <summary>Package kind: "lib" (default), reserved for future "exe".</summary>
        public string Type { get; set; } = "lib";

        /// <summary>Archive-relative compiled module paths to link in.</summary>
        public List<string> Modules { get; set; } = new();

        /// <summary>
        /// Maps an imported namespace to the archive-relative module paths that
        /// back it. One namespace may span several modules (e.g. every stdlib
        /// sub-module under <c>ObjektRT.std</c>), so each value is a list;
        /// a single string is still accepted for packages written by older
        /// tooling. Reading one is like <c>import java.util.*;</c> — the whole
        /// namespace subtree resolves.
        /// </summary>
        [System.Text.Json.Serialization.JsonConverter(typeof(NamespaceMapConverter))]
        public Dictionary<string, List<string>>? Namespaces { get; set; }

        /// <summary>Archive-relative managed assemblies to auto-register as bindings.</summary>
        public List<string> Bindings { get; set; } = new();

        /// <summary>Transitive .coi dependencies (name → version range).</summary>
        public Dictionary<string, string>? Dependencies { get; set; }
    }

    /// <summary>
    /// A <c>.coi</c> package loaded from disk or from an archive stream. Provides
    /// access to the manifest and targeted entry extraction of the compiled modules
    /// and binding assemblies a consumer needs.
    /// </summary>
    public sealed class CoiPackage : IDisposable
    {
        /// <summary>The manifest read from the top of the archive.</summary>
        public CoiManifest Manifest { get; }

        private readonly ZipArchive _archive;
        private bool _disposed;

        private CoiPackage(CoiManifest manifest, ZipArchive archive)
        {
            Manifest = manifest;
            _archive = archive;
        }

        public static bool IsCoiFile(string path)
            => string.Equals(Path.GetExtension(path), ".coi", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Opens a <c>.coi</c> archive from a file path and reads its manifest.
        /// Throws <see cref="FormatException"/> when the archive or manifest is
        /// malformed.
        /// </summary>
        public static CoiPackage Open(string path)
        {
            ZipArchive archive;
            try
            {
                archive = ZipFile.OpenRead(path);
            }
            catch (Exception ex)
            {
                throw new FormatException($"'{path}' is not a valid .coi archive: {ex.Message}", ex);
            }

            var manifestEntry = archive.Entries.FirstOrDefault(e => e.FullName == "manifest.json")
                ?? throw new FormatException($"'{path}' has no manifest.json at its root");

            CoiManifest manifest;
            try
            {
                using var sr = new StreamReader(manifestEntry.Open());
                manifest = JsonSerializer.Deserialize<CoiManifest>(sr.ReadToEnd(), JsonOptions)
                    ?? new CoiManifest();
            }
            catch (JsonException ex)
            {
                throw new FormatException($"Malformed manifest.json in '{path}': {ex.Message}", ex);
            }

            return new CoiPackage(manifest, archive);
        }

        /// <summary>True when the archive contains an entry at <paramref name="path"/>.</summary>
        public bool Contains(string path)
            => _archive.GetEntry(NormalizeEntry(path)) != null;

        /// <summary>Returns the relative <c>lib/</c> paths of every compiled module.</summary>
        public IEnumerable<string> ModulePaths()
        {
            foreach (var m in Manifest.Modules)
                if (Contains(m))
                    yield return m;
        }

        /// <summary>
        /// Extracts <paramref name="archivePath"/> (relative to the archive root,
        /// using forward slashes) to <paramref name="destinationFile"/>, creating
        /// the destination directory. Returns false when the entry is absent.
        /// </summary>
        public bool ExtractTo(string archivePath, string destinationFile)
        {
            var entry = _archive.GetEntry(NormalizeEntry(archivePath));
            if (entry == null) return false;
            string dir = Path.GetDirectoryName(Path.GetFullPath(destinationFile))!;
            Directory.CreateDirectory(dir);
            entry.ExtractToFile(destinationFile, overwrite: true);
            return true;
        }

        /// <summary>
        /// Copies <paramref name="archivePath"/>'s contents into a byte buffer.
        /// Returns null when the entry is absent.
        /// </summary>
        public byte[]? ReadBytes(string archivePath)
        {
            var entry = _archive.GetEntry(NormalizeEntry(archivePath));
            if (entry == null) return null;
            using var ms = new MemoryStream();
            using var s = entry.Open();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _archive.Dispose();
        }

        /// <summary>All archive-relative paths (forward slashes) of managed DLLs under <c>bindings/</c>.</summary>
        public IEnumerable<string> BindingDllPaths()
        {
            foreach (var b in Manifest.Bindings)
                if (Contains(b))
                    yield return b;
        }

        private static string NormalizeEntry(string path)
            => path.Replace('\\', '/').TrimStart('/');

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
    }

    /// <summary>
    /// Reads/writes the manifest <c>namespaces</c> map. Values are written as
    /// arrays; a single string (older manifests) is accepted on read.
    /// </summary>
    public sealed class NamespaceMapConverter
        : System.Text.Json.Serialization.JsonConverter<Dictionary<string, List<string>>?>
    {
        public override Dictionary<string, List<string>>? Read(ref System.Text.Json.Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.Null)
                return null;
            if (reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                throw new JsonException("Expected an object for 'namespaces'.");

            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject) return map;
                if (reader.TokenType != System.Text.Json.JsonTokenType.PropertyName)
                    continue;
                string ns = reader.GetString() ?? "";
                reader.Read();
                var list = new List<string>();
                switch (reader.TokenType)
                {
                    case System.Text.Json.JsonTokenType.String:
                        list.Add(reader.GetString() ?? "");
                        break;
                    case System.Text.Json.JsonTokenType.StartArray:
                        while (reader.Read() && reader.TokenType != System.Text.Json.JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == System.Text.Json.JsonTokenType.String)
                                list.Add(reader.GetString() ?? "");
                        }
                        break;
                }
                map[ns] = list;
            }
            return map;
        }

        public override void Write(System.Text.Json.Utf8JsonWriter writer, Dictionary<string, List<string>>? value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            if (value != null)
            {
                foreach (var (ns, paths) in value)
                {
                    writer.WritePropertyName(ns);
                    writer.WriteStartArray();
                    foreach (var p in paths ?? new List<string>())
                        writer.WriteStringValue(p);
                    writer.WriteEndArray();
                }
            }
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Discovers installed <c>.coi</c> packages under a project's
    /// <c>.purr/packages/</c> directory and registers their compiled-namespace
    /// maps so <c>import PkgNs;</c> resolves to the package's compiled module,
    /// and reports their module directories and binding assembly paths. Shared by
    /// the CLI and the language server so both resolve a project's packages.
    /// </summary>
    public static class CoiResolver
    {
        /// <summary>
        /// Registers the namespace → module map of every installed <c>.coi</c>
        /// package under <paramref name="projectRoot"/> and returns the search
        /// roots (each package's <c>lib/</c> dir, then the package root) so
        /// compiled references are also found by path. Call before importing.
        /// </summary>
        public static List<string> RegisterPackages(string projectRoot)
        {
            var roots = new List<string>();
            var packagesDir = System.IO.Path.Combine(projectRoot, ".purr", "packages");
            if (!System.IO.Directory.Exists(packagesDir)) return roots;

            foreach (var pkgDir in System.IO.Directory.GetDirectories(packagesDir))
            {
                var manifest = LoadManifest(System.IO.Path.Combine(pkgDir, "manifest.json"));
                if (manifest == null) continue;

                if (manifest.Namespaces != null)
                {
                    foreach (var (ns, modPaths) in manifest.Namespaces)
                    {
                        foreach (var modPath in modPaths ?? new List<string>())
                        {
                            string abs = System.IO.Path.Combine(pkgDir, modPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                            if (System.IO.File.Exists(abs)) ImportResolver.RegisterCompiledNamespace(ns, abs);
                        }
                    }
                }

                // Also register every namespace actually declared by the
                // package's modules. Pack manifests may only list a project's
                // broad namespace (e.g. ObjektRT.std) while a module declares a
                // sub-namespace (ObjektRT.std.Generics) that consumers import.
                foreach (var modPath in manifest.Modules)
                {
                    string abs = System.IO.Path.Combine(pkgDir, modPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    if (!System.IO.File.Exists(abs)) continue;
                    foreach (var ns in GetModuleNamespaces(abs))
                        ImportResolver.RegisterCompiledNamespace(ns, abs);
                }

                string lib = System.IO.Path.Combine(pkgDir, "lib");
                if (System.IO.Directory.Exists(lib)) roots.Add(lib);
                roots.Add(pkgDir);
            }
            return roots;
        }

        private static readonly Dictionary<string, (long Ticks, long Length, List<string> Namespaces)> s_moduleNamespaceCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_moduleNamespaceGate = new();

        /// <summary>
        /// Reads the dotted namespaces actually declared by the types in a
        /// compiled module (<c>.orbt</c>/<c>.oil</c>/<c>.oir</c>). Nested classes
        /// are folded into their enclosing type's namespace (sum-type variants
        /// such as <c>option.Value</c> report <c>ObjektRT.std.Generics</c>, not
        /// <c>ObjektRT.std.Generics.option</c>).
        /// </summary>
        public static IReadOnlyList<string> GetModuleNamespaces(string modulePath)
        {
            string full;
            long ticks = 0, length = 0;
            try
            {
                full = Path.GetFullPath(modulePath);
                var info = new FileInfo(full);
                if (!info.Exists) return Array.Empty<string>();
                ticks = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
            }
            catch { return Array.Empty<string>(); }

            lock (s_moduleNamespaceGate)
            {
                if (s_moduleNamespaceCache.TryGetValue(full, out var hit)
                    && hit.Ticks == ticks && hit.Length == length)
                    return hit.Namespaces;
            }

            var namespaces = new List<string>();
            try
            {
                ObjektRT.Core.Model.ORBTModule module = Path.GetExtension(full).Equals(".orbt", StringComparison.OrdinalIgnoreCase)
                    ? ObjektRT.Core.Serialization.OrbtFileReader.ReadFile(full)
                    : ObjektRT.Core.Parsing.OilFileReader.ParseFile(full);

                var typeNames = module.Types
                    .Select(t => module.Resolve(t.NameIndex))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
                var typeSet = new HashSet<string>(typeNames, StringComparer.OrdinalIgnoreCase);
                var nsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in typeNames)
                {
                    string top = name;
                    while (true)
                    {
                        int parentDot = top.LastIndexOf('.');
                        if (parentDot <= 0) break;
                        string prefix = top[..parentDot];
                        if (!typeSet.Contains(prefix)) break;
                        top = prefix;
                    }
                    int nsDot = top.LastIndexOf('.');
                    if (nsDot > 0) nsSet.Add(top[..nsDot]);
                }
                namespaces = nsSet.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch { namespaces = new List<string>(); }

            lock (s_moduleNamespaceGate)
            {
                if (s_moduleNamespaceCache.Count > 512) s_moduleNamespaceCache.Clear();
                s_moduleNamespaceCache[full] = (ticks, length, namespaces);
            }
            return namespaces;
        }

        /// <summary>Returns the absolute binding-assembly paths auto-provided by
        /// every installed <c>.coi</c> package (its <c>bindings/*.dll</c>).</summary>
        public static List<string> InstalledBindingAssemblies(string projectRoot)
        {
            var result = new List<string>();
            var packagesDir = System.IO.Path.Combine(projectRoot, ".purr", "packages");
            if (!System.IO.Directory.Exists(packagesDir)) return result;

            foreach (var pkgDir in System.IO.Directory.GetDirectories(packagesDir))
            {
                var manifest = LoadManifest(System.IO.Path.Combine(pkgDir, "manifest.json"));
                if (manifest == null) continue;
                foreach (var b in manifest.Bindings)
                {
                    string path = System.IO.Path.Combine(pkgDir, b);
                    if (System.IO.File.Exists(path)) result.Add(path);
                }
            }
            return result;
        }

        /// <summary>Reads a <c>manifest.json</c> from an installed (extracted)
        /// package directory, or null. The file is plain JSON — not a zip — so
        /// this deserializes directly.</summary>
        public static CoiManifest? LoadManifest(string manifestPath)
        {
            if (!System.IO.File.Exists(manifestPath)) return null;
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<CoiManifest>(
                    System.IO.File.ReadAllText(manifestPath),
                    new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
            }
            catch { return null; }
        }
    }
}

