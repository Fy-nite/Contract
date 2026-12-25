using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Contract.Compiler;
using Contract.LanguageServer;
using Contract.Runtime;
using ObjectRT.Runtime;

namespace Contract.Cli
{
    class Program
    {
        static async Task<int> Main(string[] args)
        {
            if (args.Length == 0)
            {
                Help();
                return 1;
            }

            if (args.Length == 1 && args[0] == "--test")
            {
                TestRunner.RunTests();
                return 0;
            }

            if (args.Length > 0 && args[0] == "lsp")
            {
                // Host the language server over stdio: ccl lsp [--trace]
                return await ServerMain.RunLsp(args.Contains("--trace", StringComparer.OrdinalIgnoreCase));
            }

            if (args.Length > 0 && args[0] == "new")
            {
                // Scaffold a project: ccl new [name] [--type exe|lib] [--namespace ns]
                return NewProject(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "build")
            {
                // Build the project in the current directory: ccl build [--run] [--output path]
                return BuildProject(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "check")
            {
                // Typecheck only: ccl check [path] [--diagnostics text|json]
                return CheckProject(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "fmt")
            {
                // Format source files: ccl fmt [files...] [--check] [--tabs] [--tab-size N]
                return FormatFiles(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "doc")
            {
                // Generate API documentation: ccl doc [--format html|md] [--output dir] [--title title]
                return GenerateDocs(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "install")
            {
                return InstallPackage(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "pack")
            {
                return PackPackage(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "bindgen")
            {
                return BindgenCommand(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "remove")
            {
                return RemovePackage(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "search")
            {
                return SearchPackages(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "list")
            {
                return ListPackages(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "restore")
            {
                return RestoreNuGet(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "project")
            {
                return ProjectCommand(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "debug")
            {
                return DebugProject(args.Skip(1).ToArray());
            }

            if (args.Length > 0 && args[0] == "template")
            {
                // ccl template [install|list] [options]
                var subArgs = args.Skip(1).ToArray();
                if (subArgs.Length == 0 || (subArgs[0] is not ("install" or "list") && subArgs[0] is not "-h" and not "--help"))
                {
                    TemplateHelp();
                    return 0;
                }
                if (subArgs[0] == "install") return TemplateInstall(subArgs.Skip(1).ToArray());
                if (subArgs[0] == "list") return TemplateList(subArgs.Skip(1).ToArray());
                Error($"Unknown template subcommand: {subArgs[0]}");
                return 1;
            }

            var compileOnly = false;
            var debug = false;
            var verbose = false;
            var bundle = false;
            var singleFile = false;
            var jit = false;
            string? outPath = null;
            string? format = null;
            string? methodCall = null;
            string? bindAssembly = null;
            var linkAssemblies = new System.Collections.Generic.List<string>();
            string? hostTypeName = null;
            string? emitDir = null;
            string? cacheDir = null;
            var emitCallgraph = false;
            var listImports = false;
            var rids = new System.Collections.Generic.List<string>();
            var files = new System.Collections.Generic.List<string>();
            var generateSources = false;
            string? generatedSourcesDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-h" or "--help": Help(); return 0;
                    case "--version":
                        var version = typeof(Program).Assembly.GetName().Version;
                        Console.WriteLine($"Contract Compiler {(version != null ? version.ToString(3) : "unknown")} (ccl)");
                        return 0;
                    case "-c" or "--compile": compileOnly = true; break;
                    case "-b" or "--bundle": bundle = true; break;
                    case "-d" or "--debug": debug = true; break;
                    case "-v" or "--verbose": verbose = true; break;
                    case "--single-file": singleFile = true; break;
                    case "--host":
                        if (++i >= args.Length) { Error("--host requires a type full name (e.g. Contract.Runtime.ContractRuntime)"); return 1; }
                        hostTypeName = args[i]; break;
                    case "--rid":
                        if (++i >= args.Length) { Error("--rid requires a value (comma-separated)"); return 1; }
                        rids.AddRange(args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    case "-o" or "--output":
                        if (++i >= args.Length) { Error("--output requires a path"); return 1; }
                        outPath = args[i]; break;
                    case "-f" or "--format":
                        if (++i >= args.Length) { Error("--format requires oil|orbt"); return 1; }
                        format = args[i].ToLowerInvariant();
                        if (format is not ("oil" or "orbt")) { Error($"Unknown format '{format}' (expected oil|orbt)"); return 1; }
                        break;
                    case "-m" or "--method":
                        if (++i >= args.Length) { Error("--method requires a name"); return 1; }
                        methodCall = args[i]; break;
                    case "--bind":
                        if (++i >= args.Length) { Error("--bind requires an assembly path"); return 1; }
                        bindAssembly = args[i]; break;
                    case "--link":
                        if (++i >= args.Length) { Error("--link requires an assembly name or path"); return 1; }
                        linkAssemblies.Add(args[i]); break;
                    case "--jit": jit = true; break;
                    case "--emit":
                        if (++i >= args.Length) { Error("--emit requires a directory path"); return 1; }
                        emitDir = args[i]; break;
                    case "--cache":
                        if (++i >= args.Length) { Error("--cache requires a directory path"); return 1; }
                        cacheDir = args[i]; break;
                    case "--emit-callgraph": emitCallgraph = true; break;
                    case "--list-imports": listImports = true; break;
                    case "--generate-sources": generateSources = true; break;
                    case "--diagnostics":
                        if (++i >= args.Length) { Error("--diagnostics requires text|json"); return 1; }
                        var diagFormat = args[i].ToLowerInvariant();
                        if (diagFormat is not ("text" or "json")) { Error("--diagnostics must be text or json"); return 1; }
                        Contract.Compiler.Diagnostics.DiagnosticBag.ConsoleFormat = diagFormat;
                        break;
                    case "run":
                        break; // subcommand marker; the remaining positional is the file
                    case "bundle":
                        bundle = true;
                        break; // subcommand marker; the remaining positional is the file
                    default:
                        if (args[i].StartsWith("--generate-sources="))
                        {
                            generateSources = true;
                            generatedSourcesDir = args[i].Substring("--generate-sources=".Length);
                            if (string.IsNullOrWhiteSpace(generatedSourcesDir)) { Error("--generate-sources=<dir> requires a directory"); return 1; }
                            break;
                        }
                        if (args[i].StartsWith('-'))
                        {
                            string? suggestion = SuggestOption(args[i], new[] { "--help", "--version", "--compile", "--bundle", "--debug", "--verbose", "--single-file", "--host", "--rid", "--output", "--format", "--method", "--bind", "--link", "--jit", "--emit", "--cache", "--emit-callgraph", "--list-imports", "--diagnostics", "--generate-sources" });
                            Error($"Unknown option: {args[i]}" + (suggestion != null ? $" (did you mean '{suggestion}'?)" : ""));
                            return 1;
                        }
                        files.Add(args[i]); break;
                }
            }

            if (files.Count == 0) { Error("No input file."); Help(); return 1; }
            var filePath = files[0];

            try
            {
                var rt = new ContractRuntime();

                // Propagate source directory for assembly imports
                var sourceDir = Path.GetDirectoryName(Path.GetFullPath(filePath));
                rt.SourceDir = sourceDir;

                // Pre-load NuGet assemblies for <ClrImport> resolution
                PreloadNuGetAssemblies(sourceDir);

                // Discover installed .coi packages: register their namespace →
                // module maps (so `import PkgNs;` resolves) and load their binding
                // assemblies so [ClassBinding] types are visible without --bind.
                string? projectRoot = FindProjectRoot(sourceDir);
                var packageBindAssemblies = new List<System.Reflection.Assembly>();
                if (projectRoot != null)
                {
                    RegisterPackageImports(projectRoot);
                    packageBindAssemblies = LoadPackageBindingAssemblies(projectRoot);
                    foreach (var pba in packageBindAssemblies)
                        rt.RegisterBindingAssembly(pba);
                }

                // JIT / emit / cache options
                if (jit) rt.Inner.Mode = JitMode.Reflection;
                if (emitDir != null) { ObjectRT.Runtime.Runtime.EmitDir = emitDir; Directory.CreateDirectory(emitDir); }
                if (cacheDir != null) { ObjectRT.Runtime.Runtime.CacheDir = cacheDir; Directory.CreateDirectory(cacheDir); }
                var callCounts = emitCallgraph ? new System.Collections.Concurrent.ConcurrentDictionary<string, long>() : null;
                if (callCounts != null) rt.Inner.CallCounts = callCounts;
                System.Reflection.Assembly? bindingAsm = null;
                if (bindAssembly != null)
                {
                    if (!File.Exists(bindAssembly)) { Error($"Binding assembly not found: {bindAssembly}"); return 1; }
                    bindingAsm = System.Reflection.Assembly.LoadFrom(bindAssembly);
                    rt.RegisterBindingAssembly(bindingAsm);
                    if (verbose) Console.Error.WriteLine($"; Loaded bindings from {bindAssembly}");
                }

                // Combined set of assemblies the compiler can validate against:
                // explicit --bind plus auto-discovered package bindings.
                var bindAssembliesForCompiler = new List<System.Reflection.Assembly>(packageBindAssemblies);
                if (bindingAsm != null) bindAssembliesForCompiler.Add(bindingAsm);

                // ── --link: reference real .NET assemblies directly ──────
                // Every public type becomes callable from Contract by its CLR
                // name (System.Math.Abs, V12.Core.Element, ...). Register the
                // same assemblies with the runtime so call sites dispatch.
                var clonedLinked = new List<System.Reflection.Assembly>();
                foreach (var linkSpec in linkAssemblies)
                {
                    var linkedAsm = Contract.Compiler.ClrReferenceLoader.ResolveAssembly(linkSpec, sourceDir);
                    if (linkedAsm == null)
                    {
                        Error($"Linked assembly not found: {linkSpec}");
                        return 1;
                    }
                    rt.RegisterLinkedAssembly(linkedAsm);
                    clonedLinked.Add(linkedAsm);
                    if (verbose) Console.Error.WriteLine($"; Linked assembly {linkedAsm.GetName().Name}");
                }

                // ── --list-imports: enumerate available CLR types ─────
                if (listImports)
                {
                    Console.WriteLine($"CLR types available for <ClrImport> (source: {sourceDir}):");
                    Console.WriteLine();
                    // 1. BCL types already loaded in the process
                    var bclTypes = AppDomain.CurrentDomain.GetAssemblies()
                        .Where(a => !a.IsDynamic)
                        .SelectMany(a => { try { return a.GetTypes(); } catch { return Array.Empty<Type>(); } })
                        .Where(t => t.IsPublic && t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Length > 0)
                        .OrderBy(t => t.FullName)
                        .ToList();
                    foreach (var t in bclTypes)
                    {
                        var methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                            .Select(m => m.Name).Distinct().OrderBy(n => n);
                        Console.WriteLine($"  {t.FullName,-50} [{string.Join(", ", methods)}]");
                    }
                    // 2. Project-local DLLs in source directory
                    if (!string.IsNullOrEmpty(sourceDir) && Directory.Exists(sourceDir))
                    {
                        foreach (var dll in Directory.GetFiles(sourceDir, "*.dll"))
                        {
                            try
                            {
                                var asm = System.Reflection.Assembly.LoadFrom(dll);
                                var types = asm.GetTypes()
                                    .Where(t => t.IsPublic && t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Length > 0)
                                    .OrderBy(t => t.FullName)
                                    .ToList();
                                if (types.Count > 0)
                                {
                                    Console.WriteLine();
                                    Console.WriteLine($"  --- {Path.GetFileName(dll)} ---");
                                    foreach (var t in types)
                                    {
                                        var methods = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                                            .Select(m => m.Name).Distinct().OrderBy(n => n);
                                        Console.WriteLine($"  {t.FullName,-50} [{string.Join(", ", methods)}]");
                                    }
                                }
                            }
                            catch { /* skip unresolvable assemblies */ }
                        }
                    }
                    return 0;
                }

                var ext = Path.GetExtension(filePath).ToLowerInvariant();

                // ── Bundle: wrap in a standalone executable ──────────────
                if (bundle)
                {
                    Type hostType = ResolveHostType(hostTypeName) ?? typeof(ContractRuntime);

                    // Compile to .orbt bytes: use the module as-is for
                    // precompiled input, or compile the .ct source first.
                    byte[] orbtBytes;
                    if (ext is ".orbt" or ".oil" or ".oir")
                    {
                        orbtBytes = new ObjektRT.Core.Serialization.ORBTWriter()
                            .WriteModule(rt.LoadModuleFileAuto(filePath));
                    }
                    else
                    {
                        var compiled = ContractCompiler.CompileFileToBinary(filePath, out var bundleDiags,
                            bindAssembliesForCompiler, clonedLinked);
                        if (compiled == null)
                        {
                            bundleDiags.ReportToConsole();
                            return 1;
                        }
                        bundleDiags.ReportWarningsToConsole();
                        orbtBytes = compiled;
                    }

                    // Metadata-driven validation: every module the program
                    // imports must be provided by the stdlib or a --bind
                    // assembly, or the bundle would fail at runtime.
                    var module = ObjektRT.Core.Serialization.OrbtFileReader.ReadBytes(orbtBytes);
                    var required = BundleDriver.RequiredBindingModules(module);
                    if (verbose)
                        Console.Error.WriteLine($"; module imports: {string.Join(", ", required)}");
                    var missing = required
                        .Where(name => !StdlibModuleNames.Contains(name))
                        .ToList();
                    if (missing.Count > 0 && bindAssembly == null)
                    {
                        Error($"module imports binding module(s) [{string.Join(", ", missing)}] — pass --bind <assembly> providing them");
                        return 1;
                    }

                    // Collect NuGet DLLs to include in the bundle
                    var bundleBindPaths = new List<string>();
                    if (bindAssembly != null) bundleBindPaths.Add(bindAssembly);
                    if (projectRoot != null)
                        bundleBindPaths.AddRange(CoiSupport.InstalledBindingAssemblies(projectRoot));
                    string? bundleNuGetDir = sourceDir != null
                        ? Path.Combine(sourceDir, ".purr", "nuget")
                        : null;
                    if (bundleNuGetDir != null && Directory.Exists(bundleNuGetDir))
                        bundleBindPaths.AddRange(NuGetResolver.GetAllAssemblyPaths(bundleNuGetDir));

                    var spec = new BundleSpec
                    {
                        HostType = hostType,
                        BindingAssemblyPaths = bundleBindPaths.ToArray(),
                        Rids = rids,
                        SingleFile = singleFile,
                    };
                    return BundleDriver.Bundle("ccl", filePath, orbtBytes, outPath, spec, verbose);
                }

                // ── Run precompiled modules (.orbt / .oil / .oir) ─────────
                if (ext is ".orbt" or ".oil" or ".oir")
                {
                    if (verbose) Console.Error.WriteLine($"; Running {filePath}");
                    var module = rt.LoadModuleFileAuto(filePath);
                    if (methodCall != null)
                    {
                        rt.PrepareModule(module);
                        rt.LoadModule(module);
                        var result = rt.CallMethod<object?>(methodCall);
                        PrintResult(result);
                    }
                    else
                    {
                        rt.RunModule(module, files.Skip(1).ToArray());
                    }
                    if (callCounts != null) EmitCallgraph(callCounts);
                    return 0;
                }

                // ── Compile .ct source ────────────────────────────────────
                if (verbose) Console.Error.WriteLine($"; Compiling {filePath}");
                var ir = ContractCompiler.CompileFileWithSources(filePath, out var diagnostics, out var expandedSources,
                    bindAssembliesForCompiler, linkedAssemblies: clonedLinked);
                if (ir == null)
                {
                    diagnostics.ReportToConsole();
                    return 1;
                }
                diagnostics.ReportWarningsToConsole();
                if (generateSources)
                {
                    WriteGeneratedSources(expandedSources, sourceDir,
                        generatedSourcesDir);
                }
                if (debug)
                {
                    Console.WriteLine(ir);
                }

                // Compile only → write .oil / .orbt (format from -f or -o extension; default orbt).
                if (compileOnly || outPath != null)
                {
                    var (outFile, outFormat) = ResolveOutput(filePath, outPath, format);
                    if (outFormat == "oil")
                    {
                        File.WriteAllText(outFile, ir);
                    }
                    else
                    {
                        var module = rt.LoadTextModule(ir);
                        var bytes = new ObjektRT.Core.Serialization.ORBTWriter().WriteModule(module);
                        File.WriteAllBytes(outFile, bytes);
                    }
                    Console.WriteLine(outFile);
                    return 0;
                }

                // ── One-shot: compile then run ───────────────────────────
                if (verbose) Console.Error.WriteLine($"; Running compiled module");
                var runModule = rt.LoadTextModule(ir);
                if (methodCall != null)
                {
                    rt.PrepareModule(runModule);
                    rt.LoadModule(runModule);
                    var result = rt.CallMethod<object?>(methodCall);
                    PrintResult(result);
                }
                else
                {
                    rt.RunModule(runModule, files.Skip(1).ToArray());
                }
                if (callCounts != null) EmitCallgraph(callCounts);
                return 0;
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return 1;
            }
        }

        /// <summary>Picks the output path and format. Format: -f flag, else the -o extension (.oil = text), else default .orbt.</summary>
        static (string Path, string Format) ResolveOutput(string inputPath, string? outPath, string? format)
        {
            var outFile = outPath ?? Path.ChangeExtension(inputPath, format == "oil" ? ".oil" : ".orbt");
            if (!outFile.EndsWith(".oil", StringComparison.OrdinalIgnoreCase)
                && !outFile.EndsWith(".orbt", StringComparison.OrdinalIgnoreCase))
            {
                outFile += format == "oil" ? ".oil" : ".orbt";
            }
            var outFormat = format ?? (outFile.EndsWith(".oil", StringComparison.OrdinalIgnoreCase) ? "oil" : "orbt");
            return (outFile, outFormat);
        }

        static void PrintResult(object? result)
        {
            Console.WriteLine(result switch
            {
                null => "null",
                int i => i.ToString(),
                bool b => b ? "True" : "False",
                _ => result.ToString()
            });
        }

        static void Error(string msg) => Console.Error.WriteLine($"Error: {msg}");

        static int ErrorReturn(string msg) { Error(msg); return 1; }

        /// <summary>Module names provided by the Contract standard library —
        /// the bundle-time counterpart of <c>ContractRuntime.RegisterDefaultBindings()</c>.</summary>
        static readonly System.Collections.Generic.HashSet<string> StdlibModuleNames = new(StringComparer.Ordinal)
        {
            "IO", "String", "Math", "Convert", "Random", "List_n", "Dict_n", "Array",
            "File", "Environment", "GC", "Debug", "Time", "Thread", "Reflect", "Compile",
        };

        /// <summary>Resolves a host runtime type name across loaded assemblies
        /// (including ones loaded via <c>--bind</c>), or null when not found.</summary>
        static Type? ResolveHostType(string? name)
        {
            if (name == null) return null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, throwOnError: false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>Restores NuGet packages: `ccl restore [project-root]`.</summary>
        static int RestoreNuGet(string[] args)
        {
            string projectRoot = args.Length > 0
                ? Path.GetFullPath(args[0])
                : Directory.GetCurrentDirectory();

            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(projectRoot); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            if (project?.NuGetDependencies == null || project.NuGetDependencies.Count == 0)
            {
                Console.WriteLine("No NuGet dependencies in this project.");
                Console.WriteLine("Add them to contract.ctproj:\n");
                Console.WriteLine("  \"NuGetDependencies\": [");
                Console.WriteLine("    { \"Name\": \"Newtonsoft.Json\", \"Version\": \"13.0.3\" }");
                Console.WriteLine("  ]");
                return 0;
            }

            Console.WriteLine($"Restoring {project.NuGetDependencies.Count} NuGet package(s)...");
            var resolver = new NuGetResolver(project.RootPath ?? projectRoot);
            var result = resolver.RestoreAllAsync(project.NuGetDependencies).GetAwaiter().GetResult();
            if (!result.Success)
            {
                foreach (var error in result.Errors) Error(error);
                return 1;
            }
            Console.WriteLine($"Done — {result.RestoredCount} package(s) restored.");
            return 0;
        }

        /// <summary>
        /// Restores a project's NuGet dependencies when its lock is missing,
        /// stale, or any restored package/assembly has disappeared. Returns
        /// false (after reporting the restore errors) when restore failed.
        /// </summary>
        static bool EnsureNuGetRestored(Contract.Compiler.ContractProject project, bool announce = true)
        {
            if (project.NuGetDependencies == null || project.NuGetDependencies.Count == 0) return true;
            if (string.IsNullOrEmpty(project.RootPath)) return true;
            if (!NuGetResolver.NeedsRestore(project)) return true;

            if (announce) Console.WriteLine("Restoring NuGet packages...");
            var resolver = new NuGetResolver(project.RootPath);
            var result = resolver.RestoreAllAsync(project.NuGetDependencies).GetAwaiter().GetResult();
            if (!result.Success)
            {
                foreach (var error in result.Errors) Error(error);
                return false;
            }
            if (announce) Console.WriteLine();
            return true;
        }

        /// <summary>EnsureNuGetRestored for a project and its solution sub-projects.</summary>
        static bool EnsureNuGetRestoredTree(Contract.Compiler.ContractProject project, HashSet<string>? visited = null)
        {
            visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string key = project.SettingsPath ?? project.RootPath ?? project.Name;
            if (!visited.Add(key)) return true;
            if (!EnsureNuGetRestored(project)) return false;

            if (project.Projects != null && project.Projects.Count > 0 && project.RootPath != null)
            {
                foreach (var rel in project.Projects)
                {
                    string subPath = Path.Combine(project.RootPath, rel.Replace('/', Path.DirectorySeparatorChar));
                    Contract.Compiler.ContractProject? sub = null;
                    try { sub = Contract.Compiler.ContractProject.Load(subPath); }
                    catch (FormatException ex) { Error(ex.Message); return false; }
                    if (sub == null)
                    {
                        Error($"Sub-project not found: {rel}");
                        return false;
                    }
                    if (!EnsureNuGetRestoredTree(sub, visited)) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Pre-loads NuGet assemblies from both the project-local
        /// <c>.purr/nuget/</c> directory and the global cache
        /// <c>~/.purr/nuget/</c> into the current AppDomain. This makes
        /// types available for <c>&lt;ClrImport&gt;</c> resolution without
        /// needing explicit <c>Path:</c> arguments.
        /// </summary>
        static void PreloadNuGetAssemblies(string? projectRoot)
        {
            // Project-local
            if (projectRoot != null)
            {
                string localNuGet = Path.Combine(projectRoot, ".purr", "nuget");
                NuGetResolver.PreloadAssemblies(localNuGet);
            }
            // Global cache (deduplicates via AppDomain — already-loaded
            // assemblies are skipped by LoadFrom)
            NuGetResolver.PreloadAssemblies(NuGetResolver.GlobalCacheDirStatic);
        }

        /// <summary>Dumps a sorted call-frequency table to stderr.</summary>
        static void EmitCallgraph(System.Collections.Concurrent.ConcurrentDictionary<string, long> counts)
        {
            var total = counts.Values.Sum();
            var sorted = counts.OrderByDescending(kv => kv.Value);
            Console.Error.WriteLine();
            Console.Error.WriteLine("; ── Call Graph (" + total + " total entries) ──────────");
            foreach (var kv in sorted)
            {
                var pct = total > 0 ? (kv.Value * 100.0 / total) : 0;
                Console.Error.WriteLine($"; {kv.Value,8}  ({pct,5:F1}%)  {kv.Key}");
            }
            Console.Error.WriteLine("; ───────────────────────────────────────────────");
        }

        static void Help()
        {
            Console.WriteLine("""
Contract CLI — compile and run Contract programs.

Usage:
  contract <file.ct> [options]          Compile and run in one go
  contract -c <file.ct> [-o out]        Compile only (default output .orbt)
  contract run <file.orbt|oil|oir>      Run a precompiled module
  contract bundle <file> [options]      Compile and wrap in a standalone executable
  contract new [name] [options]         Scaffold a project (creates contract.ctproj + src/)
  contract build [options]              Build the project in the current directory
  contract check [path] [options]       Typecheck without emitting
  contract fmt [files...] [options]     Format .ct source files
  contract lsp [--trace]                Run the language server (LSP over stdio)
  contract debug [file.ct]              Run the debug adapter (DAP over stdio)
  contract --test                       Run the compiler test suite

Options:
  -o, --output <path>    Output path; extension drives format (.oil = text, .orbt = binary)
  -f, --format <fmt>     Force output format: oil | orbt (default orbt)
  -c, --compile          Compile only, do not run
  -b, --bundle           Bundle into a standalone executable
  -m, --method <name>    Call a specific method (e.g. "Program.Main")
  -v, --verbose          Show pipeline stages
  -d, --debug            Print the generated IR
      --bind <assembly>  Load custom host bindings from a .dll (see Contract.Runtime)
      --link <assembly>  Reference a real .NET assembly directly (assembly-link):
                         every public type becomes callable by its CLR name, no
                         [ClassBinding] wrapper. Repeatable. Name or path.
      --host <type>      Runtime host type full name (default Contract.Runtime.ContractRuntime);
                         must be public, new-able, and implement IHostedRuntime
      --jit              Use the reflection JIT backend (Roslyn C# emit, not the interpreter)
      --emit <dir>       Write JIT-generated C# source to <dir> (requires --jit)
      --cache <dir>      Cache JIT-compiled DLLs to <dir> (requires --jit)
      --emit-callgraph   Print per-method call frequency after execution
      --diagnostics <fmt>  Diagnostic format: text (default) | json (stderr)
      --generate-sources[=<dir>]  Write expanded source after compile-time attribute hooks
      --rid <list>       RIDs for self-contained publish, comma-separated (e.g. win-x64,linux-x64)
      --single-file      With --rid, publish as a single-file executable
      --version          Print the compiler version
  -h, --help             Show this message

Project commands:
  contract new myapp [--type exe|lib] [--namespace com.example] [--template <path|name>]
                       Create myapp/ from a template directory or named template
  contract build [--run] [--static] [--diagnostics text|json] [--output path] [--generate-sources[=<dir>]]
                          Read ./contract.ctproj, compile the main file
                          (always emits a .orbt binary module)
                         --static resolves imports at build time
  contract check [path] [--diagnostics text|json]
                          Typecheck a project or .ct file without emitting output
  contract fmt [files...] [--check] [--tabs] [--tab-size N]
                          Format .ct files (or a project's Sources) in place
  contract restore            Restore NuGet packages for this project
  contract doc [--format html|md]  Generate API docs from /// comments
  contract install <pkg[@ver]>    Install a package from the Purr registry
  contract remove <pkg>           Remove an installed package
  contract search <query>         Search the Purr registry
  contract list                   List installed packages
  contract template <install|list>  Install/list project templates (stored in ~/.purr/templates/)
  contract bindgen <assembly.dll> [asm2...] Generate Contract binding facades from
                                  .NET assemblies (one .ct per namespace; -o outDir,
                                  --coi name.coi, --bind dll)
  contract debug [file.ct]        Launch DAP debug server for VSCode

Examples:
  contract hello.ct                      Compile + run
  contract hello.ct a b c                Compile + run, passing a b c to Main(string[] args)
  contract -c hello.ct -o hello.orbt     Compile to binary (default)
  contract -c hello.ct -f oil            Compile to .oil text
  contract run hello.orbt                Run precompiled binary
  contract run hello.oir                 Run precompiled text
  contract -m Program.Main app.ct        Compile + call a specific method
  contract bundle app.ct                 Bundle (framework-dependent .exe, needs .NET installed)
  contract bundle app.ct --bind myhost.dll
  contract bundle app.ct --rid win-x64 --single-file
""");
        }

        /// <summary>Scaffolds a new project: `ccl new [name] [--type exe|lib] [--namespace ns] [--version ver] [--template path]`.</summary>
        static int NewProject(string[] args)
        {
            string? name = null;
            string type = "exe";
            string? ns = null;
            string? version = null;
            string? templatePath = null;  // NEW: --template option

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--type":
                        if (++i >= args.Length) { Error("--type requires exe|lib"); return 1; }
                        type = args[i].ToLowerInvariant();
                        if (type is not ("exe" or "lib")) { Error("--type must be exe or lib"); return 1; }
                        break;
                    case "--namespace":
                        if (++i >= args.Length) { Error("--namespace requires a dotted name"); return 1; }
                        ns = args[i];
                        break;
                    case "--version":
                        if (++i >= args.Length) { Error("--version requires a semver string"); return 1; }
                        version = args[i];
                        break;
                    case "--template":  // NEW
                        if (++i >= args.Length) { Error("--template requires a path or template name"); return 1; }
                        templatePath = args[i];
                        break;
                    case "-h" or "--help": Help(); return 0;
                    default:
                        if (args[i].StartsWith('-')) { Error($"Unknown option: {args[i]}"); return 1; }
                        name = args[i];
                        break;
                }
            }

            // If --template given, expand it instead of default scaffold
            if (!string.IsNullOrEmpty(templatePath))
            {
                // Check if it's a named template (try discovery) before treating as path
                var resolvedTemplate = Directory.Exists(templatePath) ? templatePath : TemplateEngine.FindNamedTemplate(templatePath);
                if (resolvedTemplate != null)
                    return TemplateEngine.ExpandTemplate(name, resolvedTemplate);
                Error($"Template not found: '{templatePath}'");
                return 1;
            }

            string root = name ?? Path.GetFileName(Directory.GetCurrentDirectory());
            string fullRoot = Path.GetFullPath(root);
            if (Directory.Exists(fullRoot) && Directory.EnumerateFileSystemEntries(fullRoot).Any())
            {
                Error($"Directory '{root}' already exists and is not empty.");
                return 1;
            }
            Directory.CreateDirectory(Path.Combine(fullRoot, "src"));
            Directory.CreateDirectory(Path.Combine(fullRoot, "bin"));

            var project = new Contract.Compiler.ContractProject
            {
                Name = name ?? Path.GetFileName(fullRoot),
                Type = type,
                Namespace = ns,
                Version = version ?? "0.1.0",
                Description = $"A Contract {(type == "lib" ? "library" : "application")}",
                Tags = new() { type == "lib" ? "library" : "application" }
            };
            project.Save(fullRoot);

            // Default namespace: the explicit one, else the project name lowercased.
            string defaultNs = ns ?? project.Name.ToLowerInvariant();
            string mainBody = type == "lib"
                ? $"// Library project — no entry point required.\n" +
                  $"namespace {defaultNs};\n\n" +
                  $"Contract Greeter {{\n" +
                  $"    static fn Greet(who: string) -> string {{\n" +
                  $"        return \"Hello, \" + who + \"!\";\n" +
                  $"    }}\n" +
                  $"}}\n"
                : $"namespace {defaultNs};\n\n" +
                  $"Contract Program {{\n" +
                  $"    static fn Main() {{\n" +
                  $"        IO.Println(\"Hello from {project.Name}!\");\n" +
                  $"    }}\n" +
                  $"}}\n";
            File.WriteAllText(Path.Combine(fullRoot, "src", "main.ct"), mainBody);

            File.WriteAllText(Path.Combine(fullRoot, "README.md"),
                $"# {project.Name}\n\nA Contract project (`{project.Type}`).\n\n- `ccl build` to compile\n- `ccl build --run` to compile and run\n");
            Console.WriteLine($"Created project '{project.Name}' ({project.Type}) at {fullRoot}");
            Console.WriteLine($"  contract.ctproj  — project settings (edit type/namespace/main)");
            Console.WriteLine($"  src/main.ct      — source");
            Console.WriteLine("Next: cd into it and run `ccl build --run`");
            return 0;
        }

        /// <summary>Builds the project in the current directory: `ccl build [--run] [--static] [--output path]`.</summary>
        static int BuildProject(string[] args)
        {
            bool run = false;
            bool staticLink = false;
            bool generateSources = false;
            string? generatedSourcesDir = null;
            string? output = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--run": run = true; break;
                    case "--static": staticLink = true; break;
                    case "--generate-sources": generateSources = true; break;
                    case "--diagnostics":
                        if (++i >= args.Length) { Error("--diagnostics requires text|json"); return 1; }
                        var diagFormat = args[i].ToLowerInvariant();
                        if (diagFormat is not ("text" or "json")) { Error("--diagnostics must be text or json"); return 1; }
                        Contract.Compiler.Diagnostics.DiagnosticBag.ConsoleFormat = diagFormat;
                        break;
                    case "-o" or "--output":
                        if (++i >= args.Length) { Error("--output requires a path"); return 1; }
                        output = args[i];
                        break;
                    default:
                        if (args[i].StartsWith("--output=")) { output = args[i].Substring("--output=".Length); }
                        else if (args[i].StartsWith("--generate-sources="))
                        {
                            generateSources = true;
                            generatedSourcesDir = args[i].Substring("--generate-sources=".Length);
                            if (string.IsNullOrWhiteSpace(generatedSourcesDir)) { Error("--generate-sources=<dir> requires a directory"); return 1; }
                        }
                        else if (args[i].StartsWith("--diagnostics="))
                        {
                            var diagFormat2 = args[i].Substring("--diagnostics=".Length).ToLowerInvariant();
                            if (diagFormat2 is not ("text" or "json")) { Error("--diagnostics must be text or json"); return 1; }
                            Contract.Compiler.Diagnostics.DiagnosticBag.ConsoleFormat = diagFormat2;
                        }
                        else if (args[i].StartsWith('-'))
                        {
                            string? suggestion = SuggestOption(args[i], new[] { "--run", "--static", "--output", "--diagnostics", "--generate-sources" });
                            Error($"Unknown option: {args[i]}" + (suggestion != null ? $" (did you mean '{suggestion}'?)" : ""));
                            return 1;
                        }
                        break;
                }
            }

            Contract.Compiler.ContractProject? project;
            try
            {
                project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory());
            }
            catch (FormatException ex)
            {
                Error(ex.Message);
                return 1;
            }
            if (project == null)
            {
                Error($"No project found — '{Contract.Compiler.ContractProject.FileName}' not found in {Directory.GetCurrentDirectory()} (run `ccl new` first).");
                return 1;
            }

            // ── Auto-restore NuGet packages if needed ──────────────────
            if (!EnsureNuGetRestoredTree(project)) return 1;

            // ── Register installed .coi packages ───────────────────────
            // Publish the namespace → module maps of every installed package so
            // `import PkgNs;` resolves during any build mode (their modules are
            // merged into the output at codegen, so --static and plain builds
            // embed the library without needing the package present to load).
            RegisterPackageImports(project.RootPath);

            // ── Route to the correct build mode ───────────────────────
            if (project.Projects != null && project.Projects.Count > 0)
                return BuildSolution(project, staticLink, output, generateSources, generatedSourcesDir);

            if (project.Sources != null && project.Sources.Count > 0)
                return BuildGlobCompile(project, staticLink, output, generateSources, generatedSourcesDir);

            // Single-file mode (existing behavior)
            return BuildSingleFile(project, staticLink, run, output, generateSources, generatedSourcesDir);
        }

        /// <summary>Multi-project solution build: `ccl build` with a Projects array.</summary>
        static int BuildSolution(Contract.Compiler.ContractProject project, bool staticLink, string? output,
            bool generateSources = false, string? generatedSourcesDir = null)
        {
            // Pre-load NuGet assemblies for <ClrImport> resolution
            PreloadNuGetAssemblies(project.RootPath);

            Console.WriteLine($"Solution: {project.Name} ({project.Projects!.Count} project(s))");
            try
            {
                var result = Contract.Compiler.SolutionBuilder.Build(project, staticLink, output);
                if (generateSources)
                {
                    foreach (var proj in result.Projects)
                    {
                        if (proj.ExpandedSources.Count == 0) continue;
                        string baseDir = proj.Project.RootPath ?? project.RootPath!;
                        WriteGeneratedSources(proj.ExpandedSources, baseDir, generatedSourcesDir,
                            generatedSourcesDir == null ? Path.Combine("generated-sources", proj.Project.Name ?? "project") : null);
                    }
                }
                if (!result.Success)
                {
                    var failed = result.Projects.Where(p => !p.Success).ToList();
                    foreach (var res in failed)
                    {
                        Error($"Project '{res.Project.Name}' failed to build ({res.Diagnostics.Diagnostics.Count(d => d.Severity == Contract.Compiler.Diagnostics.DiagnosticSeverity.Error)} error(s)).");
                    }
                    Error("Solution build failed.");
                    return 1;
                }
                Console.WriteLine($"Build succeeded — {result.Projects.Count} project(s)");
                return 0;
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return 1;
            }
        }

        /// <summary>Glob-compile mode: `ccl build` with a Sources array.</summary>
        static int BuildGlobCompile(Contract.Compiler.ContractProject project, bool staticLink, string? output,
            bool generateSources = false, string? generatedSourcesDir = null)
        {
            bool hasMain = project.MainPath != null && File.Exists(project.MainPath);
            if (!hasMain && project.IsExecutable)
            {
                Error($"Project main file not found: {project.Main}");
                return 1;
            }

            // Pre-load NuGet assemblies for <ClrImport> resolution
            PreloadNuGetAssemblies(project.RootPath);

            // Expand globs (ProjectCompiler performs the actual load with the
            // same source set; this count is for the progress line/validation).
            var sourceFiles = Contract.Compiler.ProjectCompiler.CollectProjectSources(project);

            if (sourceFiles.Count == 0)
            {
                Error("No source files matched the Sources globs.");
                return 1;
            }

            Console.WriteLine($"Glob compile: {sourceFiles.Count} file(s)");

            var compiled = Contract.Compiler.ProjectCompiler.Compile(project, new Contract.Compiler.ProjectCompileOptions
            {
                GenerateCode = true,
            });
            if (!compiled.Success)
            {
                compiled.Diagnostics.ReportToConsole();
                return 1;
            }

            string? ir = compiled.IrText;
            if (ir == null)
            {
                compiled.Diagnostics.ReportToConsole();
                return 1;
            }
            var diagnostics = compiled.Diagnostics;
            string outDir = output != null
                ? (Path.IsPathRooted(output) ? output : Path.Combine(project.RootPath!, output))
                : (project.OutputPath ?? Path.Combine(project.RootPath!, "bin"));
            Directory.CreateDirectory(outDir);
            string outputBase = hasMain
                ? Path.GetFileNameWithoutExtension(project.Main)
                : project.Name ?? "lib";
            string outFile = Path.Combine(outDir, outputBase + ".orbt");

            // All compiled code is emitted as a binary .orbt module.
            var module = ObjektRT.Core.Parsing.OilFileReader.ParseString(ir);
            if (project.IsExecutable && staticLink && module.Imports.Count > 0)
            {
                Console.WriteLine($"Static linking {module.Imports.Count} import(s)...");
                module = Contract.Compiler.StaticLinker.Link(module, project.RootPath!);
            }
            var bytes = new ObjektRT.Core.Serialization.ORBTWriter().WriteModule(module);
            File.WriteAllBytes(outFile, bytes);

            diagnostics.ReportWarningsToConsole();
            if (generateSources)
                WriteGeneratedSources(compiled.ExpandedSources, project.RootPath!, generatedSourcesDir);
            Console.WriteLine($"[{project.Type}] {project.Name} → {outFile}");
            return 0;
        }

        /// <summary>
        /// Expands a glob pattern under <paramref name="root"/> with full
        /// <c>**</c> (zero or more directories), <c>*</c> and <c>?</c> support
        /// in ANY path component. Returns the matching file paths (directories
        /// are not matched at the final component). The caller filters the
        /// desired extension. Patterns that are already rooted are used as-is.
        /// </summary>
        static List<string> ExpandGlob(string root, string pattern)
            => Contract.Compiler.ContractProject.ExpandGlob(root, pattern);

        /// <summary>
        /// Loads the project's <c>LinkAssemblies</c> (assembly-link) into real
        /// assemblies, resolving simple names or paths relative to the project
        /// root. Unresolvable entries are reported but do not abort the build.
        /// </summary>
        static List<System.Reflection.Assembly> ResolveProjectLinks(
            Contract.Compiler.ContractProject project, string? sourceDir)
        {
            var result = new List<System.Reflection.Assembly>();
            if (project.LinkAssemblies == null) return result;
            foreach (var spec in project.LinkAssemblies)
            {
                var asm = Contract.Compiler.ClrReferenceLoader.ResolveAssembly(spec, sourceDir);
                if (asm != null) result.Add(asm);
                else Error($"Linked assembly not found: {spec}");
            }
            return result;
        }

        /// <summary>Single-file mode: `ccl build` with a Main entry point.</summary>
        static int BuildSingleFile(Contract.Compiler.ContractProject project, bool staticLink, bool run, string? output,
            bool generateSources = false, string? generatedSourcesDir = null)
        {
            if (project.MainPath == null || !File.Exists(project.MainPath))
            {
                Error($"Project main file not found: {project.Main}");
                return 1;
            }

            // Pre-load NuGet assemblies for <ClrImport> resolution
            PreloadNuGetAssemblies(project.RootPath);

            var compiled = Contract.Compiler.ProjectCompiler.Compile(project, new Contract.Compiler.ProjectCompileOptions
            {
                GenerateCode = true,
            });
            if (!compiled.Success || compiled.IrText == null)
            {
                compiled.Diagnostics.ReportToConsole();
                return 1;
            }
            string ir = compiled.IrText;

            string outDir = output != null
                ? (Path.IsPathRooted(output) ? output : Path.Combine(project.RootPath!, output))
                : (project.OutputPath ?? Path.Combine(project.RootPath!, "bin"));
            Directory.CreateDirectory(outDir);
            string outFile = Path.Combine(outDir,
                Path.GetFileNameWithoutExtension(project.Main) + ".orbt");

            // All compiled code is emitted as a binary .orbt module.
            var module = ObjektRT.Core.Parsing.OilFileReader.ParseString(ir);
            if (project.IsExecutable && staticLink && module.Imports.Count > 0)
            {
                string? moduleDir = project.RootPath;
                Console.WriteLine($"Static linking {module.Imports.Count} import(s)...");
                module = Contract.Compiler.StaticLinker.Link(module, moduleDir!);
                Console.WriteLine($"  → {module.Types.Count} type(s), {module.Exports.Count} export(s), 0 import(s)");
            }
            var bytes = new ObjektRT.Core.Serialization.ORBTWriter().WriteModule(module);
            File.WriteAllBytes(outFile, bytes);

            compiled.Diagnostics.ReportWarningsToConsole();
            if (generateSources)
                WriteGeneratedSources(compiled.ExpandedSources, project.RootPath!, generatedSourcesDir);
            Console.WriteLine($"[{project.Type}] {project.Name} → {outFile}");
            if (run && project.IsExecutable)
            {
                try
                {
                    var rt = new Contract.Runtime.ContractRuntime();
                    rt.RunModule(rt.LoadModuleFileAuto(outFile));
                }
                catch (Exception ex)
                {
                    Error(ex.Message);
                    return 1;
                }
            }
            else if (run)
            {
                Console.WriteLine("(library project — nothing to run)");
            }
            return 0;
        }

        /// <summary>Typechecks a project or a single .ct file without emitting output.</summary>
        static int CheckProject(string[] args)
        {
            string? target = null;
            bool generateSources = false;
            string? generatedSourcesDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--diagnostics":
                        if (++i >= args.Length) { Error("--diagnostics requires text|json"); return 1; }
                        var fmt = args[i].ToLowerInvariant();
                        if (fmt is not ("text" or "json")) { Error("--diagnostics must be text or json"); return 1; }
                        Contract.Compiler.Diagnostics.DiagnosticBag.ConsoleFormat = fmt;
                        break;
                    case "--generate-sources": generateSources = true; break;
                    case "-h" or "--help":
                        Console.WriteLine("Usage: ccl check [path] [--diagnostics text|json] [--generate-sources[=<dir>]]");
                        Console.WriteLine("Typechecks the project or .ct file at path (default: current directory).");
                        Console.WriteLine("--generate-sources writes the expanded source after compile-time attribute hooks.");
                        return 0;
                    default:
                        if (args[i].StartsWith("--generate-sources="))
                        {
                            generateSources = true;
                            generatedSourcesDir = args[i].Substring("--generate-sources=".Length);
                            if (string.IsNullOrWhiteSpace(generatedSourcesDir)) { Error("--generate-sources=<dir> requires a directory"); return 1; }
                            break;
                        }
                        if (args[i].StartsWith('-'))
                        {
                            string? suggestion = SuggestOption(args[i], new[] { "--diagnostics", "--help", "--generate-sources" });
                            Error($"Unknown option: {args[i]}" + (suggestion != null ? $" (did you mean '{suggestion}'?)" : ""));
                            return 1;
                        }
                        target = args[i];
                        break;
                }
            }

            string input = target ?? Directory.GetCurrentDirectory();
            if (File.Exists(input) && input.EndsWith(".ct", StringComparison.OrdinalIgnoreCase))
            {
                var fileResult = Contract.Compiler.ProjectCompiler.CompileFile(input,
                    new Contract.Compiler.ProjectCompileOptions { GenerateCode = false });
                if (generateSources && fileResult.Success)
                    WriteGeneratedSources(fileResult.ExpandedSources, Path.GetDirectoryName(Path.GetFullPath(input))!, generatedSourcesDir);
                return ReportCheckResult(fileResult);
            }

            Contract.Compiler.ContractProject? project;
            try { project = Contract.Compiler.ContractProject.Load(input); }
            catch (FormatException ex) { Error(ex.Message); return 1; }
            if (project == null)
            {
                Error($"No project found at '{input}' (expected {Contract.Compiler.ContractProject.FileName} or a .ct file).");
                return 1;
            }

            if (!EnsureNuGetRestoredTree(project)) return 1;
            PreloadNuGetAssemblies(project.RootPath);
            if (project.Projects != null && project.Projects.Count > 0)
            {
                bool allOk = true;
                foreach (var rel in project.Projects)
                {
                    string subPath = Path.Combine(project.RootPath!, rel.Replace('/', Path.DirectorySeparatorChar));
                    Contract.Compiler.ContractProject? sub;
                    try { sub = Contract.Compiler.ContractProject.Load(subPath); }
                    catch (FormatException ex) { Error(ex.Message); allOk = false; continue; }
                    if (sub == null) { Error($"Sub-project not found: {rel}"); allOk = false; continue; }
                    var subResult = Contract.Compiler.ProjectCompiler.Compile(sub,
                        new Contract.Compiler.ProjectCompileOptions { GenerateCode = false });
                    if (generateSources && subResult.Success)
                        WriteGeneratedSources(subResult.ExpandedSources, sub.RootPath!, generatedSourcesDir,
                            generatedSourcesDir == null ? Path.Combine("generated-sources", sub.Name ?? "project") : null);
                    if (ReportCheckResult(subResult) != 0) allOk = false;
                }
                return allOk ? 0 : 1;
            }

            var result = Contract.Compiler.ProjectCompiler.Compile(project,
                new Contract.Compiler.ProjectCompileOptions { GenerateCode = false });
            if (generateSources && result.Success)
                WriteGeneratedSources(result.ExpandedSources, project.RootPath!, generatedSourcesDir);
            return ReportCheckResult(result);
        }

        static void WriteGeneratedSources(Dictionary<string, string> expandedSources, string baseDir,
            string? outDir, string? defaultSubdir = null)
        {
            if (expandedSources.Count == 0) return;
            string root;
            if (!string.IsNullOrEmpty(outDir))
                root = Path.IsPathRooted(outDir) ? outDir : Path.Combine(Environment.CurrentDirectory, outDir);
            else
                root = Path.Combine(baseDir, defaultSubdir ?? "generated-sources");
            root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
            foreach (var (path, text) in expandedSources)
            {
                string rel;
                try { rel = Path.GetRelativePath(baseDir, path); }
                catch { rel = Path.GetFileName(path); }
                if (string.IsNullOrEmpty(rel) || rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
                    rel = Path.GetFileName(path);
                if (string.IsNullOrEmpty(rel) || rel == "<inline>") rel = "inline.ct";
                string dest = Path.Combine(root, rel);
                string? dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(dest, text);
            }
            Console.WriteLine($"Generated sources -> {root}");
        }

        static int ReportCheckResult(Contract.Compiler.ProjectCompileResult result)
        {
            if (!result.Success)
            {
                result.Diagnostics.ReportToConsole();
                return 1;
            }
            result.Diagnostics.ReportWarningsToConsole();
            return 0;
        }

        /// <summary>Formats .ct files (or a project's sources) with the language server's formatter.</summary>
        static int FormatFiles(string[] args)
        {
            bool check = false;
            bool tabs = false;
            int tabSize = 2;
            var files = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--check": check = true; break;
                    case "--tabs": tabs = true; break;
                    case "--tab-size":
                        if (++i >= args.Length || !int.TryParse(args[i], out tabSize) || tabSize < 1 || tabSize > 16)
                        {
                            Error("--tab-size requires an integer 1-16"); return 1;
                        }
                        break;
                    case "-h" or "--help":
                        Console.WriteLine("Usage: ccl fmt [files...] [--check] [--tabs] [--tab-size N]");
                        Console.WriteLine("Formats .ct files in place, or a project's Sources when no files are given.");
                        return 0;
                    default:
                        if (args[i].StartsWith('-'))
                        {
                            string? suggestion = SuggestOption(args[i], new[] { "--check", "--tabs", "--tab-size", "--help" });
                            Error($"Unknown option: {args[i]}" + (suggestion != null ? $" (did you mean '{suggestion}'?)" : ""));
                            return 1;
                        }
                        files.Add(args[i]);
                        break;
                }
            }

            if (files.Count == 0)
            {
                Contract.Compiler.ContractProject? project = null;
                try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
                catch (FormatException ex) { Error(ex.Message); return 1; }
                if (project != null)
                    files.AddRange(Contract.Compiler.ProjectCompiler.CollectProjectSources(project));
            }
            if (files.Count == 0)
            {
                Error("No input files specified and no project found in the current directory.");
                return 1;
            }

            bool changed = false;
            foreach (var file in files)
            {
                if (!File.Exists(file)) { Error($"File not found: {file}"); return 1; }
                string source = File.ReadAllText(file);
                var diagnostics = new Contract.Compiler.Diagnostics.DiagnosticBag { SourceCode = source };
                var lexer = new Contract.Compiler.Parsing.Lexer(source, diagnostics, file);
                var tokens = lexer.Tokenize().ToList();
                if (diagnostics.HasErrors)
                {
                    diagnostics.ReportToConsole();
                    return 1;
                }
                var options = new Contract.LanguageServer.Lsp.FormattingOptions
                {
                    TabSize = tabSize,
                    InsertSpaces = !tabs,
                };
                string formatted = Contract.LanguageServer.Lsp.ContractFormatter.Format(source, tokens, options);
                if (string.Equals(formatted, source, StringComparison.Ordinal)) continue;
                changed = true;
                if (check)
                {
                    Console.Error.WriteLine($"would reformat: {file}");
                }
                else
                {
                    File.WriteAllText(file, formatted);
                    Console.WriteLine($"formatted: {file}");
                }
            }
            return check && changed ? 1 : 0;
        }

        /// <summary>Simple edit-distance suggestion for mistyped CLI flags.</summary>
        static string? SuggestOption(string input, IEnumerable<string> known)
        {
            string best = "";
            int bestDist = 3; // threshold: suggest only close typos
            foreach (var candidate in known)
            {
                int d = EditDistance(input.ToLowerInvariant(), candidate.ToLowerInvariant());
                if (d < bestDist) { bestDist = d; best = candidate; }
            }
            return bestDist < 3 ? best : null;
        }

        static int EditDistance(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        /// <summary>Generates API documentation: `ccl doc [--format html|md] [--output dir] [--title title]`.</summary>
        static int GenerateDocs(string[] args)
        {
            string format = "html";
            string? output = null;
            string? title = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--format":
                        if (++i >= args.Length) { Error("--format requires html|md"); return 1; }
                        format = args[i].ToLowerInvariant();
                        if (format is not ("html" or "md")) { Error("--format must be html or md"); return 1; }
                        break;
                    case "-o" or "--output":
                        if (++i >= args.Length) { Error("--output requires a path"); return 1; }
                        output = args[i];
                        break;
                    case "--title":
                        if (++i >= args.Length) { Error("--title requires a string"); return 1; }
                        title = args[i];
                        break;
                    case "-h" or "--help":
                        Console.WriteLine("Usage: ccl doc [options]");
                        Console.WriteLine();
                        Console.WriteLine("Options:");
                        Console.WriteLine("  --format html|md   Output format (default: html)");
                        Console.WriteLine("  -o, --output DIR   Output directory (default: docs/)");
                        Console.WriteLine("  --title TEXT       Project title");
                        Console.WriteLine("  -h, --help         Show this help");
                        return 0;
                    default:
                        if (args[i].StartsWith('-')) { Error($"Unknown option: {args[i]}"); return 1; }
                        break;
                }
            }

            // Load project for metadata
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            string projectRoot = project?.RootPath ?? Directory.GetCurrentDirectory();
            string mainFile = project?.MainPath ?? Path.Combine(projectRoot, "src", "main.ct");

            // Collect all .ct files in the project
            var sourceFiles = Directory.GetFiles(projectRoot, "*.ct", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.Combine("bin", "")) && !f.Contains(Path.Combine(".purr", "")))
                .ToList();

            if (sourceFiles.Count == 0)
            {
                Error("No .ct source files found in this project.");
                return 1;
            }

            Console.WriteLine($"Scanning {sourceFiles.Count} source file(s)...");

            // Extract doc comments from each file using AST parsing
            var fileDocs = new Dictionary<string, List<Contract.Compiler.Documentation.DocCommentExtractor.DocBlock>>();
            foreach (var file in sourceFiles)
            {
                string source = File.ReadAllText(file);
                string relPath = Path.GetRelativePath(projectRoot, file);
                List<Contract.Compiler.Documentation.DocCommentExtractor.DocBlock> docs;

                // Try to parse the AST for richer type info; fall back to regex on parse errors
                try
                {
                    var diags = new Contract.Compiler.Diagnostics.DiagnosticBag();
                    var lexer = new Contract.Compiler.Parsing.Lexer(source, diags, file);
                    var tokens = lexer.Tokenize();
                    var parser = new Contract.Compiler.Parsing.Parser(tokens, diags, file);
                    var program = parser.Parse();
                    docs = Contract.Compiler.Documentation.DocCommentExtractor.ExtractFromAst(program, source, relPath);
                }
                catch
                {
                    docs = Contract.Compiler.Documentation.DocCommentExtractor.ExtractFromSource(source, relPath);
                }

                // Assign namespace from the project or file path
                string ns = project?.Namespace ?? "";
                if (docs.Count > 0 && string.IsNullOrEmpty(docs[0].Namespace))
                {
                    // Try to infer namespace from file path
                    string dir = Path.GetDirectoryName(relPath) ?? "";
                    if (dir.StartsWith("src")) dir = dir.Substring(3).TrimStart(Path.DirectorySeparatorChar, '/');
                    if (!string.IsNullOrEmpty(dir))
                        ns = dir.Replace(Path.DirectorySeparatorChar, '.').Replace('/', '.');
                    foreach (var doc in docs)
                        doc.Namespace = ns;
                }

                if (docs.Count > 0)
                    fileDocs[relPath] = docs;
            }

            int totalDocs = fileDocs.Values.Sum(d => d.Count);
            if (totalDocs == 0)
            {
                Console.WriteLine("No doc comments found. Add /// comments above declarations to generate docs.");
                return 0;
            }

            Console.WriteLine($"Found {totalDocs} documented declaration(s).");

            var genOptions = new Contract.Compiler.Documentation.DocGenerator.Options
            {
                Title = title ?? project?.Name ?? "Contract API",
                OutputDir = output ?? Path.Combine(projectRoot, "docs"),
                Format = format,
                Version = project?.Version,
                Description = project?.Description
            };

            var generator = new Contract.Compiler.Documentation.DocGenerator(genOptions);
            generator.Generate(fileDocs);

            Console.WriteLine($"Documentation generated: {genOptions.OutputDir}/ ({format})");
            return 0;
        }

        /// <summary>Installs a package: `ccl install [name[@version]]`.</summary>
        static int InstallPackage(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl install <package[@version]>");
                Console.WriteLine();
                Console.WriteLine("Examples:");
                Console.WriteLine("  ccl install ObjektRT            Install latest version");
                Console.WriteLine("  ccl install ObjektRT@1.2.0      Install specific version");
                return 0;
            }

            string packageName = args[0];
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            string projectRoot = project?.RootPath ?? Directory.GetCurrentDirectory();

            // Local .coi file install — no registry needed.
            if (CoiPackage.IsCoiFile(packageName))
            {
                try
                {
                    string name = CoiSupport.Install(packageName, projectRoot);
                    if (project != null)
                    {
                        project.Dependencies ??= new();
                        if (!project.Dependencies.Any(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        {
                            string ver = CoiSupport.LoadManifest(
                                Path.Combine(projectRoot, ".purr", "packages", name, "manifest.json"))?.Version ?? "*";
                            project.Dependencies.Add(new Contract.Compiler.PackageDependency { Name = name, Version = ver });
                            project.Save(projectRoot);
                        }
                    }
                    Console.WriteLine($"Installed {name} into {Path.Combine(projectRoot, ".purr", "packages", name)}");
                    RegisterPackageImports(projectRoot);
                    return 0;
                }
                catch (Exception ex)
                {
                    Error(ex.Message);
                    return 1;
                }
            }

            using var client = new PurrClient();
            var resolver = new PackageResolver(client, projectRoot);

            var info = resolver.InstallAsync(packageName).GetAwaiter().GetResult();
            if (info == null) return 1;

            // Add to .ctproj dependencies
            if (project != null)
            {
                project.Dependencies ??= new();
                if (!project.Dependencies.Any(d => d.Name.Equals(info.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    project.Dependencies.Add(new Contract.Compiler.PackageDependency
                    {
                        Name = info.Name,
                        Version = info.Version
                    });
                    project.Save(projectRoot);
                    Console.WriteLine($"Added {info.Name}@{info.Version} to dependencies");
                }
            }

            Console.WriteLine("Done.");
            return 0;
        }

        /// <summary>Removes a package: `ccl remove <name>`.</summary>
        static int RemovePackage(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl remove <package>");
                return 0;
            }

            string packageName = args[0];
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            string projectRoot = project?.RootPath ?? Directory.GetCurrentDirectory();
            using var client = new PurrClient();
            var resolver = new PackageResolver(client, projectRoot);

            if (resolver.Remove(packageName))
            {
                Console.WriteLine($"Removed {packageName}");

                // Remove from .ctproj dependencies
                if (project?.Dependencies != null)
                {
                    project.Dependencies.RemoveAll(d => d.Name.Equals(packageName, StringComparison.OrdinalIgnoreCase));
                    project.Save(projectRoot);
                }
                return 0;
            }
            else
            {
                Error($"Package '{packageName}' is not installed.");
                return 1;
            }
        }

        /// <summary>Searches the Purr registry: `ccl search <query>`.</summary>
        static int SearchPackages(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl search <query>");
                return 0;
            }

            string query = string.Join(" ", args);
            using var client = new PurrClient();

            Console.Write($"Searching for '{query}'...");
            var results = client.SearchAsync(query).GetAwaiter().GetResult();

            if (results.Count == 0)
            {
                Console.WriteLine(" no results.");
                return 0;
            }

            Console.WriteLine($" {results.Count} result(s):");
            Console.WriteLine();
            foreach (var pkg in results)
            {
                Console.Write($"  {pkg.Name}@{pkg.Version}");
                if (pkg.Author != null) Console.Write($" by {pkg.Author}");
                Console.WriteLine();
                if (pkg.Description != null)
                    Console.WriteLine($"    {pkg.Description}");
                if (pkg.Tags != null && pkg.Tags.Count > 0)
                    Console.WriteLine($"    tags: {string.Join(", ", pkg.Tags)}");
                Console.WriteLine($"    downloads: {pkg.Downloads}");
            }
            return 0;
        }

        /// <summary>Lists installed packages: `ccl list`.</summary>
        static int ListPackages(string[] args)
        {
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            string projectRoot = project?.RootPath ?? Directory.GetCurrentDirectory();
            using var client = new PurrClient();
            var resolver = new PackageResolver(client, projectRoot);

            var installed = resolver.ListInstalled();
            if (installed.Count == 0)
            {
                Console.WriteLine("No packages installed. Use `ccl install <package>` to add one.");
                return 0;
            }

            Console.WriteLine("Installed packages:");
            foreach (var pkg in installed)
                Console.WriteLine($"  {pkg.Name} v{pkg.Version}");

            return 0;
        }

        /// <summary>
        /// Packs compiled modules (or a project/solution) into a .coi package:
        /// <c>ccl pack &lt;name.ctproj|dir&gt; [-o out.coi] [--bind dll...]</c> or
        /// <c>ccl pack &lt;name&gt; &lt;module.orbt&gt; [--bind dll] [-o out.coi]</c>.
        /// </summary>
        static int PackPackage(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl pack <name.ctproj|dir> [--bind dll...] [-o out.coi]");
                Console.WriteLine("       ccl pack <name> <module.orbt> [--bind dll...] [-o out.coi] [-n namespace]");
                Console.WriteLine();
                Console.WriteLine("First form: builds the project (or solution of sub-projects) and");
                Console.WriteLine("packs every resulting module into a single .coi package. Namespaces");
                Console.WriteLine("are derived from each sub-project's Namespace field.");
                Console.WriteLine();
                Console.WriteLine("Second form: packs already-compiled Contract module(s) (.orbt/.oil)");
                Console.WriteLine("and their binding assemblies into a single .coi package.");
                Console.WriteLine();
                Console.WriteLine("Examples:");
                Console.WriteLine("  ccl pack contract.ctproj                             # pack a solution");
                Console.WriteLine("  ccl pack MyLib lib/MyLib.orbt                         # no bindings");
                Console.WriteLine("  ccl pack MyBindings --bind bridge\\MyBindings.dll      # bindings-only package");
                Console.WriteLine("  ccl pack OwnAudioSharp lib/own.orbt --bind bridge\\OwnAudioSharp.Contract.dll");
                return 0;
            }

            var binds = new List<string>();
            var modules = new List<string>();
            var positional = new List<string>();
            string? output = null;
            string? ns = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--bind" or "-B":
                        if (++i >= args.Length) { Error("--bind requires an assembly path"); return 1; }
                        binds.Add(args[i]);
                        break;
                    case "-o" or "--output":
                        if (++i >= args.Length) { Error("-o requires an output path"); return 1; }
                        output = args[i];
                        break;
                    case "-n" or "--namespace":
                        if (++i >= args.Length) { Error("-n requires a namespace"); return 1; }
                        ns = args[i];
                        break;
                    default:
                        positional.Add(args[i]);
                        break;
                }
            }

            if (positional.Count == 0) { Error("No package name, project, or compiled module specified."); return 1; }

            // Project pack mode: first positional is a .ctproj settings file, or
            // a directory actually containing one. A bare directory name that
            // merely collides with an existing folder (e.g. `ccl pack
            // V12.Bindings` run beside a V12.Bindings/ checkout) must fall
            // through to the raw name form below.
            string first = positional[0];
            bool looksLikeProject =
                first.EndsWith(".ctproj", StringComparison.OrdinalIgnoreCase)
                || (Directory.Exists(first) && File.Exists(Path.Combine(first, "contract.ctproj")));
            if (looksLikeProject)
                return PackProject(first, binds, output);

            // Legacy raw module form: first positional is the package name.
            // A bindings-only package (no modules) is valid: just --bind dlls.
            string packageName = first;
            modules.AddRange(positional.Skip(1));
            if (modules.Count == 0 && binds.Count == 0) { Error("No compiled module or binding assembly specified."); return 1; }
            if (output == null) output = $"{packageName}.coi";

            try
            {
                CoiSupport.Pack(packageName, "1.0.0", modules, binds.Count > 0 ? binds : null, ns, output);
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return 1;
            }

            Console.WriteLine($"Wrote {Path.GetFullPath(output)}");
            return 0;
        }

        /// <summary>
        /// Generates Contract binding facades from one or more .NET assemblies:
        /// <c>ccl bindgen &lt;assembly.dll&gt; [asm2.dll ...] [-o outDir] [--coi name.coi] [--bind dll]...</c>.
        /// Emits one <c>&lt;ClrImport&gt;</c> facade file per namespace (the
        /// generated .ct files resolve in the language server through the
        /// analyzer's ClrImport+Path handling, and <c>import Ns;</c> finds each
        /// file by its namespace declaration); assemblies are linked in one
        /// pass so cross-assembly signatures stay precise. With <c>--coi</c>
        /// every facade file is compiled to a .orbt module and packed with the
        /// assemblies into an installable .coi package whose namespace map
        /// covers each declared namespace plus its ancestor prefixes.
        /// <c>--bind</c> assemblies contribute their [ClassBinding] names as
        /// reserved, so bound facades are never re-declared as CLR types.
        /// </summary>
        static int BindgenCommand(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl bindgen <assembly.dll> [asm2.dll ...] [-o outDir] [--coi name.coi] [--bind dll...] [--emit-path value] [--probe dir...]");
                Console.WriteLine();
                Console.WriteLine("Generates Contract facade source for every public type in the");
                Console.WriteLine("target assemblies — one .ct file per namespace (keep them together");
                Console.WriteLine("in one directory; each imports its siblings). Multiple assemblies");
                Console.WriteLine("are linked in one pass so cross-assembly type references stay");
                Console.WriteLine("precise. --bind assemblies contribute their [ClassBinding] names as");
                Console.WriteLine("reserved (those types are skipped — the binding facade owns the");
                Console.WriteLine("name). With --coi every facade file is compiled to a .orbt module");
                Console.WriteLine("and packed with the assemblies into an installable .coi package.");
                Console.WriteLine();
                Console.WriteLine("Examples:");
                Console.WriteLine("  ccl bindgen V12.dll -o facades/                 # one .ct per namespace");
                Console.WriteLine("  ccl bindgen V12.dll V12.Basic.dll -o facades/   # multi-assembly, precise refs");
                Console.WriteLine("  ccl bindgen V12.dll --coi v12.coi --bind V12.Bindings.dll");
                return 0;
            }

            // Positionals = target assemblies; everything else is options.
            var assemblyPaths = new List<string>();
            var binds = new List<string>();
            var probes = new List<string>();
            string? outDirArg = null;
            string? coiPath = null;
            string? emitPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--bind" or "-B":
                        if (++i >= args.Length) { Error("--bind requires an assembly path"); return 1; }
                        binds.Add(args[i]);
                        break;
                    case "-o" or "--output":
                        if (++i >= args.Length) { Error("-o requires an output directory"); return 1; }
                        outDirArg = args[i];
                        break;
                    case "--coi":
                        if (++i >= args.Length) { Error("--coi requires an output .coi path"); return 1; }
                        coiPath = args[i];
                        break;
                    case "--emit-path":
                        if (++i >= args.Length) { Error("--emit-path requires a path value for the ClrImport Path attribute (exact value, or a directory ending in /)"); return 1; }
                        emitPath = args[i];
                        break;
                    case "--probe":
                        if (++i >= args.Length) { Error("--probe requires a directory to search for dependency assemblies"); return 1; }
                        probes.Add(args[i]);
                        break;
                    default:
                        if (args[i].StartsWith("-")) { Error($"Unknown option '{args[i]}'"); return 1; }
                        assemblyPaths.Add(args[i]);
                        break;
                }
            }

            if (assemblyPaths.Count == 0) { Error("No target assembly specified."); return 1; }
            foreach (var p in assemblyPaths)
                if (!File.Exists(p)) { Error($"Assembly not found: {p}"); return 1; }

            try
            {
                var fullAssemblyPaths = assemblyPaths.Select(Path.GetFullPath).ToList();
                // Probe target/bind directories, explicit --probe dirs, and the
                // NuGet cache (via each target's .deps.json closure) so a real
                // library build output resolves without staging its flat deps.
                RegisterBindgenResolver(probes.Select(Path.GetFullPath)
                    .Concat(assemblyPaths.Concat(binds).Select(p => Path.GetDirectoryName(Path.GetFullPath(p))!)));
                var assemblies = fullAssemblyPaths.Select(System.Reflection.Assembly.LoadFrom).ToList();
                string asmName = Path.GetFileNameWithoutExtension(assemblyPaths[0]);

                var bindAssemblies = new List<System.Reflection.Assembly>();
                var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var b in binds)
                {
                    var bindAsm = System.Reflection.Assembly.LoadFrom(Path.GetFullPath(b));
                    bindAssemblies.Add(bindAsm);
                    CollectBindingNames(bindAsm, reserved);
                }

                string outDir = string.IsNullOrEmpty(outDirArg) ? Directory.GetCurrentDirectory() : outDirArg;
                Directory.CreateDirectory(outDir);

                // One facade file per namespace across all targets; write into outDir.
                var facadeFiles = Contract.Compiler.Documentation.BindingFacadeGenerator.EmitFiles(assemblies, reserved, emitPath);
                var written = new List<(Contract.Compiler.Documentation.BindingFacadeGenerator.FacadeFile File, string CtPath)>();
                foreach (var f in facadeFiles)
                {
                    string ctPath = Path.Combine(outDir, f.FileName);
                    File.WriteAllText(ctPath, f.Source);
                    written.Add((f, ctPath));
                    Console.WriteLine($"Wrote {Path.GetFullPath(ctPath)}");
                }

                if (coiPath == null) return 0;

                // --coi: compile each facade file to a .orbt module (library
                // mode — no Main required) and pack them with the assemblies.
                // The manifest namespace map covers each declared namespace and
                // all of its ancestor prefixes, aggregating descendant modules
                // (so `import V12.Core;` loads the whole subtree).
                var modulePaths = new List<string>();
                var nsMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (f, ctPath) in written)
                {
                    string orbtName = Path.ChangeExtension(f.FileName, ".orbt");
                    string orbtPath = Path.Combine(outDir, orbtName);
                    var text = Contract.Runtime.ContractCompiler.CompileSource(
                        f.Source, ctPath, out var diagnostics,
                        bindingAssemblies: bindAssemblies.Count > 0 ? bindAssemblies : null,
                        isExecutable: false,
                        linkedAssemblies: assemblies);
                    if (text == null)
                    {
                        Error($"Facade compilation failed for {f.FileName}:\n" + string.Join("\n", diagnostics.Diagnostics.Select(d => d.ToString())));
                        return 1;
                    }

                    var module = ObjektRT.Core.Parsing.OilFileReader.ParseString(text);
                    File.WriteAllBytes(orbtPath, new ObjektRT.Core.Serialization.ORBTWriter().WriteModule(module));
                    modulePaths.Add(orbtPath);
                    Console.WriteLine($"Wrote {Path.GetFullPath(orbtPath)}");

                    if (f.Namespace == null) continue;
                    var parts = f.Namespace.Split('.');
                    for (int i = 1; i <= parts.Length; i++)
                    {
                        string prefix = string.Join('.', parts.Take(i));
                        if (!nsMap.TryGetValue(prefix, out var list)) nsMap[prefix] = list = new();
                        if (!list.Contains(orbtName)) list.Add(orbtName);
                    }
                }
                foreach (var key in nsMap.Keys.ToList())
                    nsMap[key].Sort(StringComparer.Ordinal);

                var packBinds = new List<string>(fullAssemblyPaths);
                packBinds.AddRange(binds.Select(Path.GetFullPath));
                CoiSupport.Pack(asmName, "1.0.0", modulePaths, packBinds.Distinct(StringComparer.OrdinalIgnoreCase), nsMap, coiPath);
                Console.WriteLine($"Wrote {Path.GetFullPath(coiPath)}");
                return 0;
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return 1;
            }
        }

        // ── bindgen dependency probing ────────────────────────────────────
        // `Assembly.LoadFrom` alone only finds a target assembly's dependencies
        // when they happen to sit next to `ccl` itself, which fails for real
        // library build outputs (their NuGet dependencies are not copied flat
        // beside the target). The resolver probes, in order: explicit --probe
        // dirs and the target/bind directories, the .deps.json closure found
        // in those dirs resolved into the NuGet cache (or the dir itself for
        // app-style outputs), and finally a direct NuGet-cache scan by name.
        private static readonly List<string> _bindgenProbeDirs = new();
        private static readonly Dictionary<string, string> _bindgenDepsMap = new(StringComparer.OrdinalIgnoreCase);
        private static bool _bindgenResolverRegistered;

        private static void RegisterBindgenResolver(IEnumerable<string> probeDirs)
        {
            foreach (var dir in probeDirs)
            {
                if (!string.IsNullOrEmpty(dir) && !_bindgenProbeDirs.Contains(dir))
                    _bindgenProbeDirs.Add(dir);
            }
            foreach (var dir in _bindgenProbeDirs)
            {
                try
                {
                    foreach (var deps in Directory.EnumerateFiles(dir, "*.deps.json"))
                        LoadBindgenDepsMap(deps, dir);
                }
                catch { /* probing is best-effort; a missing dir is not fatal */ }
            }
            if (_bindgenResolverRegistered) return;
            _bindgenResolverRegistered = true;
            AssemblyLoadContext.Default.Resolving += OnBindgenResolving;
        }

        private static Assembly? OnBindgenResolving(AssemblyLoadContext context, AssemblyName name)
        {
            if (string.IsNullOrEmpty(name.Name)) return null;
            string fileName = name.Name + ".dll";

            Assembly? TryLoad(string? path)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                try { return context.LoadFromAssemblyPath(Path.GetFullPath(path)); }
                catch { return null; }
            }

            foreach (var dir in _bindgenProbeDirs)
            {
                var hit = TryLoad(Path.Combine(dir, fileName));
                if (hit != null) return hit;
            }
            if (_bindgenDepsMap.TryGetValue(name.Name, out var depsPath))
            {
                var hit = TryLoad(depsPath);
                if (hit != null) return hit;
            }
            return TryLoad(FindBindgenNuGetCandidate(name));
        }

        private static string NuGetCacheRoot()
            => Environment.GetEnvironmentVariable("NUGET_PACKAGES")
               ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        private static void LoadBindgenDepsMap(string depsPath, string baseDir)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(depsPath));
                if (!doc.RootElement.TryGetProperty("targets", out var targets)) return;
                string nugetRoot = NuGetCacheRoot();
                foreach (var target in targets.EnumerateObject())
                {
                    foreach (var library in target.Value.EnumerateObject())
                    {
                        int slash = library.Name.LastIndexOf('/');
                        if (slash <= 0) continue;
                        string id = library.Name[..slash];
                        string version = library.Name[(slash + 1)..];
                        if (!library.Value.TryGetProperty("runtime", out var runtime)) continue;
                        foreach (var asset in runtime.EnumerateObject())
                        {
                            string rel = asset.Name.Replace('\\', '/');
                            if (!rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                            string simple = Path.GetFileNameWithoutExtension(rel);
                            string localRel = rel.Replace('/', Path.DirectorySeparatorChar);
                            string[] candidates =
                            {
                                Path.Combine(baseDir, localRel),
                                Path.Combine(nugetRoot, id.ToLowerInvariant(), version, localRel),
                            };
                            foreach (var candidate in candidates)
                            {
                                if (File.Exists(candidate) && !_bindgenDepsMap.ContainsKey(simple))
                                    _bindgenDepsMap[simple] = candidate;
                            }
                        }
                    }
                }
            }
            catch { /* a malformed deps.json must not break bindgen */ }
        }

        private static string? FindBindgenNuGetCandidate(AssemblyName name)
        {
            try
            {
                string pkgDir = Path.Combine(NuGetCacheRoot(), name.Name!.ToLowerInvariant());
                if (!Directory.Exists(pkgDir)) return null;
                string fileName = name.Name + ".dll";
                string wantedVersion = name.Version != null
                    ? $"{name.Version.Major}.{name.Version.Minor}.{name.Version.Build}"
                    : "";
                string? best = null;
                int bestScore = -1;
                foreach (var file in Directory.EnumerateFiles(pkgDir, fileName, SearchOption.AllDirectories))
                {
                    var parts = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    int libIndex = Array.IndexOf(parts, "lib");
                    if (libIndex < 0 || libIndex + 1 >= parts.Length) continue;
                    string tfm = parts[libIndex + 1];
                    int score = tfm switch
                    {
                        "net10.0" => 100,
                        "net9.0" => 90,
                        "net8.0" => 80,
                        "net7.0" => 70,
                        "net6.0" => 60,
                        "netstandard2.1" => 50,
                        "netstandard2.0" => 40,
                        _ => tfm.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? 30 : 10,
                    };
                    // parts[libIndex - 1] is the package version directory.
                    if (wantedVersion.Length > 0 && libIndex >= 1
                        && string.Equals(parts[libIndex - 1], wantedVersion, StringComparison.OrdinalIgnoreCase))
                        score += 1000;
                    if (score > bestScore) { bestScore = score; best = file; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>Collects [ClassBinding] module names (and type names) from an
        /// assembly so bindgen can reserve them — the bound facade owns the name.</summary>
        private static void CollectBindingNames(System.Reflection.Assembly asm, HashSet<string> reserved)
        {
            foreach (var type in Contract.Compiler.StandardLibrary.TypeLoader.GetLoadableTypes(asm))
            {
                foreach (var attr in type.GetCustomAttributesData())
                {
                    if (!attr.AttributeType.Name.Equals("ClassBindingAttribute", StringComparison.OrdinalIgnoreCase)) continue;
                    if (attr.ConstructorArguments.Count > 0
                        && attr.ConstructorArguments[0].Value is string name
                        && !string.IsNullOrEmpty(name))
                        reserved.Add(name);
                    reserved.Add(type.FullName ?? type.Name);
                }
            }
        }

        /// <summary>
        /// Builds a project (or solution of sub-projects) and packs every resulting
        /// .orbt module into a single .coi package. Namespaces in the manifest are
        /// derived from each project's Namespace field (falling back to its name).
        /// </summary>
        static int PackProject(string settingsPath, List<string> binds, string? output)
        {
            Contract.Compiler.ContractProject? project;
            try { project = Contract.Compiler.ContractProject.Load(settingsPath); }
            catch (FormatException ex) { Error(ex.Message); return 1; }
            if (project == null)
            {
                Error($"No project found at: {settingsPath}");
                return 1;
            }

            if (!EnsureNuGetRestoredTree(project)) return 1;

            string version = project.Version ?? "1.0.0";
            string outFile = output ?? $"{project.Name}.coi";
            // One namespace can span several modules (e.g. every ObjektRT.std
            // sub-module), so each namespace maps to a list of modules.
            var namespaces = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string> moduleFiles;

            // A project being packed may itself consume installed .coi packages;
            // register their namespace maps so its imports resolve while building.
            RegisterPackageImports(project.RootPath);

            try
            {
                if (project.Projects is { Count: > 0 })
                {
                    // Solution: build sub-projects in dependency order and pack each module.
                    var result = Contract.Compiler.SolutionBuilder.Build(project, false, null);
                    if (!result.Success)
                    {
                        foreach (var res in result.Projects.Where(p => !p.Success))
                            Error($"Project '{res.Project.Name}' failed to build.");
                        Error("Solution build failed.");
                        return 1;
                    }

                    moduleFiles = new List<string>();
                    foreach (var res in result.Projects)
                    {
                        moduleFiles.Add(res.OutputPath);
                        string key = res.Project.Namespace ?? res.Project.Name;
                        if (string.IsNullOrEmpty(key)) continue;
                        if (!namespaces.TryGetValue(key, out var list))
                        {
                            list = new List<string>();
                            namespaces[key] = list;
                        }
                        string baseName = Path.GetFileName(res.OutputPath);
                        if (!list.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                            list.Add(baseName);
                        // A module under ObjektRT.std.Generics is addressable
                        // from every ancestor prefix too: `import ObjektRT.std;`
                        // aggregates the whole compiled subtree (one import
                        // brings in Debugging, Generics, Memory, Security, …).
                        foreach (var parent in NamespaceAncestors(key))
                        {
                            if (!namespaces.TryGetValue(parent, out var plist))
                            {
                                plist = new List<string>();
                                namespaces[parent] = plist;
                            }
                            if (!plist.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                                plist.Add(baseName);
                        }
                    }
                }
                else
                {
                    // Single project (Main and/or Sources): build one module.
                    string outDir = project.OutputPath ?? Path.Combine(project.RootPath!, project.Output ?? "bin");
                    Directory.CreateDirectory(outDir);
                    string module = BuildProjectModule(project, outDir);
                    moduleFiles = new List<string> { module };
                    string key = project.Namespace ?? project.Name;
                    if (!string.IsNullOrEmpty(key))
                        namespaces[key] = new List<string> { Path.GetFileName(module) };
                }

                CoiSupport.Pack(project.Name, version, moduleFiles,
                    binds.Count > 0 ? binds : null, namespaces, outFile);
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return 1;
            }

            Console.WriteLine($"Wrote {Path.GetFullPath(outFile)}");
            return 0;
        }

        /// <summary>Every dotted ancestor prefix of a namespace
        /// (<c>ObjektRT.std.Generics</c> → <c>ObjektRT</c>, <c>ObjektRT.std</c>).</summary>
        static IEnumerable<string> NamespaceAncestors(string ns)
        {
            var parts = ns.Split('.');
            for (int i = 1; i < parts.Length; i++)
                yield return string.Join(".", parts, 0, i);
        }

        /// <summary>
        /// Builds a single project (library or executable) to a binary .orbt module
        /// in <paramref name="outDir"/> using the compiler pipeline directly. Returns
        /// the output module path.
        /// </summary>
        static string BuildProjectModule(Contract.Compiler.ContractProject project, string outDir)
        {
            if (!EnsureNuGetRestoredTree(project)) throw new InvalidOperationException("NuGet restore failed.");
            PreloadNuGetAssemblies(project.RootPath);

            var diagnostics = new Contract.Compiler.Diagnostics.DiagnosticBag();
            var symbolTable = new Contract.Compiler.StandardLibrary.SymbolTable();
            Contract.Compiler.StandardLibrary.StdlibCatalog.RegisterInto(symbolTable);

            bool hasMain = project.MainPath != null && File.Exists(project.MainPath);
            var driver = new Contract.Compiler.CompilerDriver(diagnostics);
            Contract.Compiler.AST.Program program;

            if (hasMain && project.Sources is { Count: > 0 })
            {
                var sourceFiles = new List<string>();
                foreach (var pattern in project.Sources)
                    sourceFiles.AddRange(ExpandGlob(project.RootPath!, pattern)
                        .Where(f => f.EndsWith(".ct", StringComparison.OrdinalIgnoreCase)));
                program = driver.Compile(project.MainPath!, sourceFiles);
            }
            else if (hasMain)
            {
                program = driver.Compile(project.MainPath!);
            }
            else if (project.Sources is { Count: > 0 })
            {
                var sourceFiles = new List<string>();
                foreach (var pattern in project.Sources)
                    sourceFiles.AddRange(ExpandGlob(project.RootPath!, pattern)
                        .Where(f => f.EndsWith(".ct", StringComparison.OrdinalIgnoreCase)));
                if (sourceFiles.Count == 0)
                    throw new InvalidOperationException("No source files matched the Sources globs.");
                program = driver.Compile(sourceFiles, project.RootPath!);
            }
            else
            {
                throw new InvalidOperationException($"Project '{project.Name}' has no main file and no Sources.");
            }

            // Assembly-link: <AssemblyRef(...)> in sources + project LinkAssemblies.
            Contract.Compiler.ClrReferenceLoader.LinkFromProgram(
                program, hasMain ? project.MainPath : project.RootPath,
                ResolveProjectLinks(project, project.RootPath), diagnostics,
                symbolTable.GetBoundClasses());

            if (diagnostics.HasErrors)
            {
                diagnostics.ReportToConsole();
                throw new InvalidOperationException("Compilation failed.");
            }
            diagnostics.ReportWarningsToConsole();

            var analyzer = new Contract.Compiler.Semantics.SemanticAnalyzer(symbolTable, diagnostics,
                hasMain ? project.MainPath : null, project.IsExecutable);
            analyzer.Analyze(program);
            if (diagnostics.HasErrors)
            {
                diagnostics.ReportToConsole();
                throw new InvalidOperationException("Analysis failed.");
            }

            var codegen = new Contract.Compiler.CodeGen.IRCodeGenerator(diagnostics);
            codegen.Generate(program);
            if (diagnostics.HasErrors)
            {
                diagnostics.ReportToConsole();
                throw new InvalidOperationException("Code generation failed.");
            }

            string? ir = codegen.GetIRText();
            if (ir == null)
            {
                diagnostics.ReportToConsole();
                throw new InvalidOperationException("No IR was produced.");
            }

            Directory.CreateDirectory(outDir);
            string outputBase = project.Name ?? (hasMain ? Path.GetFileNameWithoutExtension(project.Main) : "lib");
            string outFile = Path.Combine(outDir, outputBase + ".orbt");

            var module = ObjektRT.Core.Parsing.OilFileReader.ParseString(ir);
            var bytes = new ObjektRT.Core.Serialization.ORBTWriter().WriteModule(module);
            File.WriteAllBytes(outFile, bytes);

            Console.WriteLine($"[{project.Type}] {project.Name} → {outFile}");
            return outFile;
        }

        /// <summary>
        /// Registers the import roots and compiled-namespace maps of every
        /// installed .coi package so <c>import SomeNs;</c> resolves to the
        /// package's compiled modules. Call after install and before compiling.
        /// </summary>
        static void RegisterPackageImports(string projectRoot)
        {
            CoiSupport.RegisterPackageImportRoots(projectRoot);
        }

        /// <summary>Walks up from <paramref name="startDir"/> to find the nearest
        /// directory containing a contract.ctproj, or null.</summary>
        static string? FindProjectRoot(string? startDir)
        {
            string? dir = startDir;
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir, Contract.Compiler.ContractProject.FileName)))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        /// <summary>
        /// Loads every binding assembly auto-provided by installed .coi packages
        /// into the current AppDomain, so their [ClassBinding] types are visible
        /// for compile-time validation and runtime dispatch without --bind.
        /// </summary>
        static List<System.Reflection.Assembly> LoadPackageBindingAssemblies(string projectRoot)
        {
            var asms = new List<System.Reflection.Assembly>();
            foreach (var dll in CoiSupport.InstalledBindingAssemblies(projectRoot))
            {
                try { asms.Add(System.Reflection.Assembly.LoadFrom(dll)); }
                catch { /* skip unresolvable */ }
            }
            return asms;
        }

        // ── Project management ──────────────────────────────────────────

        /// <summary>Routes `ccl project add|remove|list` subcommands.</summary>
        static int ProjectCommand(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl project <command>");
                Console.WriteLine();
                Console.WriteLine("Commands:");
                Console.WriteLine("  ccl project add <path>      Add a sub-project to the solution");
                Console.WriteLine("  ccl project remove <name>   Remove a sub-project from the solution");
                Console.WriteLine("  ccl project list            List sub-projects in the solution");
                return 0;
            }

            return args[0] switch
            {
                "add"    => ProjectAdd(args.Skip(1).ToArray()),
                "remove" => ProjectRemove(args.Skip(1).ToArray()),
                "list"   => ProjectList(args.Skip(1).ToArray()),
                _        => ErrorReturn($"Unknown project command: {args[0]}")
            };
        }

        /// <summary>Adds a sub-project: `ccl project add <path-to-ctproj-dir>`.</summary>
        static int ProjectAdd(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl project add <path>");
                Console.WriteLine();
                Console.WriteLine("Adds a sub-project to the Projects array in the current solution ctproj.");
                Console.WriteLine("The path should point to a directory containing a contract.ctproj, or a .ctproj file.");
                Console.WriteLine();
                Console.WriteLine("Examples:");
                Console.WriteLine("  ccl project add ../LibB              Add a sibling project");
                Console.WriteLine("  ccl project add libs/collections    Add a nested project");
                return 0;
            }

            string inputPath = args[0];
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            if (project == null)
            {
                Error($"No project found — '{Contract.Compiler.ContractProject.FileName}' not found in {Directory.GetCurrentDirectory()}.");
                return 1;
            }

            // Resolve the target: a directory → its settings file (contract.ctproj,
            // or any *.ctproj / the explicit file when given).
            string targetPath = Contract.Compiler.ImportResolver.NormalizeAbsolutePath(inputPath);
            if (Directory.Exists(targetPath))
                targetPath = Contract.Compiler.ContractProject.ResolveSettingsFile(targetPath)
                    ?? Path.Combine(targetPath, Contract.Compiler.ContractProject.FileName);

            if (!File.Exists(targetPath))
            {
                Error($"No contract.ctproj found at: {targetPath}");
                return 1;
            }

            // Verify it loads as a valid project
            var subProject = Contract.Compiler.ContractProject.Load(targetPath);
            if (subProject == null)
            {
                Error($"Invalid project file: {targetPath}");
                return 1;
            }

            // Compute relative path from the root project to the sub-project
            string rootDir = project.RootPath!;
            string subDir = Path.GetDirectoryName(targetPath)!;
            string relativePath = GetRelativePath(rootDir, subDir)
                .Replace(Path.DirectorySeparatorChar, '/');

            // Initialize Projects array if needed
            project.Projects ??= new();

            // Check for duplicates
            if (project.Projects.Any(p => p.Replace('\\', '/').Equals(relativePath, StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine($"Project already in solution: {relativePath}");
                return 0;
            }

            project.Projects.Add(relativePath);
            project.Save(rootDir);

            string subName = subProject.Name ?? Path.GetFileName(subDir);
            Console.WriteLine($"Added {subName} ({relativePath}) to {project.Name}");
            return 0;
        }

        /// <summary>Removes a sub-project: `ccl project remove <name>`.</summary>
        static int ProjectRemove(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: ccl project remove <name>");
                Console.WriteLine();
                Console.WriteLine("Removes a sub-project from the Projects array by name or path.");
                return 0;
            }

            string target = args[0];
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            if (project == null)
            {
                Error($"No project found — '{Contract.Compiler.ContractProject.FileName}' not found in {Directory.GetCurrentDirectory()}.");
                return 1;
            }

            if (project.Projects == null || project.Projects.Count == 0)
            {
                Error("This solution has no sub-projects (no Projects array in ctproj).");
                return 1;
            }

            // Try to find by name (load each sub-project and match Name)
            // or by path substring
            int idx = -1;
            for (int i = 0; i < project.Projects.Count; i++)
            {
                string rel = project.Projects[i];
                string normalizedRel = rel.Replace('/', Path.DirectorySeparatorChar);
                string absPath = Path.Combine(project.RootPath!, normalizedRel);

                string absCtproj;
                if (Directory.Exists(absPath))
                    absCtproj = Contract.Compiler.ContractProject.ResolveSettingsFile(absPath)
                        ?? Path.Combine(absPath, Contract.Compiler.ContractProject.FileName);
                else
                    absCtproj = absPath;

                if (File.Exists(absCtproj))
                {
                    var sub = Contract.Compiler.ContractProject.Load(absCtproj);
                    if (sub != null && sub.Name.Equals(target, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }

                // Also match by path
                if (rel.Replace('\\', '/').Equals(target.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                    || rel.Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                }
            }

            if (idx < 0)
            {
                Error($"Sub-project '{target}' not found in solution.");
                return 1;
            }

            string removed = project.Projects[idx];
            project.Projects.RemoveAt(idx);
            project.Save(project.RootPath!);
            Console.WriteLine($"Removed {removed} from {project.Name}");
            return 0;
        }

        /// <summary>Lists sub-projects: `ccl project list`.</summary>
        static int ProjectList(string[] args)
        {
            Contract.Compiler.ContractProject? project = null;
            try { project = Contract.Compiler.ContractProject.Load(Directory.GetCurrentDirectory()); }
            catch (FormatException ex) { Error(ex.Message); return 1; }

            if (project == null)
            {
                Error($"No project found — '{Contract.Compiler.ContractProject.FileName}' not found in {Directory.GetCurrentDirectory()}.");
                return 1;
            }

            if (project.Projects == null || project.Projects.Count == 0)
            {
                Console.WriteLine("No sub-projects. Use `ccl project add <path>` to add one.");
                return 0;
            }

            Console.WriteLine($"Sub-projects in {project.Name}:");
            foreach (var rel in project.Projects)
            {
                // rel can be "LibB/contract.ctproj" or "LibB"
                string normalizedRel = rel.Replace('/', Path.DirectorySeparatorChar);
                string absPath = Path.Combine(project.RootPath!, normalizedRel);

                // If it's a directory, look for the settings file (contract.ctproj or any *.ctproj)
                string absCtproj;
                if (Directory.Exists(absPath))
                    absCtproj = Contract.Compiler.ContractProject.ResolveSettingsFile(absPath)
                        ?? Path.Combine(absPath, Contract.Compiler.ContractProject.FileName);
                else
                    absCtproj = absPath;

                string absDir = Path.GetDirectoryName(absCtproj)!;
                string name = Path.GetFileName(absDir);
                string type = "?";

                if (File.Exists(absCtproj))
                {
                    var sub = Contract.Compiler.ContractProject.Load(absCtproj);
                    if (sub != null)
                    {
                        name = sub.Name ?? name;
                        type = sub.Type ?? "exe";
                    }
                }

                Console.WriteLine($"  {name} [{type}] — {rel}");
            }

            return 0;
        }

        /// <summary>Computes a relative path from <paramref name="from"/> to <paramref name="to"/>.</summary>
        private static string GetRelativePath(string from, string to)
        {
            from = Path.GetFullPath(from);
            to = Path.GetFullPath(to);

            var fromUri = new Uri(from.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
            var toUri = new Uri(to);

            string relative = Uri.UnescapeDataString(fromUri.MakeRelativeUri(toUri).ToString())
                .Replace('/', Path.DirectorySeparatorChar);

            return relative;
        }

        /// <summary>Template help: `ccl template`.</summary>
        static void TemplateHelp()
        {
            Console.WriteLine("Template commands:");
            Console.WriteLine("  ccl template install <path> [--name name]    Install a template");
            Console.WriteLine("  ccl template list                             List installed templates");
            Console.WriteLine();
            Console.WriteLine("Templates are stored in ~/.purr/templates/<name>/ and can be used with:");
            Console.WriteLine("  ccl new mygame --template mygame");
            Console.WriteLine("  vcsdk build --template mygame MyGame -o games/MyGame.v12pak");
            Console.WriteLine();
            Console.WriteLine("The template's contract.ctproj defines Name, Type, placeholders ({{ProjectName}}), etc.");
        }

        /// <summary>Install a project template: `ccl template install <path> [--name name]`.</summary>
        static int TemplateInstall(string[] args)
        {
            string? specifiedName = null;
            List<string> positional = new();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--name":
                        if (++i >= args.Length) { Error("--name requires a template name"); return 1; }
                        specifiedName = args[i];
                        break;
                    case "-h" or "--help": TemplateHelp(); return 0;
                    default:
                        if (!args[i].StartsWith('-'))
                            positional.Add(args[i]);
                        break;
                }
            }

            if (positional.Count == 0)
            {
                Error("Missing template path. Usage: ccl template install <path> [--name name]");
                return 1;
            }

            string sourcePath = Path.GetFullPath(positional[0]);
            if (!Directory.Exists(sourcePath))
            {
                Error($"Directory not found: '{positional[0]}'");
                return 1;
            }

            string name = !string.IsNullOrEmpty(specifiedName) ? specifiedName : Path.GetFileName(sourcePath);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var templateDir = Path.Join(home, ".purr", "templates", name);

            if (Directory.Exists(templateDir))
            {
                Error($"Template '{name}' already exists at '{templateDir}'. Use --name to choose another name.");
                return 1;
            }

            Directory.CreateDirectory(Path.Join(home, ".purr", "templates"));
            Directory.CreateDirectory(templateDir);
            foreach (var srcFile in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                var relPath = Path.GetRelativePath(sourcePath, srcFile);
                var destFile = Path.Join(templateDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                File.Copy(srcFile, destFile, true);
            }

            Console.WriteLine($"Installed template '{name}' → {templateDir}");
            Console.WriteLine($"  Use: ccl new MyGame --template {name}");
            return 0;
        }

        /// <summary>List installed templates: `ccl template list`.</summary>
        static int TemplateList(string[] args)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var templatesDir = Path.Join(home, ".purr", "templates");

            if (!Directory.Exists(templatesDir))
            {
                Console.WriteLine("No templates installed. Use `ccl template install <path>` to install one.");
                return 0;
            }

            Console.WriteLine($"Installed templates ({Directory.GetDirectories(templatesDir).Length}):");
            foreach (var dir in Directory.GetDirectories(templatesDir).OrderBy(d => d))
            {
                var name = Path.GetFileName(dir);
                var ctProj = Path.Join(dir, Contract.Compiler.ContractProject.FileName);
                if (File.Exists(ctProj))
                {
                    var proj = Contract.Compiler.ContractProject.Load(ctProj);
                    if (proj != null)
                        Console.WriteLine($"  {name,-30} [{proj.Type}] {proj.Name} — {(proj.Description ?? "")}");
                    else
                        Console.WriteLine($"  {name,-30} [?] (malformed ctproj)");
                }
                else
                {
                    Console.WriteLine($"  {name,-30} [] (no contract.ctproj)");
                }
            }
            return 0;
        }

        /// <summary>Launches the DAP debug server: `ccl debug [file.ct]`.</summary>
        static int DebugProject(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "-h" or "--help")
                {
                    Console.WriteLine("Usage: ccl debug [file.ct]");
                    Console.WriteLine();
                    Console.WriteLine("Launches the Debug Adapter Protocol (DAP) server over stdin/stdout.");
                    Console.WriteLine("Intended to be launched by VSCode's launch.json configuration.");
                    return 0;
                }
            }

            var stdout = Console.OpenStandardOutput();
            var stdin = Console.OpenStandardInput();
            Console.SetOut(Console.Error);

            ObjectRT.Dap.DapLog.Write(
                $"ccl debug started: args=[{string.Join(" ", args)}] cwd={Directory.GetCurrentDirectory()} version={typeof(Program).Assembly.GetName().Version} dll={typeof(Program).Assembly.Location}");
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                ObjectRT.Dap.DapLog.Write($"FATAL unhandled: {e.ExceptionObject}");

            var server = new ObjectRT.Dap.DapServer(stdin, stdout, new Contract.LanguageServer.Dap.ContractDapLoader());
            server.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
    }
}
