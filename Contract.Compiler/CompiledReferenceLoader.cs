using System.Runtime.CompilerServices;
using Contract.Compiler.AST;

namespace Contract.Compiler;

/// <summary>
/// Shared logic for loading compiled module references (<c>.orbt</c>/<c>.oil</c>/<c>.oir</c>)
/// as DLL-style includes: parse the module into an IR AST, retain the raw body for
/// static linking, and synthesize Contract declarations so the analyzer can resolve
/// calls/fields/ctors. Used by both the command-line <see cref="CompilerDriver"/> and
/// the language server's in-memory <c>ProgramLoader</c>.
/// </summary>
public static class CompiledReferenceLoader
{
    /// <summary>True when a path is a compiled module reference rather than a .ct source file.</summary>
    public static bool IsCompiledReference(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".orbt" or ".oil" or ".oir";

    /// <summary>Parses a compiled module file into an IR module AST (binary or text).</summary>
    public static ObjektRT.Core.AST.ModuleNode ParseModule(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        ObjektRT.Core.Model.ORBTModule wire;
        if (ext == ".orbt")
        {
            wire = ObjektRT.Core.Serialization.OrbtFileReader.ReadFile(path);
        }
        else
        {
            wire = new ObjektRT.Core.Parsing.ObjectILParser(File.ReadAllText(path)).ParseModule();
        }
        return new ObjektRT.Core.Conversion.ModelToAstConverter().Convert(wire);
    }

    private sealed class SynthesizedModule
    {
        public List<ContractDeclaration> Contracts { get; } = new();
        public List<StructDeclaration> Structs { get; } = new();
        public List<EnumDeclaration> Enums { get; } = new();
    }

    // A parsed ModuleNode is immutable and cached by the driver; the synthesized
    // declarations derived from it are also identical across compilations, so
    // compute them once instead of walking every class/member on every keystroke.
    private static readonly ConditionalWeakTable<ObjektRT.Core.AST.ModuleNode, SynthesizedModule> s_synthesized =
        new();

    /// <summary>
    /// Records the module for static linking and synthesizes Contract declarations
    /// for its types into <paramref name="program"/>. Deduplicates modules by name.
    /// </summary>
    public static void Synthesize(ObjektRT.Core.AST.ModuleNode module, Program program)
    {
        if (program.ExternalModules.Any(m => m.Name == module.Name)) return;
        program.ExternalModules.Add(module);

        var syn = s_synthesized.GetValue(module, BuildSynthesizedModule);

        // Existing declarations in the host program win over synthesized ones
        // (same dedup rule the uncached path used while adding into `program`).
        var seenFullNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in program.Contracts) if (c.FullName != null) seenFullNames.Add(c.FullName);
        foreach (var s in program.Structs) if (s.FullName != null) seenFullNames.Add(s.FullName);
        foreach (var e in program.Enums) if (e.FullName != null) seenFullNames.Add(e.FullName);

        foreach (var en in syn.Enums)
        {
            if (seenFullNames.Add(en.FullName ?? en.Name))
                program.Enums.Add(en);
        }
        foreach (var contract in syn.Contracts)
        {
            if (!seenFullNames.Add(contract.FullName ?? contract.Name)) continue;
            // Per-compilation analysis state must not leak between reuses.
            contract.PendingAbstractMethods.Clear();
            program.Contracts.Add(contract);
        }
        foreach (var str in syn.Structs)
        {
            if (seenFullNames.Add(str.FullName ?? str.Name))
                program.Structs.Add(str);
        }
    }

    private static SynthesizedModule BuildSynthesizedModule(ObjektRT.Core.AST.ModuleNode module)
    {
        var temp = new Program(1, 1);
        SynthesizeExternalDeclarations(module, temp);
        var syn = new SynthesizedModule();
        syn.Contracts.AddRange(temp.Contracts);
        syn.Structs.AddRange(temp.Structs);
        syn.Enums.AddRange(temp.Enums);
        return syn;
    }

    /// <summary>
    /// Attributes recovered from a compiled module's type/method metadata.
    /// Synthetic compiler markers are unpacked: <c>@Attribute</c> marks the
    /// contract as an attribute type, <c>@Generic(T, ...)</c> restores type
    /// parameters, <c>@__FieldAttribute</c>/<c>@__ParameterAttribute</c> restore
    /// field/parameter attribute applications.
    /// </summary>
    private sealed class CompiledAttributeSet
    {
        public List<AttributeUsage> Usages { get; } = new();
        public bool IsAttributeType { get; set; }
        public List<string> GenericParameters { get; } = new();
        public List<string> MethodTypeParameters { get; } = new();
        public bool IsMonomorphized { get; set; }
        public Dictionary<string, List<AttributeUsage>> FieldAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<AttributeUsage>> ParameterAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static (List<string> Positional, Dictionary<string, string> Named) UnpackAttributeArgs(
        IEnumerable<string> rawTokens)
    {
        var tokens = rawTokens.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var positional = new List<string>();
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            if (tok.StartsWith("@", StringComparison.Ordinal) && tok.Length > 1)
            {
                int eq = tok.IndexOf('=');
                if (eq > 1)
                {
                    named[tok[1..eq]] = tok[(eq + 1)..];
                    continue;
                }
                string key = tok[1..];
                if (i + 2 < tokens.Count && tokens[i + 1] == "=")
                {
                    named[key] = tokens[i + 2];
                    i += 2;
                    continue;
                }
            }
            positional.Add(tok);
        }
        return (positional, named);
    }

    private static string Unquote(string raw)
    {
        string s = raw.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            s = s[1..^1];
        return s;
    }

    private static AttributeArgument MakeTypedArgument(string raw)
    {
        string text = raw.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            string inner = text[1..^1];
            var sb = new System.Text.StringBuilder(inner.Length);
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (c == '\\' && i + 1 < inner.Length)
                {
                    char n = inner[++i];
                    sb.Append(n switch
                    {
                        'n' => '\n', 'r' => '\r', 't' => '\t', '\\' => '\\', '"' => '"',
                        _ => n,
                    });
                }
                else sb.Append(c);
            }
            return new AttributeArgument(text, sb.ToString(), "string", 1, 1);
        }
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase)
            || text.Equals("false", StringComparison.OrdinalIgnoreCase))
            return new AttributeArgument(text, text.Equals("true", StringComparison.OrdinalIgnoreCase), "bool", 1, 1);
        if (text.Equals("null", StringComparison.OrdinalIgnoreCase))
            return new AttributeArgument(text, null, "null", 1, 1);
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int iv))
            return new AttributeArgument(text, iv, "int", 1, 1);
        if (long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long lv))
            return new AttributeArgument(text, lv, "long", 1, 1);
        if (double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double dv))
            return new AttributeArgument(text, dv, "float", 1, 1);
        return new AttributeArgument(text, text, "identifier", 1, 1);
    }

    private static AttributeUsage BuildCompiledUsage(string name, IEnumerable<string> positional,
        Dictionary<string, string> named, ObjektRT.Core.AST.AttributeNode? sourceNode)
    {
        var usage = new AttributeUsage(name.TrimStart('@'), sourceNode?.Location?.Line ?? 1,
            sourceNode?.Location?.Column ?? 1)
        {
            SourceFile = null,
        };
        foreach (var raw in positional)
        {
            string t = raw.Trim();
            if (t.Length == 0) continue;
            usage.Arguments.Add(t);
            usage.TypedArguments.Add(MakeTypedArgument(t));
        }
        foreach (var (key, value) in named)
        {
            usage.NamedArguments[key] = value;
            usage.TypedNamedArguments[key] = MakeTypedArgument(value);
        }
        return usage;
    }

    private static CompiledAttributeSet ReadCompiledAttributeSet(
        IEnumerable<ObjektRT.Core.AST.AttributeNode> nodes)
    {
        var set = new CompiledAttributeSet();
        foreach (var node in nodes)
        {
            var (positional, named) = UnpackAttributeArgs(node.Arguments);
            string name = node.Name.TrimStart('@');
            if (name.Equals("Attribute", StringComparison.OrdinalIgnoreCase))
            {
                set.IsAttributeType = true;
                continue;
            }
            if (name.Equals("Generic", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in positional)
                    set.GenericParameters.Add(Unquote(p));
                continue;
            }
            if (name.Equals("__TypeParameters", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in positional)
                    set.MethodTypeParameters.Add(Unquote(p));
                continue;
            }
            if (name.Equals("__Monomorphized", StringComparison.OrdinalIgnoreCase))
            {
                set.IsMonomorphized = true;
                continue;
            }
            if (name.Equals("__FieldAttribute", StringComparison.OrdinalIgnoreCase) && positional.Count >= 2)
            {
                string fieldName = Unquote(positional[0]);
                string attrName = Unquote(positional[1]);
                var usage = BuildCompiledUsage(attrName, positional.Skip(2), named, node);
                if (!set.FieldAttributes.TryGetValue(fieldName, out var list))
                    set.FieldAttributes[fieldName] = list = new();
                list.Add(usage);
                continue;
            }
            if (name.Equals("__ParameterAttribute", StringComparison.OrdinalIgnoreCase) && positional.Count >= 3)
            {
                string paramName = Unquote(positional[1]);
                string attrName = Unquote(positional[2]);
                var usage = BuildCompiledUsage(attrName, positional.Skip(3), named, node);
                if (!set.ParameterAttributes.TryGetValue(paramName, out var list))
                    set.ParameterAttributes[paramName] = list = new();
                list.Add(usage);
                continue;
            }
            set.Usages.Add(BuildCompiledUsage(name, positional, named, node));
        }
        return set;
    }

    private static void AttachParameterAttributes(IEnumerable<Parameter> parameters,
        CompiledAttributeSet attrSet)
    {
        foreach (var p in parameters)
        {
            if (attrSet.ParameterAttributes.TryGetValue(p.Name, out var attrs))
                p.Attributes.AddRange(attrs);
        }
    }

    /// <summary>
    /// Turns a compiled module's types into Contract AST declarations so the
    /// analyzer can resolve calls/fields/ctors and the codegen can emit
    /// qualified references. The bodies stay in the retained module.
    /// </summary>
    private static void SynthesizeExternalDeclarations(ObjektRT.Core.AST.ModuleNode module, Program program)
    {
        // The compiled wire format does not retain explicit generic-parameter
        // metadata; the parameter names survive only as the bare, unqualified
        // type strings referenced by a class's own members (e.g. `items: T[]`,
        // `value: V`). Pre-collect the short names of every type declared in
        // this module so we can tell a real type apart from a generic parameter
        // when reconstructing generic contracts below.
        var declaredTypeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in module.Classes) declaredTypeNames.Add(ShortName(c.Name));
        foreach (var s in module.Structs) declaredTypeNames.Add(ShortName(s.Name));
        foreach (var i in module.Interfaces) declaredTypeNames.Add(ShortName(i.Name));

        // Deduplication set: prevent adding types whose FullName already exists
        // in the merged program (handles packages that map one namespace to
        // multiple .orbt files containing overlapping classes).
        var seenFullNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in program.Contracts) if (c.FullName != null) seenFullNames.Add(c.FullName);
        foreach (var s in program.Structs) if (s.FullName != null) seenFullNames.Add(s.FullName);
        foreach (var e in program.Enums) if (e.FullName != null) seenFullNames.Add(e.FullName);

        foreach (var cls in module.Classes)
        {
            var (ns, shortName) = SplitQualifiedName(cls.Name);

            // Enum heuristic: a class with no base, ctors, or methods whose
            // fields are all static int32 — matches how enums are emitted.
            if (cls.BaseTypes.Count == 0
                && cls.Constructors.Count == 0
                && cls.Methods.Count == 0
                && cls.Fields.Count > 0
                && cls.Fields.All(f => f.IsStatic && f.FieldType.Name == "int32"))
            {
                var enumDecl = new EnumDeclaration(shortName, 1, 1) { Namespace = ns, IsExternal = true };
                var enumAttrs = ReadCompiledAttributeSet(cls.Attributes);
                enumDecl.Attributes.AddRange(enumAttrs.Usages);
                foreach (var f in cls.Fields)
                    enumDecl.Members.Add(f.Name);
                // Skip if this enum type was already synthesized from another module.
                if (!seenFullNames.Add(cls.Name)) continue;
                program.Enums.Add(enumDecl);
                continue;
            }

            var contract = new ContractDeclaration(shortName, 1, 1) { Namespace = ns, IsExternal = true };
            contract.BaseTypeName = cls.BaseTypes.Count > 0 ? cls.BaseTypes[0] : null;
            var attrSet = ReadCompiledAttributeSet(cls.Attributes);
            contract.IsAttributeType = attrSet.IsAttributeType;
            contract.Attributes.AddRange(attrSet.Usages);

            // Detect IL-level ShadowBinding (compile-time)
            foreach (var attr in cls.Attributes)
            {
                if (attr.Name.Equals("ShadowBinding", StringComparison.OrdinalIgnoreCase) && attr.Arguments.Count > 0)
                {
                    string sv = attr.Arguments[0].Trim();
                    if (sv.Length >= 2 && sv[0] == '"' && sv[^1] == '"') sv = sv[1..^1];
                    contract.IsShadowed = true;
                    contract.ShadowTarget = sv;
                    break;
                }
                // Also support fully qualified compile-time form via encoded named args not used here
            }

            // Detect IL-level ClrImport (compiled facade) so consumer codegen
            // dispatches calls/ctors/fields to the CLR type, exactly as it
            // does for source facades and assembly-linked contracts. Both
            // named-argument forms occur: OIL text conversion fills
            // NamedArguments, ORBT binary conversion leaves "@Type=..."
            // encoded in the positional argument list.
            foreach (var attr in cls.Attributes)
            {
                if (!attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase)) continue;
                string? clrType = null;
                if (attr.NamedArguments.TryGetValue("Type", out var namedType))
                    clrType = namedType;
                else
                {
                    // Both encodings occur in the wild: "@Type=Value" as one
                    // string, and the tokenized "@Type", "=", "Value" triple
                    // (the binary attribute conversion splits named args on
                    // '='). Treating the bare "=" token as the value was the
                    // bug — every facade call site dispatched to type "=".
                    var argList = attr.Arguments.Select(raw =>
                    {
                        string v = raw.Trim();
                        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1];
                        return v;
                    }).ToList();

                    for (int ai = 0; ai < argList.Count; ai++)
                    {
                        var arg = argList[ai];
                        if (arg.StartsWith("@Type=", StringComparison.OrdinalIgnoreCase))
                        {
                            clrType = arg["@Type=".Length..];
                            break;
                        }
                        if (arg.Equals("@Type", StringComparison.OrdinalIgnoreCase)
                            && ai + 2 < argList.Count
                            && argList[ai + 1] == "=")
                        {
                            clrType = argList[ai + 2];
                            break;
                        }
                        if (!arg.StartsWith("@", StringComparison.Ordinal)
                            && arg != "="
                            && clrType == null)
                        {
                            clrType = arg;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(clrType))
                {
                    string trimmed = clrType.Trim();
                    if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"') trimmed = trimmed[1..^1];
                    contract.ClrImportType = trimmed;
                }
                break;
            }

            // Reconstruct generic type parameters. A non-generic class yields an
            // empty list; a generic one (List<T>, Result<V,E>, …) gets the
            // parameter names back so the analyzer can (a) treat its members'
            // bare parameter references as in-scope and (b) register the type as
            // generic with the right arity.
            if (attrSet.GenericParameters.Count > 0)
            {
                foreach (var tp in attrSet.GenericParameters)
                    contract.TypeParameters.Add(tp);
            }
            else
            {
                foreach (var tp in ComputeGenericParameters(module, cls, declaredTypeNames))
                    contract.TypeParameters.Add(tp);
            }

            foreach (var f in cls.Fields)
            {
                var synthesizedField = new StructField(f.Name,
                    TypeDescriptor.Parse(WireToLanguageType(f.FieldType.Name)), 1, 1)
                {
                    IsStatic = f.IsStatic,
                };
                if (attrSet.FieldAttributes.TryGetValue(f.Name, out var fieldAttrs))
                    synthesizedField.Attributes.AddRange(fieldAttrs);
                contract.Fields.Add(synthesizedField);
            }
            foreach (var ctor in cls.Constructors)
            {
                var c = new ConstructorDeclaration(1, 1);
                var ctorAttrs = ReadCompiledAttributeSet(ctor.Attributes);
                c.Attributes.AddRange(ctorAttrs.Usages);
                foreach (var p in ctor.Parameters)
                {
                    // Instance methods carry an implicit `this` as the first
                    // parameter in the wire format (e.g. `this: object`); so do
                    // constructors. The Contract analyzer models `this` via the
                    // declaration, not as an explicit parameter, so skip it to
                    // keep call-site arity correct (`new Foo(3, 4)` is 2 args,
                    // not 3).
                    if (p.Name == "this")
                        continue;
                    c.Parameters.Add(new Parameter(p.Name, TypeDescriptor.Parse(WireToLanguageType(p.ParameterType.Name)), 1, 1));
                }
                AttachParameterAttributes(c.Parameters, ctorAttrs);
                contract.Constructors.Add(c);
            }
            foreach (var m in cls.Methods)
            {
                var methodAttrs = ReadCompiledAttributeSet(m.Attributes);
                if (methodAttrs.IsMonomorphized) continue;
                var fd = new FunctionDeclaration(m.Name, 1, 1)
                {
                    IsStatic = m.IsStatic,
                    IsInstance = !m.IsStatic,
                    ContractName = contract.FullName,
                    ReturnType = TypeDescriptor.Parse(WireToLanguageType(m.ReturnType.Name)),
                    Access = Contract.Compiler.AST.AccessModifier.Public,
                };
                fd.Attributes.AddRange(methodAttrs.Usages);
                foreach (var tp in methodAttrs.MethodTypeParameters)
                    fd.TypeParameters.Add(tp);
                bool isInstance = !m.IsStatic;
                foreach (var p in m.Parameters)
                {
                    // Instance methods carry an implicit `this` as the first
                    // parameter in the wire format (e.g. `this: object`).
                    // The Contract `FunctionDeclaration` models `this` via
                    // `IsInstance`, not as an explicit parameter, so skip it
                    // to keep call-site arity correct (`t.Name()` is 0 args,
                    // not 1).
                    if (isInstance && p.Name == "this")
                        continue;
                    fd.Parameters.Add(new Parameter(p.Name, TypeDescriptor.Parse(WireToLanguageType(p.ParameterType.Name)), 1, 1));
                }
                AttachParameterAttributes(fd.Parameters, methodAttrs);
                contract.Members.Add(fd);
            }

            // Reconstruct contract indexers from their synthesized accessor
            // methods (__idx_get_N / __idx_set_N). The wire format stores only
            // the accessor methods, so a compiled module's List<T>/Dict<K,V>
            // indexers are otherwise invisible to `xs[i]`, `[key] = value`
            // initializers, and callers that index a compiled contract.
            var accessorMethods = new Dictionary<int, (ObjektRT.Core.AST.MethodNode? Get, ObjektRT.Core.AST.MethodNode? Set)>();
            foreach (var m in cls.Methods)
            {
                int ordinal;
                if (m.Name.StartsWith("__idx_get_", StringComparison.Ordinal)
                    && int.TryParse(m.Name["__idx_get_".Length..], out ordinal))
                {
                    var cur = accessorMethods.TryGetValue(ordinal, out var existing) ? existing : (null, null);
                    accessorMethods[ordinal] = (m, cur.Item2);
                }
                else if (m.Name.StartsWith("__idx_set_", StringComparison.Ordinal)
                    && int.TryParse(m.Name["__idx_set_".Length..], out ordinal))
                {
                    var cur = accessorMethods.TryGetValue(ordinal, out var existing) ? existing : (null, null);
                    accessorMethods[ordinal] = (cur.Item1, m);
                }
            }
            foreach (var ordinal in accessorMethods.Keys.OrderBy(k => k))
            {
                var (getter, setter) = accessorMethods[ordinal];
                if (getter == null && setter == null) continue;
                var indexer = new IndexerDeclaration(1, 1)
                {
                    ContractName = contract.FullName,
                    Access = Contract.Compiler.AST.AccessModifier.Public,
                    GetterMethodName = getter?.Name ?? "",
                    SetterMethodName = setter?.Name ?? "",
                    GetterBody = getter != null ? new BlockStatement(1, 1) : null,
                    SetterBody = setter != null ? new BlockStatement(1, 1) : null,
                };
                bool fromGetter = getter != null;
                var paramSource = getter?.Parameters ?? setter?.Parameters;
                if (paramSource != null)
                {
                    for (int pi = 0; pi < paramSource.Count; pi++)
                    {
                        var p = paramSource[pi];
                        if (p.Name == "this") continue;
                        // A setter-only indexer's last parameter is the
                        // implicit `value`; getter parameters are all indices.
                        if (!fromGetter && setter != null && pi == paramSource.Count - 1) continue;
                        indexer.Parameters.Add(new Parameter(
                            p.Name,
                            TypeDescriptor.Parse(WireToLanguageType(p.ParameterType.Name)),
                            1, 1));
                    }
                }
                if (getter != null)
                {
                    indexer.ReturnType = TypeDescriptor.Parse(WireToLanguageType(getter.ReturnType.Name));
                }
                else if (setter != null && setter.Parameters.Count > 0)
                {
                    var valueParam = setter.Parameters[^1];
                    indexer.ReturnType = TypeDescriptor.Parse(
                        WireToLanguageType(valueParam.ParameterType.Name));
                }
                contract.Indexers.Add(indexer);
            }

            // Skip if this contract was already synthesized from another module.
            if (!seenFullNames.Add(cls.Name)) continue;
            program.Contracts.Add(contract);
        }

        foreach (var str in module.Structs)
        {
            var (ns, shortName) = SplitQualifiedName(str.Name);
            var structDecl = new StructDeclaration(shortName, 1, 1) { Namespace = ns, IsExternal = true };
            var structAttrs = ReadCompiledAttributeSet(str.Attributes);
            structDecl.Attributes.AddRange(structAttrs.Usages);
            foreach (var f in str.Fields)
            {
                var synthesizedField = new StructField(f.Name,
                    TypeDescriptor.Parse(WireToLanguageType(f.FieldType.Name)), 1, 1);
                if (structAttrs.FieldAttributes.TryGetValue(f.Name, out var fieldAttrs))
                    synthesizedField.Attributes.AddRange(fieldAttrs);
                structDecl.Fields.Add(synthesizedField);
            }
            // Skip if this struct was already synthesized from another module.
            if (seenFullNames.Add(str.Name))
                program.Structs.Add(structDecl);
        }
    }

    private static (string? Namespace, string Name) SplitQualifiedName(string fullName)
    {
        int dot = fullName.LastIndexOf('.');
        return dot > 0
            ? (fullName[..dot], fullName[(dot + 1)..])
            : (null, fullName);
    }

    /// <summary>The unqualified (short) name portion of a (possibly dotted) type name.</summary>
    private static string ShortName(string fullName)
    {
        int dot = fullName.LastIndexOf('.');
        return dot > 0 ? fullName[(dot + 1)..] : fullName;
    }

    /// <summary>
    /// Reconstructs the generic type parameters of a compiled class. The wire
    /// format stores parameters only as bare type strings inside members, so we
    /// collect every simple, unqualified type name referenced by the class's
    /// own members and its nested classes, then drop built-ins and types that
    /// are actually declared in this module — whatever remains are parameters
    /// (T, V, E, …).
    /// </summary>
    private static IEnumerable<string> ComputeGenericParameters(
        ObjektRT.Core.AST.ModuleNode module,
        ObjektRT.Core.AST.ClassNode cls,
        HashSet<string> declaredTypeNames)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectOwnParameters(cls, names, declaredTypeNames);

        // Nested classes (e.g. Result.Ok / Result.Err) carry the outer generic's
        // parameters; fold them into the enclosing contract so `Result<V,E>`
        // resolves with the correct arity.
        string prefix = cls.Name + ".";
        foreach (var nested in module.Classes)
        {
            if (nested.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                CollectOwnParameters(nested, names, declaredTypeNames);
        }

        return names;
    }

    private static void CollectOwnParameters(
        ObjektRT.Core.AST.ClassNode cls,
        HashSet<string> names,
        HashSet<string> declaredTypeNames)
    {
        void Consider(string? wireType)
        {
            if (string.IsNullOrEmpty(wireType)) return;
            CollectLeafTypeNames(TypeDescriptor.Parse(WireToLanguageType(wireType)), names, declaredTypeNames);
        }

        foreach (var f in cls.Fields) Consider(f.FieldType.Name);
        foreach (var ctor in cls.Constructors)
            foreach (var p in ctor.Parameters) Consider(p.ParameterType.Name);
        foreach (var m in cls.Methods)
        {
            Consider(m.ReturnType.Name);
            foreach (var p in m.Parameters) Consider(p.ParameterType.Name);
        }
    }

    /// <summary>Walks a type descriptor and records its simple, unqualified leaf type names.</summary>
    private static void CollectLeafTypeNames(
        TypeDescriptor type,
        HashSet<string> names,
        HashSet<string> declaredTypeNames)
    {
        switch (type)
        {
            case TypeDescriptor.Named n:
                string name = n.Name;
                if (!string.IsNullOrEmpty(name)
                    && name.IndexOf('.') < 0
                    && !BuiltinTypeNames.Contains(name)
                    && !declaredTypeNames.Contains(name))
                {
                    names.Add(name);
                }
                break;
            case TypeDescriptor.ArrayOf a:
                CollectLeafTypeNames(a.Element, names, declaredTypeNames);
                break;
            case TypeDescriptor.GenericInstance g:
                foreach (var arg in g.Arguments) CollectLeafTypeNames(arg, names, declaredTypeNames);
                break;
            case TypeDescriptor.Function f:
                foreach (var p in f.Parameters) CollectLeafTypeNames(p, names, declaredTypeNames);
                CollectLeafTypeNames(f.Return, names, declaredTypeNames);
                break;
            case TypeDescriptor.Tuple t:
                foreach (var e in t.Elements) CollectLeafTypeNames(e, names, declaredTypeNames);
                break;
        }
    }

    /// <summary>Built-in primitive and generic-unbound type names that must never be treated as parameters.</summary>
    private static readonly HashSet<string> BuiltinTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "string", "bool", "double", "float", "object", "int64", "long", "null", "void",
        "byte", "sbyte", "short", "ushort", "uint", "int32", "float32", "float64",
        "uint8", "int8", "int16", "uint16", "uint32", "intptr", "uintptr", "nuint",
        // Generic unbound names are real types, not parameters.
        "Delegate", "Attribute",
        // Root reflection type (C#-style System.Type).
        "Type",
    };

    /// <summary>Maps a wire type name ("int32", "float64[]") to the language type name ("int", "double[]").</summary>
    public static string WireToLanguageType(string wire)
    {
        string element = wire;
        string suffix = "";
        while (element.EndsWith("[]", StringComparison.Ordinal))
        {
            suffix += "[]";
            element = element[..^2];
        }
        string mapped = element switch
        {
            "int32" => "int",
            "float64" => "double",
            "float32" => "float",
            "int64" => "int64",
            "uint8" => "byte",
            "int8" => "sbyte",
            "int16" => "short",
            "uint16" => "ushort",
            "uint32" => "uint",
            "string" => "string",
            "bool" => "bool",
            "object" => "object",
            "void" => "void",
            _ => element,   // user types: keep the qualified name
        };
        return mapped + suffix;
    }
}
