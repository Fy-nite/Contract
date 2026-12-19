using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Contract.Compiler;

/// <summary>One package recorded in a project's NuGet restore lock.</summary>
public sealed class NuGetRestoredPackageInfo
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>Path relative to <c>.purr/nuget/</c> (id/version).</summary>
    public string Path { get; set; } = "";
    /// <summary>Managed assemblies relative to the package directory.</summary>
    public List<string> Assemblies { get; set; } = new();
}

/// <summary>Contents of <c>.purr/nuget/restore.lock.json</c>.</summary>
public sealed class NuGetRestoreLock
{
    public int Version { get; set; } = 1;
    public List<string> Requested { get; set; } = new();
    public List<NuGetRestoredPackageInfo> Packages { get; set; } = new();
}

/// <summary>Outcome of one restore pass.</summary>
public sealed class NuGetRestoreResult
{
    public int RestoredCount { get; set; }
    public bool Success => Errors.Count == 0;
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Resolves and restores NuGet packages for a Contract project.
///
/// Packages are looked up in this order:
///   1. local feeds: <c>$(PURR_HOME)/packages</c> (where <c>vcsdk sync</c> and
///      <c>tools/pack-purr.ps1</c> publish <c>Finite.V12.*</c>), plus local
///      directory sources declared in any <c>nuget.config</c> above the project;
///   2. the local caches: <c>$(PURR_HOME)/nuget</c> and the NuGet global packages
///      folder (<c>NUGET_PACKAGES</c>, else <c>~/.nuget/packages</c>);
///   3. nuget.org's v3 flat-container API as the online fallback.
///
/// Packages are cached globally at <c>$(PURR_HOME)/nuget/{id}/{version}/</c>
/// and linked into projects at <c>.purr/nuget/{id}/{version}/</c>. Transitive
/// dependencies are resolved from each package's <c>.nuspec</c>, so a
/// dependency-only metapackage such as <c>Finite.V12.All</c> pulls in every
/// module assembly it depends on.
/// </summary>
public sealed class NuGetResolver
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private const string FlatContainer = "https://api.nuget.org/v3-flatcontainer";

    /// <summary>Purr home directory (<c>PURR_HOME</c>, else <c>~/.purr</c>).</summary>
    public static string PurrHome { get; } = ResolvePurrHome();

    /// <summary>Global cache directory (<c>$(PURR_HOME)/nuget</c>).</summary>
    public static string GlobalCacheDirStatic { get; } = Path.Combine(PurrHome, "nuget");

    /// <summary>NuGet global packages folder (<c>NUGET_PACKAGES</c>, else <c>~/.nuget/packages</c>).</summary>
    public static string NuGetPackagesDir { get; } =
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } overrideDir
            ? overrideDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget", "packages");

    /// <summary>Purr package feed directory (<c>$(PURR_HOME)/packages</c>).</summary>
    public static string PurrPackageFeed => Path.Combine(PurrHome, "packages");

    /// <summary>Global cache directory (<c>$(PURR_HOME)/nuget</c>).</summary>
    public string GlobalCacheDir { get; }

    /// <summary>Local project packages directory (<c>.purr/nuget</c>).</summary>
    public string? ProjectNuGetDir { get; }

    /// <summary>Absolute project root this resolver restores into, if any.</summary>
    public string? ProjectRoot { get; }

    /// <summary>Local directory feeds that exist on this machine.</summary>
    public List<string> LocalFeeds { get; }

    private readonly List<string> _feedsToScan = new();
    private readonly Dictionary<string, List<string>> _feedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _onlineVersions = new(StringComparer.OrdinalIgnoreCase);

    static NuGetResolver()
    {
        // NuGet.org requires a User-Agent header.
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("ContractCompiler/1.0");
    }

    public NuGetResolver(string? projectRoot = null)
    {
        ProjectRoot = projectRoot == null ? null : Path.GetFullPath(projectRoot);
        GlobalCacheDir = GlobalCacheDirStatic;
        if (ProjectRoot != null)
            ProjectNuGetDir = Path.Combine(ProjectRoot, ".purr", "nuget");
        LocalFeeds = DiscoverLocalFeeds(ProjectRoot);
        _feedsToScan.AddRange(LocalFeeds);
    }

    private static string ResolvePurrHome()
    {
        string? env = Environment.GetEnvironmentVariable("PURR_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".purr");
    }

    // ── Lock file / restore status ─────────────────────────────

    public static string LockFilePath(string projectRoot)
        => Path.Combine(projectRoot, ".purr", "nuget", "restore.lock.json");

    private static readonly JsonSerializerOptions LockJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static NuGetRestoreLock? ReadLock(string projectRoot)
    {
        string path = LockFilePath(projectRoot);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<NuGetRestoreLock>(File.ReadAllText(path), LockJsonOptions);
        }
        catch { return null; }
    }

    private static string NormalizeRequested(Contract.Compiler.NuGetDependency dep)
    {
        string name = (dep.Name ?? "").Trim().ToLowerInvariant();
        string version = (dep.Version ?? "").Trim();
        if (version.Length == 0) version = "*";
        return $"{name} {version.ToLowerInvariant()}";
    }

    /// <summary>
    /// True when the project's NuGet dependencies have not been restored, the
    /// restore lock is stale, or any restored package/file has disappeared.
    /// This is what lets <c>ccl build</c> repair a partially deleted
    /// <c>.purr/nuget</c> tree before the compiler runs.
    /// </summary>
    public static bool NeedsRestore(ContractProject project)
    {
        if (project.NuGetDependencies == null || project.NuGetDependencies.Count == 0) return false;
        if (string.IsNullOrEmpty(project.RootPath)) return false;

        var lockData = ReadLock(project.RootPath);
        if (lockData == null) return true;

        var requested = project.NuGetDependencies.Select(NormalizeRequested).ToList();
        if (lockData.Requested == null || lockData.Requested.Count != requested.Count) return true;
        for (int i = 0; i < requested.Count; i++)
        {
            if (!string.Equals(lockData.Requested[i], requested[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        string nugetRoot = Path.Combine(project.RootPath, ".purr", "nuget");
        foreach (var pkg in lockData.Packages ?? new List<NuGetRestoredPackageInfo>())
        {
            string pkgDir = Path.Combine(nugetRoot, pkg.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(pkgDir)) return true;
            foreach (var asm in pkg.Assemblies ?? new List<string>())
            {
                string file = Path.Combine(pkgDir, asm.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(file)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns every managed assembly restored into the project's
    /// <c>.purr/nuget/</c> directory. When a restore lock exists only the
    /// packages it records are returned, so stale package versions left behind
    /// by an older restore cannot leak into compilation.
    /// </summary>
    public static List<string> GetRestoredAssemblyPaths(string projectRoot)
    {
        var result = new List<string>();
        string nugetRoot = Path.Combine(projectRoot, ".purr", "nuget");
        if (!Directory.Exists(nugetRoot)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            if (!File.Exists(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            if (seen.Add(full)) result.Add(full);
        }

        var lockData = ReadLock(projectRoot);
        if (lockData != null)
        {
            foreach (var pkg in lockData.Packages ?? new List<NuGetRestoredPackageInfo>())
            {
                string pkgDir = Path.Combine(nugetRoot, pkg.Path.Replace('/', Path.DirectorySeparatorChar));
                foreach (var asm in pkg.Assemblies ?? new List<string>())
                    Add(Path.Combine(pkgDir, asm.Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        else
        {
            foreach (var dll in Directory.EnumerateFiles(nugetRoot, "*.dll", SearchOption.AllDirectories))
            {
                if (IsManagedAssemblyLocation(nugetRoot, dll)) Add(dll);
            }
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static bool IsManagedAssemblyLocation(string root, string dllPath)
    {
        string rel = Path.GetRelativePath(root, dllPath).Replace('\\', '/');
        var parts = rel.Split('/');
        // Skip native runtime assets (runtimes/<rid>/native/*.dll).
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("native", StringComparison.OrdinalIgnoreCase)) return false;
        }
        // NuGet layout: lib/<tfm>/*.dll or ref/<tfm>/*.dll; our cached layout
        // flattens that to lib/*.dll. Restored managed assemblies always live
        // under a lib/ or ref/ folder.
        return parts.Any(p => p.Equals("lib", StringComparison.OrdinalIgnoreCase)
                           || p.Equals("ref", StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> ManagedAssembliesInPackage(string packageDir)
    {
        var result = new List<string>();
        string lib = Path.Combine(packageDir, "lib");
        string refDir = Path.Combine(packageDir, "ref");
        string searchRoot = Directory.Exists(lib) ? lib : refDir;
        if (!Directory.Exists(searchRoot)) return result;
        foreach (var dll in Directory.EnumerateFiles(searchRoot, "*.dll", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(packageDir, dll).Replace('\\', '/');
            result.Add(rel);
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    // ── Feed discovery ─────────────────────────────────────────

    private static List<string> DiscoverLocalFeeds(string? projectRoot)
    {
        var feeds = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFeed(string? candidate, string? baseDir = null)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string value = candidate.Trim();
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return;
            string full;
            try
            {
                full = Path.IsPathRooted(value)
                    ? Path.GetFullPath(value)
                    : Path.GetFullPath(Path.Combine(baseDir ?? Environment.CurrentDirectory, value));
            }
            catch { return; }
            if (!Directory.Exists(full)) return;
            if (seen.Add(full)) feeds.Add(full);
        }

        // The Purr feed is where vcsdk sync / pack-purr.ps1 publishes Finite.V12.*.
        AddFeed(PurrPackageFeed);

        // nuget.config files (project/ancestors, then user-level), mirroring the
        // .NET SDK's local package-source discovery.
        var configPaths = new List<string>();
        if (!string.IsNullOrEmpty(projectRoot))
        {
            var dir = new DirectoryInfo(projectRoot);
            var chain = new List<string>();
            while (dir != null)
            {
                chain.Add(dir.FullName);
                dir = dir.Parent;
            }
            chain.Reverse(); // farthest first, nearest last
            foreach (var d in chain)
            {
                foreach (var name in new[] { "nuget.config", "NuGet.Config" })
                {
                    string p = Path.Combine(d, name);
                    if (File.Exists(p) && !configPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                        configPaths.Add(p);
                }
            }
        }
        foreach (var userCfg in UserNuGetConfigPaths())
            if (File.Exists(userCfg) && !configPaths.Contains(userCfg, StringComparer.OrdinalIgnoreCase))
                configPaths.Add(userCfg);

        foreach (var cfg in configPaths)
        {
            try
            {
                var doc = XDocument.Load(cfg);
                string cfgDir = Path.GetDirectoryName(Path.GetFullPath(cfg))!;
                foreach (var add in doc.Descendants().Where(e => e.Name.LocalName.Equals("add", StringComparison.OrdinalIgnoreCase)))
                {
                    var parent = add.Parent;
                    if (parent == null || !parent.Name.LocalName.Equals("packageSources", StringComparison.OrdinalIgnoreCase))
                        continue;
                    AddFeed(add.Attribute("value")?.Value, cfgDir);
                }
            }
            catch { /* a malformed config must not break restore */ }
        }
        return feeds;
    }

    private static IEnumerable<string> UserNuGetConfigPaths()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            yield return Path.Combine(appData, "NuGet", "NuGet.Config");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            yield return Path.Combine(home, ".nuget", "NuGet", "NuGet.Config");
            yield return Path.Combine(home, ".config", "NuGet", "NuGet.Config");
        }
    }

    private List<string> FeedNupkgFiles(string feedDir)
    {
        if (_feedFiles.TryGetValue(feedDir, out var cached)) return cached;
        var files = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(feedDir, "*.nupkg", SearchOption.TopDirectoryOnly))
                files.Add(f);
        }
        catch { }
        _feedFiles[feedDir] = files;
        return files;
    }

    // ── Public restore API ─────────────────────────────────────

    /// <summary>
    /// Restores all NuGet dependencies listed in a project, including their
    /// transitive dependencies, into the global cache and the project-local
    /// <c>.purr/nuget/</c> directory. Writes the restore lock on success.
    /// </summary>
    public async Task<NuGetRestoreResult> RestoreAllAsync(List<Contract.Compiler.NuGetDependency> deps)
    {
        var result = new NuGetRestoreResult();
        var resolved = new Dictionary<string, NuGetRestoredPackageInfo>(StringComparer.OrdinalIgnoreCase);
        var inProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (ProjectNuGetDir != null)
        {
            try
            {
                Directory.CreateDirectory(ProjectNuGetDir);
                string lockPath = LockFilePath(ProjectRoot ?? ProjectNuGetDir);
                if (File.Exists(lockPath)) File.Delete(lockPath);
            }
            catch { }
        }

        foreach (var dep in deps)
        {
            string name = (dep.Name ?? "").Trim();
            if (name.Length == 0)
            {
                result.Errors.Add("NuGet dependency has an empty Name.");
                continue;
            }
            string spec = string.IsNullOrWhiteSpace(dep.Version) ? "*" : dep.Version.Trim();
            await ResolveAndMaterializeAsync(name, spec, resolved, inProgress, result.Errors);
        }

        result.RestoredCount = resolved.Count;
        if (result.Success && ProjectRoot != null)
        {
            var lockData = new NuGetRestoreLock
            {
                Version = 1,
                Requested = deps.Select(NormalizeRequested).ToList(),
                Packages = resolved.Values
                    .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            };
            try
            {
                string lockPath = LockFilePath(ProjectRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
                File.WriteAllText(lockPath, JsonSerializer.Serialize(lockData, LockJsonOptions));
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Failed to write NuGet restore lock: {ex.Message}");
            }
        }
        return result;
    }

    // ── Restore internals ──────────────────────────────────────

    private sealed class LocalCandidate
    {
        public required NuGetVersion Version { get; init; }
        public required string Original { get; init; }
        public string? FeedNupkg { get; set; }
        public string? CacheDir { get; set; }
        public string? GlobalPackagesDir { get; set; }
        public string? ProjectDir { get; set; }
    }

    private async Task ResolveAndMaterializeAsync(
        string id, string versionSpec,
        Dictionary<string, NuGetRestoredPackageInfo> resolved,
        HashSet<string> inProgress,
        List<string> errors,
        int depth = 0)
    {
        string idLower = id.ToLowerInvariant();
        if (inProgress.Contains(idLower)) return; // dependency cycle
        if (depth > 64)
        {
            errors.Add($"NuGet dependency graph for '{id}' is too deep (cycle?).");
            return;
        }

        var spec = VersionSpec.Parse(versionSpec);
        if (spec == null)
        {
            errors.Add($"Invalid NuGet version range '{versionSpec}' for package '{id}'.");
            return;
        }

        // 1. Local feeds/caches first.
        var candidate = SelectLocalCandidate(idLower, spec);
        string chosenVersion;
        if (candidate != null)
        {
            chosenVersion = candidate.Original;
        }
        else
        {
            // 2. Online (nuget.org) fallback.
            var online = await SelectOnlineVersionAsync(idLower, spec);
            if (online == null)
            {
                errors.Add(DescribeNotFound(id, versionSpec));
                return;
            }
            chosenVersion = online;
        }

        // One resolved version per package id: keep the higher version if two
        // constraints disagree.
        if (resolved.TryGetValue(idLower, out var existing))
        {
            if (string.Equals(existing.Version, chosenVersion, StringComparison.OrdinalIgnoreCase))
                return;
            var existingVer = NuGetVersion.TryParse(existing.Version);
            var chosenVer = NuGetVersion.TryParse(chosenVersion);
            if (existingVer != null && chosenVer != null && chosenVer.CompareTo(existingVer) <= 0)
                return;
            resolved.Remove(idLower);
        }

        inProgress.Add(idLower);
        try
        {
            string cacheDir = Path.Combine(GlobalCacheDir, idLower, chosenVersion);
            Directory.CreateDirectory(cacheDir);
            string? nupkgPath = await MaterializeInCacheAsync(id, idLower, chosenVersion, candidate, cacheDir, errors);
            if (nupkgPath == null && errors.Count > 0 && !File.Exists(Path.Combine(cacheDir, ".extracted")))
                return;

            // Link into the project-local .purr/nuget tree. Only the managed
            // compile/runtime assemblies + nuspec are copied; the nupkg and
            // heavyweight runtimes/ trees stay in the global cache.
            string? linkDir = null;
            if (ProjectNuGetDir != null)
            {
                linkDir = Path.Combine(ProjectNuGetDir, idLower, chosenVersion);
                CopyPackageToProject(cacheDir, linkDir, idLower);
            }
            string pkgDir = linkDir ?? cacheDir;
            var info = new NuGetRestoredPackageInfo
            {
                Id = id,
                Version = chosenVersion,
                Path = $"{idLower}/{chosenVersion}",
                Assemblies = ManagedAssembliesInPackage(pkgDir),
            };
            resolved[idLower] = info;
            Console.WriteLine($"  {id} {chosenVersion} ok");

            // Transitive dependencies from the .nuspec.
            List<(string Id, string Version)> deps;
            string? cachedNuspec = Path.Combine(cacheDir, $"{idLower}.nuspec");
            if (nupkgPath != null && File.Exists(nupkgPath))
                deps = ReadDependenciesFromNupkg(nupkgPath, id);
            else if (File.Exists(cachedNuspec))
                deps = ReadDependenciesFromNuspecFile(cachedNuspec);
            else
                deps = new();

            foreach (var (depId, depVersion) in deps)
            {
                if (depId.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
                await ResolveAndMaterializeAsync(depId, depVersion, resolved, inProgress, errors, depth + 1);
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to restore NuGet package '{id} {chosenVersion}': {ex.Message}");
        }
        finally
        {
            inProgress.Remove(idLower);
        }
    }

    private string DescribeNotFound(string id, string spec)
    {
        var feeds = LocalFeeds.Count == 0 ? "(none)" : string.Join(", ", LocalFeeds);
        return $"NuGet package '{id}' {spec} was not found in local feeds ({feeds}), " +
               $"the NuGet cache ({NuGetPackagesDir}, {GlobalCacheDir}), or on nuget.org.";
    }

    private async Task<string?> MaterializeInCacheAsync(
        string id, string idLower, string version,
        LocalCandidate? candidate, string cacheDir, List<string> errors)
    {
        string marker = Path.Combine(cacheDir, ".extracted");
        string canonicalNupkg = Path.Combine(cacheDir, $"{idLower}.{version}.nupkg");
        string? nupkgPath = File.Exists(canonicalNupkg) ? canonicalNupkg : null;

        // Already extracted by a previous restore and still intact?
        if (File.Exists(marker) && (nupkgPath != null || File.Exists(Path.Combine(cacheDir, $"{idLower}.nuspec"))
                                                        || Directory.Exists(Path.Combine(cacheDir, "lib"))
                                                        || Directory.Exists(Path.Combine(cacheDir, "ref"))
                                                        || Directory.Exists(Path.Combine(cacheDir, "runtimes"))))
        {
            return nupkgPath;
        }

        // Find a .nupkg on disk: local feed, global packages folder, project link.
        if (nupkgPath == null && candidate?.FeedNupkg != null && File.Exists(candidate.FeedNupkg))
            nupkgPath = candidate.FeedNupkg;
        if (nupkgPath == null && candidate?.GlobalPackagesDir != null)
        {
            string gpNupkg = Path.Combine(candidate.GlobalPackagesDir, $"{idLower}.{version}.nupkg");
            if (!File.Exists(gpNupkg))
            {
                // Some global-cache entries use the package's preserved casing.
                try
                {
                    gpNupkg = Directory.EnumerateFiles(candidate.GlobalPackagesDir, "*.nupkg").FirstOrDefault()
                              ?? gpNupkg;
                }
                catch { }
            }
            if (File.Exists(gpNupkg)) nupkgPath = gpNupkg;
        }
        if (nupkgPath == null && candidate?.ProjectDir != null)
        {
            string prjNupkg = Path.Combine(candidate.ProjectDir, $"{idLower}.{version}.nupkg");
            if (!File.Exists(prjNupkg))
            {
                try
                {
                    prjNupkg = Directory.EnumerateFiles(candidate.ProjectDir, "*.nupkg").FirstOrDefault()
                               ?? prjNupkg;
                }
                catch { }
            }
            if (File.Exists(prjNupkg)) nupkgPath = prjNupkg;
        }
        if (nupkgPath == null && candidate?.CacheDir != null && !string.Equals(Path.GetFullPath(candidate.CacheDir), Path.GetFullPath(cacheDir), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string cacheNupkg = Directory.EnumerateFiles(candidate.CacheDir, "*.nupkg").FirstOrDefault() ?? "";
                if (File.Exists(cacheNupkg)) nupkgPath = cacheNupkg;
            }
            catch { }
        }

        // No nupkg but an already-extracted copy exists locally: copy its
        // lib/ref/runtimes + .nuspec so restore works offline.
        if (nupkgPath == null)
        {
            foreach (var dir in new[] { candidate?.GlobalPackagesDir, candidate?.CacheDir, candidate?.ProjectDir })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(cacheDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!(Directory.Exists(Path.Combine(dir, "lib"))
                      || Directory.Exists(Path.Combine(dir, "ref"))
                      || Directory.Exists(Path.Combine(dir, "runtimes"))))
                    continue;
                CopyExtractedPackage(dir!, cacheDir, idLower);
                File.WriteAllText(marker, "extracted");
                return null;
            }
        }

        // Online download if not available locally.
        if (nupkgPath == null)
        {
            try
            {
                string url = $"{FlatContainer}/{idLower}/{version}/{idLower}.{version}.nupkg";
                byte[] bytes = await Http.GetByteArrayAsync(url);
                File.WriteAllBytes(canonicalNupkg, bytes);
                nupkgPath = canonicalNupkg;
            }
            catch (Exception ex)
            {
                // Maybe an extracted copy exists in one of the local caches.
                string? extracted = candidate?.GlobalPackagesDir ?? candidate?.CacheDir ?? candidate?.ProjectDir;
                if (extracted != null && Directory.Exists(extracted)
                    && (Directory.Exists(Path.Combine(extracted, "lib"))
                        || Directory.Exists(Path.Combine(extracted, "ref"))
                        || Directory.Exists(Path.Combine(extracted, "runtimes"))))
                {
                    CopyExtractedPackage(extracted, cacheDir, idLower);
                    File.WriteAllText(marker, "extracted");
                    return null;
                }
                errors.Add($"Failed to download NuGet package '{id} {version}': {ex.Message}");
                return null;
            }
        }

        // Copy the nupkg into our cache under the canonical name, then extract.
        if (!string.Equals(Path.GetFullPath(nupkgPath), Path.GetFullPath(canonicalNupkg), StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(canonicalNupkg))
                File.Copy(nupkgPath, canonicalNupkg, overwrite: true);
            nupkgPath = canonicalNupkg;
        }

        ExtractPackageFromNupkg(nupkgPath, idLower, cacheDir);
        File.WriteAllText(marker, "extracted");
        return nupkgPath;
    }

    private static void CopyExtractedPackage(string sourceDir, string destDir, string idLower)
    {
        Directory.CreateDirectory(destDir);
        foreach (var name in new[] { "lib", "ref", "runtimes" })
        {
            string src = Path.Combine(sourceDir, name);
            if (Directory.Exists(src)) CopyDirectory(src, Path.Combine(destDir, name));
        }
        string nuspec = Path.Combine(sourceDir, $"{idLower}.nuspec");
        if (File.Exists(nuspec))
            File.Copy(nuspec, Path.Combine(destDir, $"{idLower}.nuspec"), overwrite: true);
        else
        {
            try
            {
                string? anyNuspec = Directory.EnumerateFiles(sourceDir, "*.nuspec").FirstOrDefault();
                if (anyNuspec != null)
                    File.Copy(anyNuspec, Path.Combine(destDir, $"{idLower}.nuspec"), overwrite: true);
            }
            catch { }
        }
    }

    /// <summary>
    /// Extracts the best-TFM managed assemblies into <c>lib/</c> and copies
    /// any <c>runtimes/</c> (managed + native) trees and the .nuspec.
    /// </summary>
    private static void ExtractPackageFromNupkg(string nupkgPath, string idLower, string targetDir)
    {
        using var archive = ZipFile.OpenRead(nupkgPath);
        // .nuspec
        var nuspecEntry = archive.GetEntry($"{idLower}.nuspec")
            ?? archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspecEntry != null)
        {
            string nuspecDest = Path.Combine(targetDir, $"{idLower}.nuspec");
            nuspecEntry.ExtractToFile(nuspecDest, overwrite: true);
        }

        // lib/ (and ref/ fallback) managed assemblies.
        var libDlls = archive.Entries
            .Where(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                     && e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (libDlls.Count == 0)
        {
            libDlls = archive.Entries
                .Where(e => e.FullName.StartsWith("ref/", StringComparison.OrdinalIgnoreCase)
                         && e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (libDlls.Count > 0)
        {
            // Group files by TFM folder (lib/{tfm}/relative/file.dll).
            var groups = libDlls
                .Select(e =>
                {
                    // Some nupkgs contain empty path segments (e.g.
                    // "lib/net10.0//Foo.dll"); drop them so the relative path
                    // never starts with a separator (Rooted Path.Combine).
                    string[] parts = e.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    string tfm = parts.Length > 2 ? parts[1] : "";
                    string rel = parts.Length > 2 ? string.Join('/', parts.Skip(2)) : (parts.Length > 0 ? parts[^1] : "");
                    return (Entry: e, Tfm: tfm, Rel: rel);
                })
                .Where(x => x.Rel.Length > 0 && !x.Rel.Split('/').Any(s => s == ".."))
                .ToList();

            if (groups.Count > 0)
            {
                string bestTfm = groups
                    .Select(x => x.Tfm)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(TfmScore)
                    .First();
                string libDest = Path.Combine(targetDir, "lib");
                Directory.CreateDirectory(libDest);
                foreach (var g in groups.Where(g => g.Tfm.Equals(bestTfm, StringComparison.OrdinalIgnoreCase)))
                {
                    string destPath = Path.Combine(libDest, g.Rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    g.Entry.ExtractToFile(destPath, overwrite: true);
                }
            }
        }

        // runtimes/<rid>/native/... and runtimes/<rid>/lib/<tfm>/...
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory
            string destPath = Path.Combine(targetDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            string fullDest = Path.GetFullPath(destPath);
            string fullRoot = Path.GetFullPath(targetDir);
            if (!fullDest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            entry.ExtractToFile(fullDest, overwrite: true);
        }
    }

    // ── Local candidate discovery ──────────────────────────────

    private LocalCandidate? SelectLocalCandidate(string idLower, VersionSpec spec)
    {
        var candidates = GetLocalCandidates(idLower);
        if (candidates.Count == 0) return null;
        var selected = spec.Select(candidates.Select(c => (c.Version, c.Original)));
        if (selected == null) return null;
        string key = selected.Value.Original;
        return candidates.FirstOrDefault(c => string.Equals(c.Original, key, StringComparison.OrdinalIgnoreCase));
    }

    private List<LocalCandidate> GetLocalCandidates(string idLower)
    {
        var byVersion = new Dictionary<string, LocalCandidate>(StringComparer.OrdinalIgnoreCase);

        LocalCandidate? Add(string original)
        {
            var ver = NuGetVersion.TryParse(original);
            if (ver == null) return null;
            string key = ver.CanonicalKey;
            if (!byVersion.TryGetValue(key, out var c))
            {
                c = new LocalCandidate { Version = ver, Original = original };
                byVersion[key] = c;
            }
            return c;
        }

        // 1. Local feeds (flat or hierarchical folder feed).
        foreach (var feed in LocalFeeds)
        {
            // Flat layout: <id>.<version>.nupkg (our Purr feed uses this).
            string prefix = idLower + ".";
            foreach (var file in FeedNupkgFiles(feed))
            {
                string name = Path.GetFileName(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) continue;
                string versionPart = name[prefix.Length..^".nupkg".Length];
                var c = Add(versionPart);
                if (c != null && c.FeedNupkg == null) c.FeedNupkg = file;
            }
            // Hierarchical folder layout: <feed>/<id>/<version>/*.nupkg
            string idDir = Path.Combine(feed, idLower);
            if (Directory.Exists(idDir))
            {
                try
                {
                    foreach (var versionDir in Directory.EnumerateDirectories(idDir))
                    {
                        string verName = Path.GetFileName(versionDir);
                        var c = Add(verName);
                        if (c == null) continue;
                        var nupkg = Directory.EnumerateFiles(versionDir, "*.nupkg", SearchOption.TopDirectoryOnly).FirstOrDefault();
                        if (nupkg != null && c.FeedNupkg == null) c.FeedNupkg = nupkg;
                    }
                }
                catch { }
            }
        }

        // 2. Our global cache ~/.purr/nuget/<id>/<version>.
        AddExtractedDirCandidates(Path.Combine(GlobalCacheDir, idLower), idLower,
            (c, dir) => c.CacheDir ??= dir, Add);

        // 3. NuGet global packages folder ~/.nuget/packages/<id>/<version>.
        AddExtractedDirCandidates(Path.Combine(NuGetPackagesDir, idLower), idLower,
            (c, dir) => c.GlobalPackagesDir ??= dir, Add);

        // 4. The project's existing .purr/nuget/<id>/<version> (repair source).
        if (ProjectNuGetDir != null)
        {
            AddExtractedDirCandidates(Path.Combine(ProjectNuGetDir, idLower), idLower,
                (c, dir) => c.ProjectDir ??= dir, Add);
        }

        return byVersion.Values.ToList();
    }

    private delegate void CandidateSetter(LocalCandidate candidate, string dir);

    private static void AddExtractedDirCandidates(
        string idDir, string idLower, CandidateSetter setter,
        Func<string, LocalCandidate?> add)
    {
        if (!Directory.Exists(idDir)) return;
        try
        {
            foreach (var versionDir in Directory.EnumerateDirectories(idDir))
            {
                string verName = Path.GetFileName(versionDir);
                if (NuGetVersion.TryParse(verName) == null) continue;
                bool hasPayload = Directory.Exists(Path.Combine(versionDir, "lib"))
                                  || Directory.Exists(Path.Combine(versionDir, "ref"))
                                  || Directory.Exists(Path.Combine(versionDir, "runtimes"))
                                  || Directory.EnumerateFiles(versionDir, "*.nupkg").Any()
                                  || Directory.EnumerateFiles(versionDir, "*.nuspec").Any();
                if (!hasPayload) continue;
                var c = add(verName);
                if (c != null) setter(c, versionDir);
            }
        }
        catch { }
    }

    // ── Online version list ────────────────────────────────────

    private async Task<string?> SelectOnlineVersionAsync(string idLower, VersionSpec spec)
    {
        if (!_onlineVersions.TryGetValue(idLower, out var versions))
        {
            versions = new List<string>();
            try
            {
                string url = $"{FlatContainer}/{idLower}/index.json";
                string json = await Http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("versions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        string? v = el.GetString();
                        if (!string.IsNullOrWhiteSpace(v)) versions.Add(v!);
                    }
                }
            }
            catch
            {
                // Cache an empty list only for this resolver instance; a later
                // package with the same id won't retry the network.
            }
            _onlineVersions[idLower] = versions;
        }
        if (versions.Count == 0) return null;
        var parsed = new List<(NuGetVersion Ver, string Original)>();
        foreach (var v in versions)
        {
            var pv = NuGetVersion.TryParse(v);
            if (pv != null) parsed.Add((pv, v));
        }
        return spec.Select(parsed)?.Original;
    }

    // ── Nupkg / nuspec reading ─────────────────────────────────

    private static List<(string id, string version)> ReadDependenciesFromNupkg(string nupkgPath, string packageId)
    {
        try
        {
            using var archive = ZipFile.OpenRead(nupkgPath);
            var nuspecEntry = archive.GetEntry($"{packageId.ToLowerInvariant()}.nuspec")
                ?? archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
            if (nuspecEntry == null) return new();
            using var stream = nuspecEntry.Open();
            return ReadDependenciesFromNuspecStream(stream);
        }
        catch { return new(); }
    }

    private static List<(string id, string version)> ReadDependenciesFromNuspecFile(string nuspecPath)
    {
        try
        {
            using var stream = File.OpenRead(nuspecPath);
            return ReadDependenciesFromNuspecStream(stream);
        }
        catch { return new(); }
    }

    private static List<(string id, string version)> ReadDependenciesFromNuspecStream(Stream stream)
    {
        var result = new List<(string, string)>();
        var doc = XDocument.Load(stream);
        XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = doc.Descendants(ns + "dependencies").Elements(ns + "group").ToList();
        IEnumerable<XElement> dependencyElements;
        if (groups.Count > 0)
        {
            var bestGroup = groups
                .OrderByDescending(g => TfmScore(g.Attribute("targetFramework")?.Value ?? "any"))
                .First();
            dependencyElements = bestGroup.Elements(ns + "dependency");
        }
        else
        {
            dependencyElements = doc.Descendants(ns + "dependency");
        }

        foreach (var dep in dependencyElements)
        {
            string? depId = dep.Attribute("id")?.Value;
            string? depVersion = dep.Attribute("version")?.Value;
            if (string.IsNullOrWhiteSpace(depId) || string.IsNullOrWhiteSpace(depVersion)) continue;
            string? exclude = dep.Attribute("exclude")?.Value;
            if (!string.IsNullOrEmpty(exclude)
                && exclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(t => t.Equals("All", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (seen.Add(depId)) result.Add((depId!, depVersion!));
        }
        return result;
    }

    // ── TFM selection ──────────────────────────────────────────

    private static string NormalizeTfm(string tfm)
    {
        string t = tfm.Trim();
        if (t.Length == 0) return "any";
        // Long-form framework names from older nuspecs.
        // e.g. ".NETCoreApp,Version=v10.0" -> "net10.0"
        int comma = t.IndexOf(',');
        if (comma > 0)
        {
            string framework = t[..comma].Trim().TrimStart('.').ToLowerInvariant();
            string versionPart = t[(comma + 1)..].Trim();
            const string marker = "Version=v";
            int vi = versionPart.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (vi >= 0)
            {
                string ver = versionPart[(vi + marker.Length)..].Trim();
                if (framework == "netcoreapp")
                {
                    var v = ver.Split('.');
                    if (v.Length >= 1) return $"net{v[0]}.{v[1..].DefaultIfEmpty("0").Aggregate((a, b) => a + "." + b)}";
                    return "netcoreapp" + ver;
                }
                if (framework.StartsWith("netstandard")) return "netstandard" + ver;
                if (framework.StartsWith("netframework")) return "net" + ver.Replace(".", "");
            }
        }
        return t.ToLowerInvariant();
    }

    private static int TfmScore(string tfm)
    {
        if (string.IsNullOrEmpty(tfm)) return 0;
        string t = NormalizeTfm(tfm);
        if (t == "any") return 1;
        if (t.StartsWith("net", StringComparison.Ordinal)
            && t.Length > 3 && char.IsDigit(t[3])
            && t != "netstandard")
        {
            // net10.0, net9.0, net8.0, net5.0, ... and net48/net472 (no dot)
            string suffix = t[3..];
            if (suffix.Contains('.'))
            {
                if (double.TryParse(suffix, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double ver))
                    return 500 + (int)Math.Round(ver * 100);
            }
            else if (suffix.Length == 2 && int.TryParse(suffix, out int v2))
                return 300 + v2; // net48 etc.
        }
        if (t == "netstandard2.1") return 410;
        if (t == "netstandard2.0") return 400;
        if (t.StartsWith("netstandard", StringComparison.Ordinal)) return 390;
        if (t.StartsWith("netcoreapp", StringComparison.Ordinal)) return 310;
        if (t.StartsWith("net4", StringComparison.Ordinal)) return 380;
        return 10;
    }

    // ── Version parsing / range selection ──────────────────────

    private sealed class NuGetVersion : IComparable<NuGetVersion>
    {
        public int[] Parts { get; init; } = new int[4];
        public string Prerelease { get; private init; } = "";
        public string Original { get; private init; } = "";
        public bool IsPrerelease => Prerelease.Length > 0;

        /// <summary>Canonical identity ignoring build metadata and leading zeros.</summary>
        public string CanonicalKey =>
            $"{Parts[0]}.{Parts[1]}.{Parts[2]}.{Parts[3]}" + (IsPrerelease ? "-" + Prerelease.ToLowerInvariant() : "");

        /// <summary>Version text for prefix matching, omitting a zero 4th part.</summary>
        public string NormalizedText =>
            $"{Parts[0]}.{Parts[1]}.{Parts[2]}" +
            (Parts[3] != 0 ? "." + Parts[3] : "") +
            (IsPrerelease ? "-" + Prerelease.ToLowerInvariant() : "");

        public static NuGetVersion? TryParse(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s[..plus];
            if (s.Length == 0) return null;

            string core = s;
            string pre = "";
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                core = s[..dash];
                pre = s[(dash + 1)..];
                if (pre.Length == 0) return null;
            }
            if (core.Length == 0) return null;
            var coreParts = core.Split('.');
            if (coreParts.Length == 0 || coreParts.Length > 4) return null;
            var parts = new int[4];
            for (int i = 0; i < coreParts.Length; i++)
            {
                if (!int.TryParse(coreParts[i], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int v) || v < 0)
                    return null;
                parts[i] = v;
            }
            return new NuGetVersion { Parts = parts, Prerelease = pre, Original = raw.Trim() };
        }

        public int CompareTo(NuGetVersion? other)
        {
            if (other == null) return 1;
            for (int i = 0; i < 4; i++)
            {
                int c = Parts[i].CompareTo(other.Parts[i]);
                if (c != 0) return c;
            }
            if (IsPrerelease && !other.IsPrerelease) return -1;
            if (!IsPrerelease && other.IsPrerelease) return 1;
            if (!IsPrerelease) return 0;

            var a = Prerelease.Split('.');
            var b = other.Prerelease.Split('.');
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                bool an = long.TryParse(a[i], out long av);
                bool bn = long.TryParse(b[i], out long bv);
                int c;
                if (an && bn) c = av.CompareTo(bv);
                else if (an) c = -1; // numeric identifiers sort lower than alphanumeric
                else if (bn) c = 1;
                else c = string.CompareOrdinal(a[i].ToLowerInvariant(), b[i].ToLowerInvariant());
                if (c != 0) return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }

    private sealed class VersionSpec
    {
        public bool Any;
        public bool AnyIncludePrerelease;
        public bool Floating;
        public string FloatingPrefix = "";
        public bool HasLower;
        public bool HasUpper;
        public NuGetVersion? Lower;
        public NuGetVersion? Upper;
        public bool LowerInclusive = true;
        public bool UpperInclusive = true;
        public NuGetVersion? Plain;
        public bool HasFloatingPrereleaseDash;
        public bool AllowPrerelease;

        public static VersionSpec? Parse(string? raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) s = "*";

            if (s == "*" || s == "*-*")
            {
                return new VersionSpec { Any = true, AnyIncludePrerelease = s == "*-*", AllowPrerelease = true };
            }

            if (s.StartsWith('[') || s.StartsWith('('))
            {
                var spec = new VersionSpec();
                char first = s[0];
                char last = s[^1];
                if ((first != '[' && first != '(') || (last != ']' && last != ')'))
                    return null;
                string inner = s[1..^1].Trim();
                if (inner.Length == 0) return null;
                int comma = inner.IndexOf(',');
                if (comma < 0)
                {
                    var only = NuGetVersion.TryParse(inner);
                    if (only == null) return null;
                    spec.HasLower = spec.HasUpper = true;
                    spec.Lower = spec.Upper = only;
                    spec.LowerInclusive = first == '[';
                    spec.UpperInclusive = last == ']';
                    spec.AllowPrerelease = only.IsPrerelease;
                    return spec;
                }
                string lo = inner[..comma].Trim();
                string hi = inner[(comma + 1)..].Trim();
                if (lo.Length > 0)
                {
                    var lv = NuGetVersion.TryParse(lo);
                    if (lv == null) return null;
                    spec.HasLower = true;
                    spec.Lower = lv;
                    spec.LowerInclusive = first == '[';
                }
                if (hi.Length > 0)
                {
                    var hv = NuGetVersion.TryParse(hi);
                    if (hv == null) return null;
                    spec.HasUpper = true;
                    spec.Upper = hv;
                    spec.UpperInclusive = last == ']';
                }
                spec.AllowPrerelease = (spec.Lower?.IsPrerelease ?? false) || (spec.Upper?.IsPrerelease ?? false);
                return spec;
            }

            if (s.Contains('*'))
            {
                string prefix = s[..s.IndexOf('*')];
                bool preDash = prefix.EndsWith("-", StringComparison.Ordinal);
                return new VersionSpec
                {
                    Floating = true,
                    FloatingPrefix = prefix.ToLowerInvariant(),
                    HasFloatingPrereleaseDash = preDash,
                    AllowPrerelease = preDash || s.Contains('-', StringComparison.Ordinal),
                };
            }

            var plain = NuGetVersion.TryParse(s);
            if (plain == null) return null;
            return new VersionSpec
            {
                Plain = plain,
                HasLower = true,
                Lower = plain,
                LowerInclusive = true,
                AllowPrerelease = plain.IsPrerelease,
            };
        }

        public bool Allows(NuGetVersion v)
        {
            if (Any) return true;
            if (Floating)
            {
                string candidate = v.NormalizedText;
                // NormalizedText and FloatingPrefix are both lower-case.
                if (!candidate.StartsWith(FloatingPrefix, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (HasFloatingPrereleaseDash && !v.IsPrerelease) return false;
                if (!AllowPrerelease && v.IsPrerelease) return false;
                return true;
            }
            if (!AllowPrerelease && v.IsPrerelease) return false;
            if (HasLower && Lower != null)
            {
                int c = v.CompareTo(Lower);
                if (c < 0 || (c == 0 && !LowerInclusive)) return false;
            }
            if (HasUpper && Upper != null)
            {
                int c = v.CompareTo(Upper);
                if (c > 0 || (c == 0 && !UpperInclusive)) return false;
            }
            return true;
        }

        public (NuGetVersion Ver, string Original)? Select(IEnumerable<(NuGetVersion Ver, string Original)> candidates)
        {
            var matching = new List<(NuGetVersion Ver, string Original)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
            {
                if (!Allows(c.Ver)) continue;
                if (!seen.Add(c.Ver.CanonicalKey)) continue;
                matching.Add(c);
            }
            if (matching.Count == 0) return null;
            matching.Sort((a, b) => a.Ver.CompareTo(b.Ver));

            if (Any)
            {
                // "*" prefers the newest stable; only falls back to prerelease
                // when no stable version exists.
                if (!AnyIncludePrerelease)
                {
                    var stable = matching.Where(m => !m.Ver.IsPrerelease).ToList();
                    if (stable.Count > 0) return stable[^1];
                }
                return matching[^1];
            }
            if (Floating)
            {
                return matching[^1];
            }
            if (Plain != null)
            {
                // Exact spelling/normalized version wins; otherwise NuGet's
                // plain-version minimum semantics pick the lowest newer build.
                foreach (var m in matching)
                {
                    if (m.Ver.CompareTo(Plain) == 0 && m.Ver.IsPrerelease == Plain.IsPrerelease)
                        return m;
                }
                return matching[0];
            }
            // Bracket ranges select the lowest applicable version (NuGet).
            return matching[0];
        }
    }

    // ── Assembly preloading / helpers ──────────────────────────

    /// <summary>
    /// Pre-loads managed DLLs from a directory into the current AppDomain.
    /// This makes types available for <c>&lt;ClrImport&gt;</c> resolution
    /// without needing explicit <c>Path:</c> references.
    /// </summary>
    public static void PreloadAssemblies(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var dll in Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, dll).Replace('\\', '/');
            if (rel.Split('/').Any(p => p.Equals("native", StringComparison.OrdinalIgnoreCase)))
                continue;
            try { System.Reflection.Assembly.LoadFrom(dll); }
            catch { /* skip unresolvable/native assemblies */ }
        }
    }

    /// <summary>Returns all DLL paths recursively under <paramref name="dir"/>.</summary>
    public static List<string> GetAllAssemblyPaths(string dir)
    {
        if (!Directory.Exists(dir)) return new();
        return Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).ToList();
    }

    private static void CopyPackageToProject(string source, string dest, string idLower)
    {
        Directory.CreateDirectory(dest);
        foreach (var name in new[] { "lib", "ref" })
        {
            string srcDir = Path.Combine(source, name);
            if (Directory.Exists(srcDir)) CopyDirectory(srcDir, Path.Combine(dest, name));
        }
        string nuspec = Path.Combine(source, $"{idLower}.nuspec");
        if (File.Exists(nuspec))
            File.Copy(nuspec, Path.Combine(dest, $"{idLower}.nuspec"), true);
        string marker = Path.Combine(source, ".extracted");
        if (File.Exists(marker))
            File.Copy(marker, Path.Combine(dest, ".extracted"), true);
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }
}
