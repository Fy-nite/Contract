using System.Reflection;
using Contract.Compiler.StandardLibrary;
using ObjektRT.Core.Attributes;
using ObjektRT.Core.Model;
using ObjektRT.Core.Parsing;
using ObjektRT.Core.Serialization;
using ObjectRT.Abstractions;
using ObjectRT.Runtime;
using ObjectRT.Runtime.Reflection;

namespace Contract.Runtime;

/// <summary>
/// The Contract language runtime host.
///
/// This is the *Contract-specific* runtime: it wraps the generic
/// <see cref="ObjectRT.Runtime.Runtime"/> and pre-registers the standard
/// library bindings. The stdlib implementations themselves live in the
/// generic <c>ObjektRT.Stdlib</c> project (registered under both their
/// qualified and short names); custom host bindings (game engines,
/// scripting APIs, whatever) register through <see cref="RegisterBinding"/>
/// and stay out of the stdlib too.
/// </summary>
public class ContractRuntime : IHostedRuntime
{
    private readonly ObjectRT.Runtime.Runtime _runtime;

    /// <summary>The underlying ObjectRT runtime (for advanced use: JIT mode, resolvers, etc.).</summary>
    public ObjectRT.Runtime.Runtime Inner => _runtime;

    /// <summary>Creates a runtime with the standard library pre-registered.</summary>
    public ContractRuntime()
    {
        _runtime = new ObjectRT.Runtime.Runtime();
        _runtime.ClrResolver.LambdaInvoker = (handle, args) => _runtime.InvokeDelegate(handle, args);
        RegisterDefaultBindings();
    }

    /// <summary>Creates a runtime wrapping an existing ObjectRT runtime.</summary>
    public ContractRuntime(ObjectRT.Runtime.Runtime inner)
    {
        _runtime = inner;
        _runtime.ClrResolver.LambdaInvoker = (handle, args) => _runtime.InvokeDelegate(handle, args);
        RegisterDefaultBindings();
    }

    /// <summary>
    /// Directory of the .ct source file. Used to resolve project-local
    /// assemblies referenced by <c>&lt;ClrImport(..., Path: "Foo.dll")&gt;</c>.
    /// Propagated to the inner ObjectRT runtime.
    /// </summary>
    public string? SourceDir
    {
        get => _runtime.SourceDir;
        set => _runtime.SourceDir = value;
    }

    // â”€â”€ Standard library bindings â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Registers every binding in the standard library. The implementations
    /// live in the generic ObjektRT.Stdlib project and are auto-discovered
    /// via <c>[ClassBinding]</c> attributes on each type. Adding a new
    /// stdlib module requires only the attribute â€” no catalog update needed.
    /// </summary>
    public void RegisterDefaultBindings()
    {
        // Compile-time API binding (no-op at runtime; present so modules that
        // carry hook bodies still resolve their call targets).
        RegisterBinding("Compile", typeof(Contract.Compiler.CompileBinding));

        // Auto-discover stdlib types via [ClassBinding] attribute scanning.
        var stdlibAssembly = typeof(ObjektRT.Stdlib.System.IO).Assembly;
        foreach (var type in TypeLoader.GetLoadableTypes(stdlibAssembly))
        {
            var attr = type.GetCustomAttribute<ClassBindingAttribute>();
            if (attr != null)
                RegisterBinding(attr.Name, type);
        }
    }

    /// <summary>
    /// Registers a custom host binding: a static class whose public static
    /// methods become callable from Contract as <c>name.Method(args)</c>.
    /// Custom bindings are registered here so they never touch the generic
    /// runtime library.
    /// </summary>
    public void RegisterBinding(string name, Type type) => _runtime.RegisterClrType(name, type);

    /// <summary>
    /// Registers every class in an assembly annotated with
    /// <see cref="ObjektRT.Core.Attributes.ClassBindingAttribute"/>,
    /// keyed by the attribute's binding name. Useful for custom binding
    /// assemblies. Types whose dependencies are missing in this process are
    /// skipped (see <see cref="TypeLoader.GetLoadableTypes"/>).
    /// </summary>
    public void RegisterBindingAssembly(Assembly assembly)
    {
        foreach (var type in TypeLoader.GetLoadableTypes(assembly))
        {
            var attr = type.GetCustomAttribute<ClassBindingAttribute>();
            if (attr != null)
                RegisterBinding(attr.Name, type);
        }
    }

    /// <summary>
    /// Registers every public type of an assembly linked at compile time with
    /// the CLR reflection resolver, keyed by its full CLR name — the exact wire
    /// name emitted by assembly-link call sites (<c>Type.Method</c>). Pair this
    /// with passing the same assembly to
    /// <see cref="ContractCompiler"/>'s <c>linkedAssemblies</c>.
    /// </summary>
    public void RegisterLinkedAssembly(Assembly assembly)
    {
        foreach (var type in TypeLoader.GetLoadableTypes(assembly))
        {
            if (!type.IsPublic || type.IsNested || type.IsGenericTypeDefinition) continue;
            var name = type.FullName;
            if (string.IsNullOrEmpty(name)) continue;

            // Never shadow an explicitly-registered binding (a [ClassBinding]
            // module name can coincide with a real CLR type's full name, e.g.
            // the engine's V12.Registry class vs the "V12.Registry" binding).
            if (!_runtime.ClrResolver.GetRegisteredTypes().ContainsKey(name!))
                _runtime.ClrResolver.RegisterType(name!, type);
            if (!_runtime.ClrResolver.GetRegisteredTypes().ContainsKey(type.Name))
                _runtime.ClrResolver.RegisterType(type.Name, type);
        }
    }

    // â”€â”€ Module loading â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Loads a compiled module file, detecting the format from the extension:
    /// <c>.orbt</c> â†’ binary, anything else (<c>.oil</c>/<c>.oir</c>) â†’ text.
    /// </summary>
    public ORBTModule LoadModuleFileAuto(string path)
    {
        DllImportResolver.AddSearchDirectory(Path.GetDirectoryName(path));
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".orbt"
            ? OrbtFileReader.ReadFile(path)
            : OilFileReader.ParseFile(path);
    }

    /// <summary>Loads a text module (<c>.oil</c>/<c>.oir</c>).</summary>
    public ORBTModule LoadTextModule(string oilSource) => OilFileReader.ParseString(oilSource);

    // â”€â”€ Running â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>Loads and runs a compiled module file, using its static Main as the entry.</summary>
    public object? RunModuleFile(string path)
    {
        var module = LoadModuleFileAuto(path);
        return RunModule(module);
    }

    /// <summary>
    /// Loads an already-parsed module into the VM (compiles it for execution).
    /// <see cref="RunModule"/> does load+run in one step; use this with
    /// <see cref="CallMethod{T}"/> when running an explicit entry point.
    /// </summary>
    public void LoadModule(ORBTModule module) => _runtime.LoadModule(module);

    /// <summary>Loads and runs a module, then returns the entry method's result.</summary>
    public object? RunModule(ORBTModule module)
        => RunModule(module, null);

    /// <summary>
    /// Loads and runs a module, then returns the entry method's result. If the
    /// entry declares a C#-style <c>Main(string[] args)</c> parameter, the
    /// command-line arguments are passed through; otherwise they're ignored.
    /// </summary>
    public object? RunModule(ORBTModule module, string[]? args)
    {
        PrepareModule(module);
        _runtime.LoadModule(module);
        var entry = FindEntry(module);
        if (entry == null)
            throw new InvalidOperationException("No entry point (class with static method Main) found.");
        return _runtime.CallMethod<object?>(entry, EntryTakesArgs(module)
            ? new object?[] { args ?? Array.Empty<string>() }
            : Array.Empty<object?>());
    }

    /// <summary>True when the static Main entry declares a parameter (C#-style <c>Main(string[] args)</c>).</summary>
    private static bool EntryTakesArgs(ORBTModule module)
    {
        foreach (var t in module.Types)
        {
            foreach (var m in t.Methods)
            {
                if (module.Resolve(m.NameIndex) == "Main")
                    return m.ParamCount > 0;
            }
        }
        return false;
    }

    /// <summary>
    /// Prepares a loaded module for execution. Registers CLR types referenced
    /// by <c>&lt;ClrImport("System.Math")&gt;</c> facades with the runtime's
    /// reflection resolver (so they link without a host-side
    /// <c>[ClassBinding]</c> wrapper) and scans <c>&lt;DllImport("x.dll")&gt;</c>
    /// classes so their P/Invoke bridges are generated on first call. Idempotent â€”
    /// call it before <c>CallMethod</c>/<c>RunModule</c> when running a module
    /// with an explicit entry point.
    /// </summary>
    public void PrepareModule(ORBTModule module)
    {
        RegisterClrImports(module);
        RegisterAssemblyRefs(module);
        _runtime.DllResolver.ScanModule(module, null);
    }

    /// <summary>
    /// Scans module metadata for <c>@AssemblyRef</c> annotations (emitted from
    /// <c>&lt;AssemblyRef("...")&gt;</c>) and registers each referenced assembly
    /// with the CLR resolver, so scripts that linked an assembly at compile time
    /// dispatch to it at runtime without a separate <c>--link</c>.
    /// </summary>
    private void RegisterAssemblyRefs(ORBTModule module)
    {
        foreach (var type in module.Types)
        {
            foreach (var attr in type.Attributes)
            {
                if (!module.Resolve(attr.NameIndex).Equals("AssemblyRef", System.StringComparison.OrdinalIgnoreCase))
                    continue;
                if (attr.ArgIndices.Count == 0) continue;

                // Named args arrive either single-encoded ("@Path=x.dll") or
                // tokenized ("@Path", "=", "x.dll") — handle both, and never
                // let the bare "=" separator token become the spec.
                string spec = "";
                var argList = attr.ArgIndices.Select(idx => module.Resolve(idx)).ToList();
                for (int ai = 0; ai < argList.Count; ai++)
                {
                    var arg = argList[ai];
                    if (arg.StartsWith("@Path=", System.StringComparison.Ordinal))
                        spec = arg["@Path=".Length..];
                    else if (arg.StartsWith("@Name=", System.StringComparison.Ordinal))
                        spec = arg["@Name=".Length..];
                    else if ((arg.Equals("@Path", System.StringComparison.OrdinalIgnoreCase)
                              || arg.Equals("@Name", System.StringComparison.OrdinalIgnoreCase))
                             && ai + 2 < argList.Count
                             && argList[ai + 1] == "=")
                        spec = argList[ai + 2];
                    else if (!arg.StartsWith("@", System.StringComparison.Ordinal) && arg != "=")
                        spec = arg;
                    if (!string.IsNullOrEmpty(spec)) break;
                }
                if (spec.Length >= 2 && spec[0] == '"' && spec[^1] == '"')
                    spec = spec[1..^1];
                if (string.IsNullOrEmpty(spec)) continue;

                var asm = Contract.Compiler.ClrReferenceLoader.ResolveAssembly(spec, SourceDir);
                if (asm != null)
                    RegisterLinkedAssembly(asm);
            }
        }
    }

    /// <summary>
    /// Scans module metadata for <c>@ClrImport</c> class annotations and
    /// registers each resolvable CLR type with the
    /// <see cref="ObjectRT.Runtime.ClrNativeResolver"/>. Call sites emitted
    /// for <c>&lt;ClrImport&gt;</c> facades target <c>TypeName.Method</c>,
    /// which the reflection resolver then dispatches.
    ///
    /// Supports both positional (<c>&lt;ClrImport("System.Math")&gt;</c>) and
    /// named (<c>&lt;ClrImport(Type: "System.Math")&gt;</c>) argument forms.
    /// Named args are encoded as <c>@Key=Value</c> in the string pool.
    /// </summary>
    private void RegisterClrImports(ORBTModule module)
    {
        foreach (var type in module.Types)
        {
            foreach (var attr in type.Attributes)
            {
                var attrName = module.Resolve(attr.NameIndex);
                if (!attrName.Equals("ClrImport", System.StringComparison.OrdinalIgnoreCase)) continue;
                if (attr.ArgIndices.Count == 0) continue;

                // Extract the type name: either a plain positional arg
                // or a @Type= named arg. Named args may be stored as a
                // single encoded string ("@Type=System.IO.File") from ORBT
                // binary, or as separate tokens ("@Type", "=", "System.IO.File")
                // from OIL text parsing.
                string typeName = "";
                string? assemblyPath = null;
                var argList = attr.ArgIndices.Select(idx => module.Resolve(idx)).ToList();
                for (int ai = 0; ai < argList.Count; ai++)
                {
                    var arg = argList[ai];

                    // Single-encoded form: "@Type=System.IO.File"
                    if (arg.StartsWith("@Type=", System.StringComparison.Ordinal))
                    {
                        typeName = arg["@Type=".Length..];
                    }
                    else if (arg.StartsWith("@Path=", System.StringComparison.Ordinal))
                    {
                        assemblyPath = arg["@Path=".Length..];
                    }
                    // Separate-token form: "@Type", "=", "System.IO.File"
                    else if (arg.StartsWith("@", System.StringComparison.Ordinal)
                             && ai + 2 < argList.Count
                             && argList[ai + 1] == "=")
                    {
                        var key = arg[1..]; // strip @
                        var val = argList[ai + 2];
                        if (key.Equals("Type", System.StringComparison.OrdinalIgnoreCase))
                            typeName = val;
                        else if (key.Equals("Path", System.StringComparison.OrdinalIgnoreCase))
                            assemblyPath = val;
                        ai += 2; // skip '=' and value
                    }
                    // Positional argument (plain type name)
                    else if (string.IsNullOrEmpty(typeName))
                    {
                        typeName = arg;
                    }
                }

                if (typeName.Length >= 2 && typeName[0] == '"' && typeName[^1] == '"')
                    typeName = typeName[1..^1];
                if (string.IsNullOrEmpty(typeName)) continue;

                System.Type? clrType = null;

                string effectiveClr = typeName;
                // Handle generic ClassBinding style without tick: try adding tick variants
                if (!effectiveClr.Contains('`') && !effectiveClr.Contains('<'))
                {
                    // Try raw first, fallback will try tick; keep as is for now
                }
                else if (effectiveClr.Contains('<'))
                {
                    int lt = effectiveClr.IndexOf('<');
                    int gt = effectiveClr.LastIndexOf('>');
                    if (lt > 0 && gt > lt)
                    {
                        string b = effectiveClr[..lt].Trim();
                        string inner = effectiveClr[(lt+1)..gt].Trim();
                        int arity = inner.Length == 0 ? 0 : inner.Split(',').Length;
                        effectiveClr = b + "`" + arity;
                    }
                }

                if (assemblyPath != null)
                {
                    // Project-local assembly: resolve relative to source directory
                    var sourceDir = _runtime.SourceDir ?? System.Environment.CurrentDirectory;
                    var fullPath = System.IO.Path.Combine(sourceDir, assemblyPath);
                    if (assemblyPath.Length >= 2 && assemblyPath[0] == '"' && assemblyPath[^1] == '"')
                        fullPath = System.IO.Path.Combine(sourceDir, assemblyPath[1..^1]);
                    if (System.IO.File.Exists(fullPath))
                    {
                        try
                        {
                            var asm = System.Reflection.Assembly.LoadFrom(fullPath);
                            clrType = asm.GetType(effectiveClr) ?? asm.GetType(typeName);
                            if (clrType == null && !effectiveClr.Contains('`'))
                                for (int t = 1; t <= 4 && clrType == null; t++) clrType = asm.GetType(effectiveClr + "`" + t);
                        }
                        catch (System.Exception) { /* reported below */ }
                    }
                    // Compiled facades carry a bare/generated Path (V12.dll)
                    // that need not exist next to the running host. Fall back
                    // to the type if its assembly is already loaded (the V12
                    // host registers V12/V12.Basic and the renderer payload).
                    if (clrType == null)
                        clrType = ResolveClrWithFallback(effectiveClr) ?? ResolveClrWithFallback(typeName);
                }
                else
                {
                    clrType = ResolveClrWithFallback(effectiveClr) ?? ResolveClrWithFallback(typeName);
                }
                if (clrType == null && !effectiveClr.Contains('`'))
                {
                    for (int t = 1; t <= 4 && clrType == null; t++)
                        clrType = ResolveClrWithFallback(effectiveClr + "`" + t);
                }

                if (clrType == null)
                {
                    // Not an error by itself: bundles statically link every
                    // facade type, most of which a given host never loads.
                    // Types that are actually called fail at their call site
                    // with the qualified name, which is the actionable signal.
                    continue;
                }

                // Register under the CLR type name (what emitted call sites
                // target: System.Math.Abs) and under the facade contract's
                // wire name (so explicit entry points like `-m ClrMath.Abs`
                // resolve too).
                _runtime.ClrResolver.RegisterType(typeName, clrType);
                var className = module.Resolve(type.NameIndex);
                if (!string.Equals(className, typeName, StringComparison.OrdinalIgnoreCase))
                    _runtime.ClrResolver.RegisterType(className, clrType);
            }
        }
    }

    /// <summary>Calls an arbitrary module method by qualified name.</summary>
    public T CallMethod<T>(string qualifiedName, params object?[] args)
        => _runtime.CallMethod<T>(qualifiedName, args);

    /// <summary>
    /// Root a host-held VM object so the collector keeps it alive while a
    /// component or binding outside the interpreter owns the handle. Pair every
    /// call with <see cref="UnpinHandle"/> when the owner goes away.
    /// </summary>
    public void PinHandle(object? handle) => _runtime.PinObject(handle);

    /// <summary>Drop a root added by <see cref="PinHandle"/>.</summary>
    public void UnpinHandle(object? handle) => _runtime.UnpinObject(handle);

    /// <summary>Number of host-rooted VM objects. Diagnostics and leak tests.</summary>
    public int PinnedHandleCount => _runtime.PinnedObjectCount;

    /// <summary>
    /// Invokes a delegate value (a lambda passed to a host binding) with the
    /// given args. Safe to call from host callbacks â€” the delegate runs on a
    /// fresh interpreter sharing the module state, so it never disturbs the
    /// VM's current execution.
    /// </summary>
    public object? InvokeDelegate(object? handle, params object?[] args)
        => _runtime.InvokeDelegate(handle, args);

    private static System.Type? ResolveClrWithFallback(string name)
    {
        try { var t = System.Type.GetType(name); if (t != null) return t; } catch { }
        foreach (var sfx in new[] { ", System.Runtime", ", System.Private.CoreLib", ", mscorlib", ", System.Collections", ", netstandard" })
        {
            try { var t = System.Type.GetType(name + sfx); if (t != null) return t; } catch { }
        }
        foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
        {
            try { var t = asm.GetType(name); if (t != null) return t; } catch { }
        }
        return null;
    }

    /// <summary>Finds the qualified name of the static Main entry (e.g. "Program.Main").</summary>
    public static string? FindEntry(ORBTModule module)
    {
        foreach (var t in module.Types)
        {
            var name = $"{module.Resolve(t.NameIndex)}.Main";
            foreach (var m in t.Methods)
            {
                if (module.Resolve(m.NameIndex) == "Main")
                    return name;
            }
        }
        return null;
    }

    // â”€â”€ Reflection â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// C#-style reflection over the currently loaded module (types, methods,
    /// fields, attributes, inheritance) â€” or null when nothing is loaded yet.
    /// </summary>
    public ModuleReflector? Reflector => Inner.GetReflector();

    /// <summary>Builds a reflector over a module object without loading it.</summary>
    public static ModuleReflector ReflectModule(ORBTModule module) => new(module);

}
