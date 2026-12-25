using System;
using System.Collections.Generic;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.StandardLibrary;

namespace Contract.Compiler.Semantics
{
    public class SemanticAnalyzer
    {
        private readonly SymbolTable _symbolTable;
        private readonly DiagnosticBag _diagnostics;
        private readonly MetadataAssemblySession? _metadata;
        private readonly TypeRegistry _typeRegistry = new();
        private readonly Stack<Dictionary<string, VariableDeclaration>> _scopes = new();
        /// <summary>Parallel to <see cref="_scopes"/>: tracks which variables in each scope are mutable (var) vs immutable (let).</summary>
        private readonly Stack<Dictionary<string, bool>> _varMutability = new();
        /// <summary>In-scope generic type parameters (contract + function bodies).</summary>
        private readonly Stack<HashSet<string>> _typeParamScopes = new();
        private readonly HashSet<string> _definedFunctions = new();
        private readonly Dictionary<string, TypeDescriptor> _functionReturnTypes = new();
        private readonly Dictionary<string, ContractDeclaration> _contractsByName =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _shortToFull = new();
        private Program? _program;
        private bool _currentIsInstance;        // context: analyzing an instance method
        private string? _currentContractName;   // context: the contract being analyzed

        // ── Dev-time warning tracking ─────────────────────────────────────────
        private readonly string? _mainSourceFile;                       // null when compiling raw source
        private readonly bool _isExecutable;                            // false → library build (project type "lib")
        private readonly HashSet<string> _usedTypes = new();            // full + short type names referenced
        private readonly HashSet<string> _usedFunctions = new();        // function names that are called
        private readonly HashSet<string> _usedModulePaths = new();      // dotted spines: "IO", "com.lib.Geo"
        private readonly HashSet<int> _usedNamespaceImports = new();    // indices into program.NamespaceImports
        private readonly HashSet<(string Owner, string Field)> _readFields = new();
        private readonly HashSet<(string Owner, string Field)> _writtenFields = new();
        private readonly HashSet<string> _fnReadNames = new();          // vars read in the current function (incl. lambdas)
        private readonly HashSet<string> _fnWrittenNames = new();       // vars assigned in the current function
        private readonly List<(string Name, int Line, int Column)> _fnDeclared = new(); // locals declared in the current function
        private TypeDescriptor? _currentReturnType;                     // the function being analyzed, if any
        private string? _currentSourceFile;                             // the file whose body is being analyzed
        // Extension methods: target type (lowercase) → method name → FunctionDeclaration
        private readonly Dictionary<string, Dictionary<string, FunctionDeclaration>> _extensionMethods
            = new(StringComparer.OrdinalIgnoreCase);

        public SemanticAnalyzer(SymbolTable symbolTable, DiagnosticBag diagnostics, string? mainSourceFile = null, bool isExecutable = true, MetadataAssemblySession? metadata = null)
        {
            _symbolTable = symbolTable;
            _diagnostics = diagnostics;
            _metadata = metadata;
            _mainSourceFile = mainSourceFile;
            _isExecutable = isExecutable;
        }

        public void Analyze(Program program, IReadOnlySet<string>? onlyFiles = null)
        {
            _program = program;

            // Inject compiler-prelude contracts (Range, KeyValuePair<K,V>)
            // before any registry/index building below, so they resolve like
            // user declarations in every entry point. User contracts with the
            // same name shadow them.
            Prelude.InjectInto(program, _diagnostics);
            bool ShouldAnalyzeFile(string? sourceFile)
            {
                if (onlyFiles == null || sourceFile == null) return true;
                return onlyFiles.Contains(ProjectCompiler.PathKey(sourceFile));
            }

            // Register namespace imports so short module names resolve.
            foreach (var ns in program.NamespaceImports)
                _symbolTable.ImportNamespace(ns);

            // Index short → qualified names for unique-short-name resolution
            // (mirrors the codegen's index).
            _shortToFull.Clear();
            foreach (var c in program.Contracts) AddShortIndex(c.Name, c.FullName);
            foreach (var s in program.Structs) AddShortIndex(s.Name, s.FullName);
            foreach (var e in program.Enums) AddShortIndex(e.Name, e.FullName);
            foreach (var c in program.Contracts)
            {
                foreach (var m in c.Members)
                {
                    if (m is EnumDeclaration ne) AddShortIndex(ne.Name, ne.FullName);
                    else if (m is StructDeclaration ns) AddShortIndex(ns.Name, ns.FullName);
                }
            }

            // Register contracts as valid types (short + namespace-qualified).
            // Generic contracts register as generic types with their arity so
            // instantiations (Box<int>) validate.
            foreach (var contract in program.Contracts)
            {
                if (contract.IsGeneric)
                {
                    _typeRegistry.RegisterGenericType(contract.Name, contract.TypeParameters.Count);
                    if (contract.FullName != contract.Name)
                        _typeRegistry.RegisterGenericType(contract.FullName, contract.TypeParameters.Count);
                }
                else
                {
                    _typeRegistry.RegisterCustomType(contract.Name);
                    if (contract.FullName != contract.Name)
                        _typeRegistry.RegisterCustomType(contract.FullName);
                }
            }

            // Register structs as valid types (short + namespace-qualified)
            foreach (var structDecl in program.Structs)
            {
                _typeRegistry.RegisterCustomType(structDecl.Name);
                if (structDecl.FullName != structDecl.Name)
                    _typeRegistry.RegisterCustomType(structDecl.FullName);
            }

            // Register enums as valid types (short + namespace-qualified)
            foreach (var enumDecl in program.Enums)
            {
                _typeRegistry.RegisterCustomType(enumDecl.Name);
                if (enumDecl.FullName != enumDecl.Name)
                    _typeRegistry.RegisterCustomType(enumDecl.FullName);
            }
            foreach (var contract in program.Contracts)
            {
                foreach (var member in contract.Members)
                {
                    if (member is EnumDeclaration enumDecl)
                    {
                        _typeRegistry.RegisterCustomType(enumDecl.Name);
                        if (enumDecl.FullName != enumDecl.Name)
                            _typeRegistry.RegisterCustomType(enumDecl.FullName);
                    }
                }
            }
            
            // Register structs defined inside contracts (short + qualified name,
            // mirroring top-level structs and nested enums — otherwise
            // `new Raylib.Color(...)` fails with "Unknown type").
            foreach (var contract in program.Contracts)
            {
                foreach (var member in contract.Members)
                {
                    if (member is StructDeclaration structDecl)
                    {
                        _typeRegistry.RegisterCustomType(structDecl.Name);
                        if (structDecl.FullName != structDecl.Name)
                            _typeRegistry.RegisterCustomType(structDecl.FullName);
                    }
                }
            }

            MaterializeExternalBaseFields(program);

            // Validate every field declaration's type (contracts, structs, and
            // structs nested inside contracts).
            ValidateFieldTypes(program);
            
            // First pass: collect all function definitions and register contracts/structs
            foreach (var contract in program.Contracts)
            {
                _symbolTable.RegisterUserContract(contract);
                foreach (var member in contract.Members)
                {
                    if (member is FunctionDeclaration func)
                    {
                        _definedFunctions.Add(func.Name);
                        if (func.ReturnType != null)
                            _functionReturnTypes[func.Name] = func.ReturnType;
                    }
                }
            }

            // Register structs so we can look up their fields
            foreach (var structDecl in program.Structs)
            {
                _symbolTable.RegisterUserStruct(structDecl);
            }

            foreach (var func in program.Functions)
            {
                _definedFunctions.Add(func.Name);
                if (func.ReturnType != null)
                    _functionReturnTypes[func.Name] = func.ReturnType;
            }

            // Validate inheritance (base types, cycles) and mark attribute types,
            // then validate every attribute application against those types.
            ValidateInheritanceAndAttributes(program);

            // Validate <NativeBinding>/<ClrImport>/<DllImport> contracts: pure
            // facades — no fields, no constructors, empty-bodied methods whose
            // call sites dispatch to a host module / CLR type / native library.
            ValidateNativeImports(program);

            // Register extension methods
            foreach (var ext in program.Extensions)
            {
                if (!_extensionMethods.ContainsKey(ext.TargetType))
                    _extensionMethods[ext.TargetType] = new Dictionary<string, FunctionDeclaration>(StringComparer.OrdinalIgnoreCase);
                foreach (var method in ext.Methods)
                {
                    _extensionMethods[ext.TargetType][method.Name] = method;
                }
            }

            // Second pass: detailed analysis
            foreach (var contract in program.Contracts)
            {
                if (contract.IsExternal) continue;
                if (!ShouldAnalyzeFile(contract.SourceFile)) continue;
                AnalyzeContract(contract);
            }

            foreach (var func in program.Functions)
            {
                if (!ShouldAnalyzeFile(func.SourceFile)) continue;
                AnalyzeFunction(func);
            }

            // Snapshot warnings depend on symbol-usage sets populated by all
            // analyzed bodies; in incremental mode unchanged bodies weren't
            // re-walked, so carry forward prior diagnostics instead of emitting
            // false "never used" warnings.
            if (onlyFiles == null)
                EmitDeadCodeWarnings(program);
        }

        // ── Dead-code & unused-import warnings ───────────────────────────────

        private void EmitDeadCodeWarnings(Program program)
        {
            // Dead-code / unused-declaration warnings are derived from a
            // successful analysis. When the program already has errors the
            // symbol usage sets are incomplete (a broken declaration or call
            // never records its reads), so emitting "never used" warnings only
            // piles noise onto the real errors. Suppress them until the errors
            // are fixed.
            if (_diagnostics.HasErrors) return;

            // ── Entry point ─────────────────────────────────────────────────
            // Computed first: a compilation without any Main is a *library*
            // build — its contracts are API surface included from other paths,
            // so the unused-declaration warnings don't apply (compiling a
            // library file alone would flag "Contract 'X' is never used").
            bool anyEntry = program.Contracts.Any(c => c.Members.OfType<FunctionDeclaration>()
                .Any(f => f.Name == "Main" && f.IsStatic));
            if (!anyEntry && program.Functions.Any(f => f.Name == "Main"))
                anyEntry = true;

            bool isLibrary = !_isExecutable || !anyEntry;
            if (isLibrary)
            {
                // Library mode: declarations are included from other paths.
                // Skip the "never used" contract/struct/enum/static-fn and
                // imported-file warnings; keep intra-function hygiene warnings
                // (unused locals, unused namespace imports, unused fields).
            }

            // ── Unused contracts / structs / enums ──────────────────────────
            foreach (var contract in program.Contracts)
            {
                if (isLibrary) break;
                if (contract.SourceFile == null) continue;              // synthesized from compiled modules
                if (contract.SourceFile == Prelude.SourceFileName) continue;  // compiler prelude (Range, KeyValuePair)
                if (contract.Attributes.Any(a => a.Name.Equals("AssemblyRef", StringComparison.OrdinalIgnoreCase)))
                    continue;                                            // assembly-link anchor, not a real declaration
                if (HasEntryPoint(contract)) continue;                  // the runtime calls Program.Main
                if (!_usedTypes.Contains(contract.Name)
                    && !_usedTypes.Contains(contract.FullName)
                    && !contract.Members.OfType<FunctionDeclaration>().Any(f => _usedFunctions.Contains(f.Name)))
                {
                    _diagnostics.AddWarning($"Contract '{contract.Name}' is never used", contract.Line, contract.Column, contract.SourceFile);
                }
            }
            foreach (var structDecl in program.Structs)
            {
                if (isLibrary) break;
                if (structDecl.SourceFile == null) continue;
                if (!_usedTypes.Contains(structDecl.Name) && !_usedTypes.Contains(structDecl.FullName))
                {
                    _diagnostics.AddWarning($"Struct '{structDecl.Name}' is never used", structDecl.Line, structDecl.Column, structDecl.SourceFile);
                }
            }
            foreach (var enumDecl in program.Enums)
            {
                if (isLibrary) break;
                if (enumDecl.SourceFile == null) continue;
                if (!_usedTypes.Contains(enumDecl.Name) && !_usedTypes.Contains(enumDecl.FullName))
                {
                    _diagnostics.AddWarning($"Enum '{enumDecl.Name}' is never used", enumDecl.Line, enumDecl.Column, enumDecl.SourceFile);
                }
            }

            // ── Unused functions (top-level + static contract members) ──────
            foreach (var func in program.Functions)
            {
                if (isLibrary) break;
                if (func.Name == "Main") continue;
                if (func.Body == null) continue;                        // native-style declaration
                if (!_usedFunctions.Contains(func.Name))
                {
                    _diagnostics.AddWarning($"Function '{func.Name}' is never called", func.Line, func.Column, func.SourceFile);
                }
            }
            foreach (var contract in program.Contracts)
            {
                if (isLibrary) break;
                // Sum-type machinery (variant factories, tag fields) is
                // compiler-generated; never report it as dead code.
                if (contract.IsSumTypeBase || contract.SumTypeOf != null) continue;
                if (contract.SourceFile == Prelude.SourceFileName) continue;
                foreach (var member in contract.Members)
                {
                    if (member is not FunctionDeclaration func) continue;
                    if (func.Name == "Main" || !func.IsStatic) continue;    // instance methods are API surface
                    if (func.Body == null) continue;
                    if (!_usedFunctions.Contains(func.Name))
                    {
                        _diagnostics.AddWarning($"Static function '{contract.Name}.{func.Name}' is never called", func.Line, func.Column, func.SourceFile);
                    }
                }
            }

            // ── Unused fields (never read; assignments don't count) ─────────
            foreach (var contract in program.Contracts)
            {
                if (contract.IsSumTypeBase || contract.SumTypeOf != null) continue;
                if (contract.IsExternal) continue;   // assembly-linked / compiled reference
                if (contract.SourceFile == Prelude.SourceFileName) continue;
                foreach (var field in contract.Fields)
                {
                    bool read = _readFields.Contains((contract.Name, field.Name))
                        || _readFields.Contains((contract.FullName, field.Name));
                    bool written = _writtenFields.Contains((contract.Name, field.Name))
                        || _writtenFields.Contains((contract.FullName, field.Name));
                    if (!read && written)
                    {
                        _diagnostics.AddWarning($"Field '{contract.Name}.{field.Name}' is assigned but never read", field.Line, field.Column, contract.SourceFile);
                    }
                    else if (!read)
                    {
                        _diagnostics.AddWarning($"Field '{contract.Name}.{field.Name}' is never used", field.Line, field.Column, contract.SourceFile);
                    }
                }
            }

            // ── Unused namespace imports ────────────────────────────────────
            for (int i = 0; i < program.NamespaceImports.Count; i++)
            {
                string ns = program.NamespaceImports[i];
                if (_usedNamespaceImports.Contains(i)) continue;
                if (_symbolTable.UsedImportedNamespaces.Contains(ns)) continue;
                if (_usedModulePaths.Any(p => ImportMatchesModulePath(p, ns))) continue;
                _diagnostics.AddWarning($"Namespace import '{ns}' is never used", 1, 1, _mainSourceFile);
            }

            // ── Unused file imports: every declaration in the file is dead ──
            if (_mainSourceFile != null && !isLibrary)
            {
                var byFile = new Dictionary<string, (List<object> Decls, bool HasMain)>();
                void Add(string? file, object decl, bool isMain) { if (file == null) return; if (!byFile.TryGetValue(file, out var e)) { e = (new List<object>(), false); byFile[file] = e; } e.Decls.Add(decl); if (isMain) e.HasMain = true; }

                foreach (var c in program.Contracts)
                {
                    Add(c.SourceFile, c, HasEntryPoint(c));
                    foreach (var m in c.Members)
                        if (m is FunctionDeclaration f) Add(f.SourceFile, f, f.Name == "Main");
                }
                foreach (var s in program.Structs) Add(s.SourceFile, s, false);
                foreach (var e in program.Enums) Add(e.SourceFile, e, false);
                foreach (var f in program.Functions) Add(f.SourceFile, f, f.Name == "Main");

                string mainKey = Contract.Compiler.ImportResolver.NormalizeAbsolutePath(_mainSourceFile);
                StringComparison pathCmp = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                foreach (var (file, entry) in byFile)
                {
                    if (entry.HasMain) continue;
                    if (string.Equals(Contract.Compiler.ImportResolver.NormalizeAbsolutePath(file), mainKey, pathCmp)) continue;
                    bool anyUsed = entry.Decls.Any(d => d switch
                    {
                        ContractDeclaration c => _usedTypes.Contains(c.Name) || _usedTypes.Contains(c.FullName)
                            || c.Members.OfType<FunctionDeclaration>().Any(f => _usedFunctions.Contains(f.Name)),
                        StructDeclaration s => _usedTypes.Contains(s.Name) || _usedTypes.Contains(s.FullName),
                        EnumDeclaration en => _usedTypes.Contains(en.Name) || _usedTypes.Contains(en.FullName),
                        FunctionDeclaration f => _usedFunctions.Contains(f.Name),
                        _ => false
                    });
                    if (!anyUsed)
                    {
                        _diagnostics.AddWarning(
                            $"Imported file '{Path.GetFileName(file)}' is never used — none of its declarations are referenced",
                            1, 1, _mainSourceFile);
                    }
                }
            }

            // ── Entry point info (executable builds only) ───────────────────
            if (_isExecutable && !anyEntry)
            {
                _diagnostics.AddInfo("No static 'Main' entry point found — this module cannot be run directly", 1, 1, _mainSourceFile);
            }
        }

        private static bool HasEntryPoint(ContractDeclaration contract)
            => contract.Members.OfType<FunctionDeclaration>().Any(f => f.Name == "Main" && f.IsStatic);

        private void AnalyzeContract(ContractDeclaration contract)
        {
            // External declarations (assembly-linked facades / synthesized
            // compiled references) carry complete signatures already; they have
            // no bodies or source to analyze. Re-walking every constructor and
            // member of the hundreds of imported types on every compile dominated
            // project analysis time.
            if (contract.IsExternal) return;

            _currentContractName = contract.Name;
            _currentSourceFile = contract.SourceFile;
            PushTypeParams(contract.TypeParameters);
            foreach (var ctor in contract.Constructors)
            {
                _currentIsInstance = true;   // ctors receive `this` as param 0
                AnalyzeConstructor(ctor);
            }

            foreach (var member in contract.Members)
            {
                if (member is FunctionDeclaration func)
                {
                    AnalyzeFunction(func);
                }
            }

            // Analyze invariant clauses
            AnalyzeInvariantClauses(contract);

            PopTypeParams();
        }

        // ── Field types ──────────────────────────────────────────────

        /// <summary>
        /// Validates every field declaration in the program: the declared type
        /// must be known/valid, must not be <c>void</c>/<c>null</c>, and field
        /// names must be unique within the declaring type.
        /// </summary>
        private void ValidateFieldTypes(Program program)
        {
            foreach (var contract in program.Contracts)
            {
                _currentSourceFile = contract.SourceFile;
                // Generic contract fields reference the type params (T) — push
                // them so field validation accepts the literal parameter names.
                PushTypeParams(contract.TypeParameters);
                ValidateFields(contract.Fields, "contract");
                foreach (var member in contract.Members)
                {
                    if (member is StructDeclaration nestedStruct)
                        ValidateFields(nestedStruct.Fields, "struct");
                }
                PopTypeParams();
            }

            foreach (var structDecl in program.Structs)
            {
                _currentSourceFile = structDecl.SourceFile;
                ValidateFields(structDecl.Fields, "struct");
            }
        }

        private void ValidateFields(IReadOnlyList<StructField> fields, string ownerKind)
        {
            var seen = new HashSet<string>();
            foreach (var field in fields)
            {
                if (!seen.Add(field.Name))
                {
                    Error($"Field '{field.Name}' is already declared in this {ownerKind}", field.Line, field.Column);
                }

                if (field.Type.IsEmpty)
                {
                    Error($"Field '{field.Name}' must have a type", field.Line, field.Column);
                    continue;
                }

                if (field.Type is TypeDescriptor.Named n
                    && (string.Equals(n.Name, "void", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.Name, "null", StringComparison.OrdinalIgnoreCase)))
                {
                    Error($"Field '{field.Name}' cannot have type '{n.Name}'", field.Line, field.Column);
                    continue;
                }

                var fieldType = ResolveTypeDescriptor(field.Type);
                if (!IsValidTypeInContext(fieldType))
                {
                    Error($"Unknown type '{fieldType}' for field '{field.Name}'", field.Line, field.Column);
                }
            }
        }

        /// <summary>
        /// Resolves every type name inside a descriptor through namespaces and
        /// imports (recursing into generic arguments, arrays, tuples and
        /// function types), marking the resolving imports used along the way.
        /// Returns the original descriptor when nothing changed.
        /// </summary>
        private TypeDescriptor ResolveTypeDescriptor(TypeDescriptor type)
        {
            switch (type)
            {
                case TypeDescriptor.Named n when !n.IsEmpty:
                {
                    if (IsTypeParamInScope(n.Name)) return type;
                    string resolved = ResolveTypeName(n.Name);
                    return resolved != n.Name ? new TypeDescriptor.Named(resolved) : type;
                }
                case TypeDescriptor.ArrayOf a:
                {
                    var elem = ResolveTypeDescriptor(a.Element);
                    return ReferenceEquals(elem, a.Element) ? type : new TypeDescriptor.ArrayOf(elem);
                }
                case TypeDescriptor.GenericInstance g:
                {
                    string baseName = g.Name;
                    if (!IsTypeParamInScope(baseName))
                        baseName = ResolveTypeName(baseName);
                    var args = g.Arguments.Select(ResolveTypeDescriptor).ToList();
                    bool sameArgs = args.Count == g.Arguments.Count;
                    if (sameArgs)
                        for (int i = 0; i < args.Count; i++)
                            if (!args[i].Equals(g.Arguments[i])) { sameArgs = false; break; }
                    return baseName == g.Name && sameArgs
                        ? type
                        : new TypeDescriptor.GenericInstance(baseName, args);
                }
                case TypeDescriptor.Function f:
                {
                    var ps = f.Parameters.Select(ResolveTypeDescriptor).ToList();
                    var ret = ResolveTypeDescriptor(f.Return);
                    return new TypeDescriptor.Function(ps, ret);
                }
                case TypeDescriptor.Tuple t:
                {
                    var elems = t.Elements.Select(ResolveTypeDescriptor).ToList();
                    return new TypeDescriptor.Tuple(elems);
                }
                default:
                    return type;
            }
        }

        /// <summary>
        /// Conservative initializer compatibility check. Contract is otherwise
        /// permissive (numeric conversions, object handles, inferred lambdas),
        /// but an array literal/value must never be accepted for a non-array
        /// declared type: the VM would store the CLR array handle and the first
        /// field access on it dies with "ldfld on external handle".
        /// </summary>
        private void CheckInitializerAssignable(string name, TypeDescriptor declared, TypeDescriptor initializer, int line, int column)
        {
            if (declared.IsEmpty || initializer.IsEmpty) return;
            if (declared is TypeDescriptor.Named dn && string.Equals(dn.Name, "object", StringComparison.OrdinalIgnoreCase)) return;
            if (declared is TypeDescriptor.Named dnParam && IsTypeParamInScope(dnParam.Name)) return;
            if (initializer is TypeDescriptor.Named inObj && string.Equals(inObj.Name, "object", StringComparison.OrdinalIgnoreCase)) return;
            if (initializer is TypeDescriptor.Named inNull && string.Equals(inNull.Name, "null", StringComparison.OrdinalIgnoreCase)) return;

            bool declaredArray = declared is TypeDescriptor.ArrayOf;
            bool initArray = initializer is TypeDescriptor.ArrayOf;
            if (declaredArray != initArray)
            {
                Error(
                    $"Cannot initialize variable '{name}' of type '{declared}' with a value of type '{initializer}'",
                    line, column);
                return;
            }

            if (declared is TypeDescriptor.GenericInstance dg)
            {
                if (initializer is TypeDescriptor.GenericInstance ig)
                {
                    if (!string.Equals(ShortTypeName(dg.Name), ShortTypeName(ig.Name), StringComparison.OrdinalIgnoreCase))
                    {
                        Error(
                            $"Cannot initialize variable '{name}' of type '{declared}' with a value of type '{initializer}'",
                            line, column);
                    }
                    return;
                }
                if (initializer is TypeDescriptor.Named iNamed && IsScalarTypeName(iNamed.Name))
                {
                    Error(
                        $"Cannot initialize variable '{name}' of type '{declared}' with a value of type '{initializer}'",
                        line, column);
                }
                return;
            }

            if (declared is TypeDescriptor.Named dnScalar && IsScalarTypeName(dnScalar.Name)
                && initializer is TypeDescriptor.GenericInstance)
            {
                Error(
                    $"Cannot initialize variable '{name}' of type '{declared}' with a value of type '{initializer}'",
                    line, column);
            }
        }

        private static string ShortTypeName(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot >= 0 ? name[(dot + 1)..] : name;
        }

        private static bool IsScalarTypeName(string name)
            => name.ToLowerInvariant() switch
            {
                "int" or "int32" or "long" or "int64" or "float" or "float32" or "double" or "float64"
                    or "bool" or "string" or "byte" or "sbyte" or "short" or "ushort" or "uint" or "char" => true,
                _ => false
            };

        /// <summary>
        /// True when a type descriptor is valid in the current context: the
        /// registry accepts it, or it references an in-scope generic type
        /// parameter (contract/fn type params are legal type names inside the
        /// generic body).
        /// </summary>
        private bool IsValidTypeInContext(TypeDescriptor type)
        {
            switch (type)
            {
                case TypeDescriptor.Named n:
                    return _typeRegistry.IsValidTypeName(n.Name) || IsTypeParamInScope(n.Name);
                case TypeDescriptor.ArrayOf a:
                    return IsValidTypeInContext(a.Element);
                case TypeDescriptor.Function f:
                    return f.Parameters.All(IsValidTypeInContext) && IsValidTypeInContext(f.Return);
                case TypeDescriptor.Tuple t:
                    return t.Elements.All(IsValidTypeInContext);
                case TypeDescriptor.GenericInstance g:
                    return _typeRegistry.IsGenericType(g.Name)
                        && g.Arguments.Count == _typeRegistry.GetArity(g.Name)
                        && g.Arguments.All(IsValidTypeInContext);
                default:
                    return false;
            }
        }

        private bool IsTypeParamInScope(string name)
        {
            foreach (var scope in _typeParamScopes)
                if (scope.Contains(name)) return true;
            return false;
        }

        private void PushTypeParams(IEnumerable<string> parameters)
        {
            _typeParamScopes.Push(new HashSet<string>(parameters));
        }

        private void PopTypeParams()
        {
            if (_typeParamScopes.Count > 0) _typeParamScopes.Pop();
        }

        // ── Attributes & inheritance ───────────────────────────────────

        /// <summary>
        /// Validates base types and inheritance cycles across all contracts,
        /// marks contracts that (transitively) inherit from the built-in
        /// <c>Attribute</c> type, then validates every attribute application.
        /// </summary>
        private void ValidateInheritanceAndAttributes(Program program)
        {
            _contractsByName.Clear();
            foreach (var c in program.Contracts)
                if (!c.IsExternal)
                    c.IsAttributeType = false;
            foreach (var c in program.Contracts)
            {
                _contractsByName[c.Name] = c;
                if (c.FullName != c.Name)
                    _contractsByName[c.FullName] = c;
            }

            foreach (var contract in program.Contracts)
            {
                _currentSourceFile = contract.SourceFile;
                var chain = new List<ContractDeclaration>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var current = contract;
                bool reachesAttribute = false;

                // All parents: the primary base first, then interface-style parents.
                IEnumerable<string> ParentNames(ContractDeclaration c)
                    => c.BaseTypeName != null
                        ? new[] { c.BaseTypeName }.Concat(c.InterfaceNames)
                        : c.InterfaceNames;

                while (ParentNames(current).Any())
                {
                    if (!seen.Add(current.Name))
                    {
                        Error($"Inheritance cycle involving contract '{current.Name}'", current.Line, current.Column);
                        break;
                    }

                    chain.Add(current);
                    var parentNames = ParentNames(current).ToList();

                    // The FIRST name is the primary base; the rest are
                    // interface-style parents (§6).
                    var baseName = parentNames[0];
                    _usedTypes.Add(baseName);   // base type is a usage of that type

                    foreach (var ifaceName in parentNames.Skip(1))
                    {
                        _usedTypes.Add(ifaceName);
                        var iface = _contractsByName.TryGetValue(ifaceName, out var ic) ? ic : FindContract(ifaceName);
                        if (iface == null)
                        {
                            Error($"Unknown interface '{ifaceName}' on contract '{current.Name}'", current.Line, current.Column);
                            continue;
                        }
                        ValidateInterfaceParent(current, iface);
                    }

                    if (baseName.Equals("Attribute", StringComparison.OrdinalIgnoreCase))
                    {
                        reachesAttribute = true;
                        break;
                    }

                    if (!_contractsByName.TryGetValue(baseName, out var baseContract))
                    {
                        if (!_typeRegistry.IsValidType(baseName))
                        {
                            Error($"Unknown base type '{baseName}' for contract '{current.Name}'", current.Line, current.Column);
                        }
                        break;
                    }
                    if (baseContract.IsAttributeType)
                    {
                        // Compiled attribute contracts keep their @Attribute
                        // marker; their base chain may not be reconstructable.
                        reachesAttribute = true;
                        break;
                    }
                    current = baseContract;
                }

                if (reachesAttribute)
                {
                    contract.IsAttributeType = true;
                    foreach (var c in chain)
                        c.IsAttributeType = true;
                }
            }

            CollectAbstractRequirements(program);

            // Proactive diagnostics: every non-external contract with pending
            // abstract methods gets a warning on its declaration line so the LSP
            // flags it; the hard error stays at instantiation time.
            foreach (var contract in program.Contracts)
            {
                if (!contract.IsExternal && contract.PendingAbstractMethods.Count > 0)
                {
                    _diagnostics.AddWarning(
                        $"'{contract.FullName}' cannot be instantiated — it does not implement: {string.Join(", ", contract.PendingAbstractMethods.Select(m => m.Name + "()"))}",
                        contract.Line, contract.Column, contract.SourceFile);
                }
            }

            foreach (var contract in program.Contracts)
            {
                _currentSourceFile = contract.SourceFile;
                ValidateAttributes(contract.Attributes, "contract", _contractsByName);
                foreach (var ctor in contract.Constructors)
                {
                    ValidateAttributes(ctor.Attributes, "constructor", _contractsByName);
                    foreach (var p in ctor.Parameters)
                        ValidateAttributes(p.Attributes, "parameter", _contractsByName);
                }
                foreach (var field in contract.Fields)
                    ValidateAttributes(field.Attributes, "field", _contractsByName);
                foreach (var member in contract.Members)
                {
                    if (member is FunctionDeclaration func)
                    {
                        ValidateAttributes(func.Attributes, "function", _contractsByName);
                        foreach (var p in func.Parameters)
                            ValidateAttributes(p.Attributes, "parameter", _contractsByName);
                    }
                    else if (member is StructDeclaration structDecl)
                    {
                        ValidateAttributes(structDecl.Attributes, "struct", _contractsByName);
                        foreach (var field in structDecl.Fields)
                            ValidateAttributes(field.Attributes, "field", _contractsByName);
                    }
                    else if (member is EnumDeclaration nestedEnum)
                    {
                        ValidateAttributes(nestedEnum.Attributes, "enum", _contractsByName);
                    }
                }
                foreach (var indexer in contract.Indexers)
                {
                    ValidateAttributes(indexer.Attributes, "indexer", _contractsByName);
                    foreach (var p in indexer.Parameters)
                        ValidateAttributes(p.Attributes, "parameter", _contractsByName);
                }
            }

            foreach (var structDecl in program.Structs)
            {
                _currentSourceFile = structDecl.SourceFile;
                ValidateAttributes(structDecl.Attributes, "struct", _contractsByName);
                foreach (var field in structDecl.Fields)
                    ValidateAttributes(field.Attributes, "field", _contractsByName);
                foreach (var method in structDecl.Methods)
                {
                    ValidateAttributes(method.Attributes, "function", _contractsByName);
                    foreach (var p in method.Parameters)
                        ValidateAttributes(p.Attributes, "parameter", _contractsByName);
                }
            }

            foreach (var enumDecl in program.Enums)
            {
                _currentSourceFile = enumDecl.SourceFile;
                ValidateAttributes(enumDecl.Attributes, "enum", _contractsByName);
            }

            foreach (var func in program.Functions)
            {
                _currentSourceFile = func.SourceFile;
                ValidateAttributes(func.Attributes, "function", _contractsByName);
                foreach (var p in func.Parameters)
                    ValidateAttributes(p.Attributes, "parameter", _contractsByName);
            }

            foreach (var ext in program.Extensions)
            {
                foreach (var func in ext.Methods)
                {
                    _currentSourceFile = func.SourceFile ?? ext.SourceFile;
                    ValidateAttributes(func.Attributes, "function", _contractsByName);
                    foreach (var p in func.Parameters)
                        ValidateAttributes(p.Attributes, "parameter", _contractsByName);
                }
            }

            ValidateCompileTimeHooks(program);
        }

        /// <summary>Compile-time hooks are zero-argument static void functions on
        /// attribute contracts. They read the current application through the
        /// ambient <c>__builtin.compile</c> module and return effects via it.</summary>
        private void ValidateCompileTimeHooks(Program program)
        {
            void Check(FunctionDeclaration fn, string? file)
            {
                if (!fn.Attributes.Any(a => a.Name.Equals("CompileTime", StringComparison.OrdinalIgnoreCase)))
                    return;
                _currentSourceFile = file ?? fn.SourceFile;
                if (!fn.IsStatic)
                    Error("CompileTime hook must be static", fn.Line, fn.Column);
                if (fn.Parameters.Count > 0)
                    Error("CompileTime hook must not declare parameters; use Compile.Target*() / Compile.Arg*()", fn.Line, fn.Column);
                if (fn.ReturnType != null)
                {
                    string ret = fn.ReturnType.ToString();
                    bool defaultIntForExternal = fn.IsExternal
                        && ret.Equals("int32", StringComparison.OrdinalIgnoreCase);
                    if (!ret.Equals("void", StringComparison.OrdinalIgnoreCase) && !defaultIntForExternal)
                        Error("CompileTime hook must return void", fn.Line, fn.Column);
                }
            }

            foreach (var contract in program.Contracts)
            {
                foreach (var member in contract.Members)
                    if (member is FunctionDeclaration fn)
                        Check(fn, contract.SourceFile);
            }
            foreach (var structDecl in program.Structs)
                foreach (var fn in structDecl.Methods)
                    Check(fn, structDecl.SourceFile);
            foreach (var fn in program.Functions)
                Check(fn, fn.SourceFile);
            foreach (var ext in program.Extensions)
                foreach (var fn in ext.Methods)
                    Check(fn, fn.SourceFile ?? ext.SourceFile);
        }

        /// <summary>Reads a Contract attribute type's optional <c>&lt;AttributeUsage&gt;</c>
        /// rule (allowed target kinds and AllowMultiple).</summary>
        private static (HashSet<string>? Targets, bool AllowMultiple) GetAttributeRule(ContractDeclaration attrContract)
        {
            var usage = attrContract.Attributes.FirstOrDefault(a => a.Name.Equals("AttributeUsage", StringComparison.OrdinalIgnoreCase));
            if (usage == null) return (null, true);

            string? targetsRaw = null;
            if (usage.NamedArguments.TryGetValue("Targets", out var t)) targetsRaw = t;
            else if (usage.Arguments.Count > 0) targetsRaw = usage.Arguments[0];
            HashSet<string>? targets = null;
            if (!string.IsNullOrWhiteSpace(targetsRaw))
            {
                string cleaned = targetsRaw.Trim().Trim('"');
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in cleaned.Split(new[] { ',', ' ', '|', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    set.Add(part.Trim());
                if (set.Contains("method")) set.Add("function");
                if (set.Contains("type"))
                {
                    set.Add("contract"); set.Add("struct"); set.Add("enum");
                }
                if (set.Count > 0) targets = set;
            }

            bool allowMultiple = true;
            if (usage.NamedArguments.TryGetValue("AllowMultiple", out var am))
                allowMultiple = am.Trim().Trim('"').Equals("true", StringComparison.OrdinalIgnoreCase);
            return (targets, allowMultiple);
        }

        /// <summary>
        /// Validates an interface-style parent (FEATURE_PROPOSALS §6 —
        /// interfaces expressed as ordinary contracts with multiple
        /// inheritance). Interface parents carry no state: fields and
        /// constructors would have no single layout across all implementors.
        /// </summary>
        private void ValidateInterfaceParent(ContractDeclaration derived, ContractDeclaration iface)
        {
            if (iface.Fields.Any(f => !f.IsStatic))
            {
                Error(
                    $"Interface '{iface.Name}' declares instance fields — interface-style parents must be stateless (fields live on the primary base)",
                    derived.Line, derived.Column);
            }
            if (iface.Constructors.Count > 0)
            {
                Error(
                    $"Interface '{iface.Name}' declares constructors — interface-style parents cannot be constructed",
                    derived.Line, derived.Column);
            }
        }

        /// <summary>
        /// Computes each contract's <see cref="ContractDeclaration.PendingAbstractMethods"/>:
        /// body-less instance methods inherited from the primary base chain or
        /// declared by any interface-style parent, minus those the contract
        /// implements itself. A contract with pending abstracts is abstract —
        /// it cannot be instantiated.
        /// </summary>
        private void CollectAbstractRequirements(Program program)
        {
            // Recompute from scratch: in incremental compiles the cached ASTs
            // still carry the previous pass's list.
            foreach (var c in program.Contracts)
                c.PendingAbstractMethods.Clear();

            foreach (var contract in program.Contracts)
            {
                var required = new List<FunctionDeclaration>();
                var seen = new HashSet<string>(StringComparer.Ordinal);

                void CollectFrom(ContractDeclaration c, bool includeSelfAbstracts)
                {
                    // Primary base chain first... (cycle-guarded: a broken
                    // inheritance cycle must not hang this pass)
                    var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var cur = includeSelfAbstracts ? c : BaseContract(c);
                         cur != null && walked.Add(cur.Name);
                         cur = BaseContract(cur))
                    {
                        // Assembly-linked (external) bases contribute state and
                        // names only: their bodyless members are ClrImport
                        // dispatch stubs, not abstract obligations.
                        if (cur.IsExternal) continue;
                        foreach (var m in cur.Members.OfType<FunctionDeclaration>())
                        {
                            if (m.IsInstance && m.Body == null && seen.Add(m.Name))
                                required.Add(m);
                        }
                    }
                    // ...then every interface parent's methods (their own bases too).
                    foreach (var ifaceName in c.InterfaceNames)
                    {
                        var iface = FindContract(ifaceName);
                        if (iface == null || iface.IsExternal) continue;
                        foreach (var m in iface.Members.OfType<FunctionDeclaration>())
                        {
                            if (m.IsInstance && m.Body == null && seen.Add(m.Name))
                                required.Add(m);
                        }
                    }
                }

                CollectFrom(contract, includeSelfAbstracts: false);

                // The contract's own implementations discharge requirements by name.
                var implemented = contract.Members.OfType<FunctionDeclaration>()
                    .Where(f => f.IsInstance && f.Body != null)
                    .Select(f => f.Name)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var req in required.Where(r => !implemented.Contains(r.Name)))
                    contract.PendingAbstractMethods.Add(req);

                foreach (var ifaceName in contract.InterfaceNames)
                {
                    var iface = FindContract(ifaceName);
                    if (iface == null) continue;
                    foreach (var req in iface.PendingAbstractMethods.Where(r => !implemented.Contains(r.Name)))
                        if (!contract.PendingAbstractMethods.Any(p => p.Name == req.Name))
                            contract.PendingAbstractMethods.Add(req);
                }

                if (contract.BaseTypeName != null && _contractsByName.TryGetValue(contract.BaseTypeName, out var primBase))
                {
                    foreach (var req in primBase.PendingAbstractMethods.Where(r => !implemented.Contains(r.Name)))
                        if (!contract.PendingAbstractMethods.Any(p => p.Name == req.Name))
                            contract.PendingAbstractMethods.Add(req);
                }
            }
        }

        /// <summary>
        /// Copies the public instance fields of assembly-linked (external) base
        /// contracts into their non-external derived contracts as real declared
        /// fields. Synthesized facade contracts are analysis-time only — their
        /// fields have no VM type record — so without this, <c>this.Name</c> in
        /// <c>Contract Spin : ComponentBase</c> would analyze fine but miss at
        /// runtime. Materialized fields let the VM instance carry the state and
        /// the host (e.g. ContractComponent) sync it. Walks external base
        /// chains; Contract-native bases inherit natively in the VM and are
        /// left alone.
        /// </summary>
        private static void MaterializeExternalBaseFields(Program program)
        {
            var byName = new Dictionary<string, ContractDeclaration>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in program.Contracts)
            {
                byName.TryAdd(c.Name, c);
                byName.TryAdd(c.FullName, c);
            }

            ContractDeclaration? Resolve(string? name)
                => name != null && byName.TryGetValue(name, out var found) ? found : null;

            foreach (var contract in program.Contracts)
            {
                if (contract.IsExternal || contract.BaseTypeName == null) continue;

                var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var baseContract = Resolve(contract.BaseTypeName);
                     baseContract != null && baseContract.IsExternal && walked.Add(baseContract.FullName);
                     baseContract = Resolve(baseContract.BaseTypeName))
                {
                    foreach (var field in baseContract.Fields)
                    {
                        // __handle is the synthesized instance-facade marker, not state.
                        if (field.Name == "__handle") continue;
                        if (field.IsStatic) continue;   // module-level, not per-instance state
                        if (contract.Fields.Any(existing => existing.Name.Equals(field.Name, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        contract.Fields.Add(new StructField(field.Name, field.Type, field.Line, field.Column)
                        {
                            IsStatic = false,
                            Access = AccessModifier.Public,
                        });
                    }
                }
            }
        }

        private void ValidateAttributes(List<AttributeUsage> attributes, string targetKind, Dictionary<string, ContractDeclaration> contractsByName)
        {
            var reportedDuplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attr in attributes)
            {
                // Applying an attribute references its declaring contract.
                _usedTypes.Add(attr.Name);

                // Built-in attributes — no user declaration needed. Only valid
                // on contracts. Supported signatures:
                //   <NativeBinding("ModuleName")>                    host [ClassBinding] module
                //   <ClrImport("System.Math")>                       CLR type (BCL)
                //   <ClrImport(Type: "System.IO.File", Path: "Foo.dll")>  CLR type from project-local assembly
                //   <DllImport("user32.dll")>                        native P/Invoke library
                //   <ShadowBinding("IO")>                           IL shadows host IO (IL wins union)
                //   <CompileTime>                                   marks an attribute hook method
                //   <AttributeUsage(Targets: "...", AllowMultiple: true)> attribute target rule
                if (attr.Name.Equals("CompileTime", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetKind != "function")
                        Error("CompileTime attribute is only valid on functions", attr.Line, attr.Column);
                    continue;
                }
                if (attr.Name.Equals("AttributeUsage", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetKind != "contract")
                        Error("AttributeUsage attribute is only valid on contracts", attr.Line, attr.Column);
                    continue;
                }
                if (attr.Name.Equals("NativeBinding", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("DllImport", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("ShadowBinding", StringComparison.OrdinalIgnoreCase)
                    || attr.Name.Equals("AssemblyRef", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetKind != "contract")
                    {
                        Error($"{attr.Name} attribute is only valid on contracts", attr.Line, attr.Column);
                    }
                    else if (attr.Name.Equals("AssemblyRef", StringComparison.OrdinalIgnoreCase))
                    {
                        // Compile-time only: consumed by the compiler's link
                        // pre-pass (ClrReferenceLoader); no runtime meaning.
                    }
                    else if (attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase))
                    {
                        // CLRImport accepts either a single positional arg (the type name)
                        // OR named args with Type: and optional Path:
                        bool hasPositional = attr.Arguments.Count == 1;
                        bool hasNamedType = attr.NamedArguments.ContainsKey("Type");
                        if (!hasPositional && !hasNamedType)
                        {
                            Error(
                                "ClrImport expects either 1 positional argument (the type name) or a named 'Type' argument",
                                attr.Line, attr.Column);
                        }
                    }
                    else
                    {
                        // NativeBinding, DllImport, ShadowBinding require exactly 1 positional arg
                        if (attr.Arguments.Count != 1)
                        {
                            Error($"{attr.Name} expects exactly 1 argument (the binding target name), got {attr.Arguments.Count}", attr.Line, attr.Column);
                        }
                    }
                    continue;
                }

                // Strip generic args for attribute name lookup: MyAttr<int> -> MyAttr
                string attrLookupName = attr.Name;
                int genericIdx = attr.Name.IndexOf('<');
                if (genericIdx > 0) attrLookupName = attr.Name[..genericIdx];

                if (!contractsByName.TryGetValue(attrLookupName, out var attrContract))
                {
                    // Fallback: C# external attributes (any arity, generic or not)
                    var extCtors = _symbolTable.GetExternalAttributeCtors(attrLookupName);
                    if (extCtors.Count > 0)
                    {
                        int supplied = attr.Arguments.Count + attr.NamedArguments.Count;
                        // For generic attributes, first type args don't count as ctor args
                        bool matchesExt = extCtors.Any(c => c.ParameterCount == supplied);
                        if (extCtors.Count > 0 && !matchesExt && supplied != 0)
                        {
                            // Allow any arity when ctor list is empty? No, report but don't block
                            var expected = string.Join(" or ", extCtors.Select(c => c.ParameterCount.ToString()).Distinct());
                            Error($"Attribute '{attr.Name}' (C#) expects {expected} argument(s), got {supplied}", attr.Line, attr.Column);
                        }
                        continue;
                    }
                    Error($"Unknown attribute '{attr.Name}'", attr.Line, attr.Column);
                    continue;
                }

                if (!attrContract.IsAttributeType)
                {
                    Error($"'{attr.Name}' is not an attribute type — it must inherit from Attribute", attr.Line, attr.Column);
                    continue;
                }

                var (allowedTargets, allowMultiple) = GetAttributeRule(attrContract);
                if (allowedTargets != null && !allowedTargets.Contains(targetKind))
                {
                    Error($"Attribute '{attr.Name}' cannot be applied to a {targetKind} (allowed: {string.Join(", ", allowedTargets)})", attr.Line, attr.Column);
                }
                if (!allowMultiple && attributes.Count(a => a.Name.Equals(attr.Name, StringComparison.OrdinalIgnoreCase)) > 1
                    && reportedDuplicates.Add(attr.Name))
                {
                    Error($"Attribute '{attr.Name}' cannot be applied multiple times (AllowMultiple is false)", attr.Line, attr.Column);
                }

                // Generic attribute arity check (type args)
                if (attrContract.IsGeneric)
                {
                    int suppliedTypeArgs = 0;
                    if (attr.Name.Contains('<'))
                    {
                        // Count type args inside <>
                        string inner = attr.Name[(attr.Name.IndexOf('<')+1)..attr.Name.LastIndexOf('>')];
                        if (!string.IsNullOrWhiteSpace(inner))
                            suppliedTypeArgs = inner.Split(',').Length;
                    }
                    if (suppliedTypeArgs != 0 && suppliedTypeArgs != attrContract.TypeParameters.Count)
                    {
                        Error($"Attribute '{attr.Name}' expects {attrContract.TypeParameters.Count} type argument(s), got {suppliedTypeArgs}", attr.Line, attr.Column);
                    }
                }

                // Argument count must match one of the attribute type's constructors (positional + named).
                if (attrContract.Constructors.Count > 0)
                {
                    int supplied = attr.Arguments.Count + attr.NamedArguments.Count;
                    var matching = attrContract.Constructors
                        .Where(c => c.Parameters.Count == supplied || c.Parameters.Count == attr.Arguments.Count)
                        .ToList();
                    if (matching.Count == 0)
                    {
                        var expected = string.Join(" or ", attrContract.Constructors.Select(c => c.Parameters.Count.ToString()).Distinct());
                        Error($"Attribute '{attr.Name}' expects {expected} argument(s), got {supplied}", attr.Line, attr.Column);
                    }
                    else
                    {
                        // Typed argument checking against the best matching ctor.
                        var ctor = matching.FirstOrDefault(c => c.Parameters.Count == supplied) ?? matching[0];
                        for (int i = 0; i < attr.TypedArguments.Count && i < ctor.Parameters.Count; i++)
                            ValidateAttributeArgumentType(attr.Name, i, attr.TypedArguments[i], ctor.Parameters[i].Type, attr.Line, attr.Column);
                        foreach (var kv in attr.TypedNamedArguments)
                        {
                            var param = ctor.Parameters.FirstOrDefault(p => p.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                            if (param != null)
                                ValidateAttributeArgumentType(attr.Name, -1, kv.Value, param.Type, attr.Line, attr.Column, kv.Key);
                        }
                    }
                }
            }
        }

        private void ValidateAttributeArgumentType(string attrName, int index, AttributeArgument arg,
            TypeDescriptor expected, int line, int column, string? namedKey = null)
        {
            string expectedName = expected.ToString().ToLowerInvariant();
            if (expectedName.Length == 0 || expectedName is "object" or "any") return;
            string kind = arg.Kind;
            // Identifiers and null are accepted broadly (enums/constants/optional refs).
            if (kind is "identifier" or "null") return;

            bool ok = expectedName switch
            {
                "string" => kind == "string",
                "bool" or "boolean" => kind == "bool",
                "int" or "int32" or "int64" or "long" or "integer" => kind is "int" or "long",
                "double" or "float" or "number" => kind is "int" or "long" or "float",
                "char" => kind is "string",
                _ => true, // user-defined/enum/unknown types: leave to runtime/hooks
            };
            if (!ok)
            {
                string where = namedKey != null ? $"named argument '{namedKey}'" : $"argument {index + 1}";
                string got = kind == "float" ? "float" : kind;
                Error($"Attribute '{attrName}' {where} expects '{expectedName}', got {got}", line, column);
            }
        }

        /// <summary>
        /// Validates <c>&lt;NativeBinding("Module")&gt;</c> contracts: a native
        /// binding is a pure facade — no fields, no constructors, and every
        /// member function is an empty-bodied declaration that dispatches to
        /// <c>Module.Method</c> at runtime. The module must be a registered
        /// host binding and each declared method must exist on it.
        ///
        /// Also validates the two CLR-facing facades:
        /// <c>&lt;ClrImport("System.Math")&gt;</c> (methods map to public static
        /// methods on a CLR type, resolved by reflection — no host binding
        /// class needed) and <c>&lt;DllImport("user32.dll")&gt;</c> (methods
        /// P/Invoke native exports of the named library).
        /// </summary>
        private void ValidateNativeImports(Program program)
        {
            foreach (var contract in program.Contracts)
            {
                _currentSourceFile = contract.SourceFile;
                var attr = contract.Attributes.FirstOrDefault(a =>
                    a.Name.Equals("NativeBinding", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Equals("DllImport", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Equals("ShadowBinding", StringComparison.OrdinalIgnoreCase));
                if (attr == null) continue;

                // ShadowBinding is not a facade - allow fields/ctors/bodies, just mark shadow link
                if (attr.Name.Equals("ShadowBinding", StringComparison.OrdinalIgnoreCase))
                {
                    if (attr.Arguments.Count != 1) continue;
                    string sTarget = attr.Arguments[0].Trim();
                    if (sTarget.Length >= 2 && sTarget[0] == '"' && sTarget[^1] == '"')
                        sTarget = sTarget[1..^1];
                    contract.IsShadowed = true;
                    contract.ShadowTarget = sTarget;
                    // Validate target exists as host binding or as another contract? Also allow generic host
                    if (!_symbolTable.IsBoundModule(sTarget) && !_symbolTable.IsUserContract(sTarget))
                    {
                        // Don't error hard for generic host without tick - resolve via reflection fallback
                        // Check if any host wire matches without tick (List -> List`1)
                        bool found = false;
                        foreach (var bk in _symbolTable.GetBoundClasses())
                        {
                            string shortWire = bk.Contains('.') ? bk[(bk.LastIndexOf('.')+1)..] : bk;
                            if (string.Equals(shortWire, sTarget, StringComparison.OrdinalIgnoreCase))
                            { found = true; break; }
                            // Try tick form
                            if (string.Equals(bk, sTarget + "`1", StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                        }
                        if (!found)
                            _diagnostics.AddWarning($"ShadowBinding target '{sTarget}' is not a known host binding - runtime must provide it", attr.Line, attr.Column, contract.SourceFile);
                    }
                    continue;
                }

                if (attr.Arguments.Count != 1 && !attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase)) continue; // arity already reported

                string target = attr.Arguments.Count == 1 ? attr.Arguments[0].Trim() : "";
                if (target.Length >= 2 && target[0] == '"' && target[^1] == '"')
                    target = target[1..^1];

                // ── Shared facade shape checks ────────────────────────────
                // ClrImport instance facades may declare instance fields (they
                // map to CLR instance fields/properties) and a constructor
                // (mapped to the CLR constructor); NativeBinding and DllImport
                // remain pure static facades. Only flag fields/ctors that
                // clash with a facade that cannot host them.
                if (contract.Fields.Count > 0 && !attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase))
                    Error($"Native-import contract '{contract.Name}' cannot have fields", contract.Line, contract.Column);
                if (contract.Constructors.Count > 0 && !attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase))
                    Error($"Native-import contract '{contract.Name}' cannot declare constructors", contract.Line, contract.Column);

                foreach (var member in contract.Members)
                {
                    if (member is FunctionDeclaration func)
                    {
                        if (func.Body != null && func.Body.Statements.Count > 0)
                            Error($"Native-import method '{contract.Name}.{func.Name}' must have an empty body", func.Line, func.Column);
                    }
                }

                if (attr.Name.Equals("NativeBinding", StringComparison.OrdinalIgnoreCase))
                {
                    ValidateNativeBindingContract(contract, target, attr);
                }
                else if (attr.Name.Equals("ClrImport", StringComparison.OrdinalIgnoreCase))
                {
                    // Type name: positional arg OR named 'Type' arg
                    string clrTypeName;
                    if (attr.Arguments.Count == 1)
                        clrTypeName = target; // already unquoted above
                    else if (attr.NamedArguments.TryGetValue("Type", out var namedType))
                    {
                        clrTypeName = namedType;
                        if (clrTypeName.Length >= 2 && clrTypeName[0] == '"' && clrTypeName[^1] == '"')
                            clrTypeName = clrTypeName[1..^1];
                    }
                    else
                        continue; // validation error already reported
                    ValidateClrImportContract(contract, clrTypeName, attr);
                }
                else
                {
                    contract.DllImportLibrary = target;
                }
            }

            // Auto-shadow: contracts without explicit ShadowBinding but name matches host wire name
            _symbolTable.BuildShadowMap();
        }

        private void ValidateNativeBindingContract(ContractDeclaration contract, string bindingName, AttributeUsage attr)
        {
            if (!_symbolTable.IsBoundModule(bindingName))
            {
                Error(
                    $"NativeBinding module '{bindingName}' is not a registered binding (check bindingAssemblies)",
                    attr.Line, attr.Column);
                return;
            }

            contract.NativeBindingName = bindingName;

            // The parser marks non-static members as instance methods only
            // for contracts with fields; native-bound contracts are pure
            // facades (no fields), so mark their methods as instance here.
            foreach (var member in contract.Members)
            {
                if (member is FunctionDeclaration f && !f.IsStatic)
                    f.IsInstance = true;
            }

            foreach (var member in contract.Members)
            {
                if (member is not FunctionDeclaration func) continue;
                if (!_symbolTable.TryGetMethod(bindingName, func.Name, out _))
                    Error($"Native binding '{bindingName}' has no method named '{func.Name}'", func.Line, func.Column);
            }
        }

        private void ValidateClrImportContract(ContractDeclaration contract, string clrTypeName, AttributeUsage attr)
        {
            contract.ClrImportType = clrTypeName;

            // Check for optional Path named argument (project-local assembly)
            string? assemblyPath = null;
            if (attr.NamedArguments.TryGetValue("Path", out var pathValue))
            {
                // Strip quotes if present
                if (pathValue.Length >= 2 && pathValue[0] == '"' && pathValue[^1] == '"')
                    pathValue = pathValue[1..^1];
                assemblyPath = pathValue;
                contract.AssemblyImportPath = assemblyPath;
            }

            // A ClrImport contract that declares instance fields/methods is an
            // *instance facade*: its non-static `fn`s bind to CLR instance
            // methods, its fields bind to CLR instance fields/properties, and a
            // constructor binds to the CLR constructor. A facade with only
            // static CLR methods (the common System.Math-style case) treats
            // members written without `static` as static too.
            bool hasInstanceFields = contract.Fields.Any(f => !f.IsStatic);

            // Best-effort compile-time check: try to resolve the CLR type.
            Type? clrType = null;

            // Normalize generic import: contract Foo<T> : ClrImport("System.Collections.Generic.List") -> List`1
            string effectiveClrName = clrTypeName;
            if (contract.IsGeneric && !effectiveClrName.Contains('`') && !effectiveClrName.Contains('<'))
            {
                effectiveClrName = effectiveClrName + "`" + contract.TypeParameters.Count;
            }
            else if (effectiveClrName.Contains('<'))
            {
                int lt = effectiveClrName.IndexOf('<');
                int gt = effectiveClrName.LastIndexOf('>');
                if (lt > 0 && gt > lt)
                {
                    string baseName = effectiveClrName[..lt].Trim();
                    string inner = effectiveClrName[(lt+1)..gt].Trim();
                    int arity = inner.Length == 0 ? 0 : inner.Split(',').Length;
                    string tickName = baseName + "`" + arity;
                    // Keep tick name for lookup; generic args are on contract side
                    effectiveClrName = tickName;
                }
            }

            if (assemblyPath != null)
            {
                // Project-local assembly: resolve relative to the FILE containing
                // this <ClrImport>, not the main source file. This ensures binding
                // facades in .purr/packages/lib/ resolve '../bindings/X.dll' correctly
                // relative to their own location rather than scripts/Main.ct's dir.
                string? fileDir = !string.IsNullOrEmpty(contract.SourceFile)
                    ? contract.SourceFile
                    : _mainSourceFile;
                var sourceDir = !string.IsNullOrEmpty(fileDir)
                    ? Path.GetDirectoryName(fileDir)
                    : Environment.CurrentDirectory;
                var fullPath = Path.IsPathRooted(assemblyPath)
                    ? assemblyPath
                    : Path.Combine(sourceDir ?? ".", assemblyPath);
                System.Reflection.Assembly? importedAssembly = null;
                if (_metadata != null)
                    importedAssembly = _metadata.ResolveAssembly(assemblyPath, sourceDir);
                if (importedAssembly == null && File.Exists(fullPath))
                {
                    _diagnostics.AddWarning(
                        $"ClrImport could not load assembly '{assemblyPath}': metadata not available",
                        attr.Line, attr.Column, contract.SourceFile);
                    return;
                }
                if (importedAssembly == null)
                {
                    Error(
                        $"ClrImport assembly '{assemblyPath}' not found in source directory '{sourceDir}' " +
                        "or among the project's restored/reference assemblies",
                        attr.Line, attr.Column, contract.SourceFile);
                    return;
                }
                try
                {
                    clrType = ResolveWithTickFallback(importedAssembly, effectiveClrName) ?? importedAssembly.GetType(clrTypeName);
                }
                catch (Exception ex)
                {
                    _diagnostics.AddWarning(
                        $"ClrImport could not load assembly '{assemblyPath}': {ex.Message}",
                        attr.Line, attr.Column, contract.SourceFile);
                    return;
                }
            }
            else
            {
                clrType = ResolveClrTypeWithFallback(effectiveClrName) ?? TryResolveTickFallback(effectiveClrName);
                if (clrType == null && effectiveClrName != clrTypeName)
                {
                    try { clrType = Type.GetType(clrTypeName); } catch { }
                }
            }

            if (clrType == null)
            {
                _diagnostics.AddWarning(
                    $"ClrImport type '{clrTypeName}' is not resolvable at compile time — the runtime host must have it loaded (use a BCL type, an assembly-qualified name, a --bind assembly, or Path: \"assembly.dll\")",
                    attr.Line, attr.Column);
                return;
            }

            if (!hasInstanceFields)
            {
                // Interfaces and field-less classes (e.g. a generated facade
                // for IComponent) are still instance surfaces when the CLR
                // type actually declares those methods on instances. Only
                // force plain `fn`s static when they are not CLR instance
                // methods (hand-written static facades like System.Math).
                bool keepInstance = contract.Members
                    .OfType<FunctionDeclaration>()
                    .Where(f => !f.IsStatic)
                    .Any(f => clrType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                        .Any(m => m.Name.Equals(f.Name, StringComparison.Ordinal)
                               && m.GetParameters().Length == f.Parameters.Count));
                if (keepInstance)
                {
                    hasInstanceFields = true;
                }
                else
                {
                    foreach (var member in contract.Members)
                    {
                        if (member is FunctionDeclaration f && !f.IsStatic)
                            f.IsStatic = true;
                    }
                }
            }

            foreach (var member in contract.Members)
            {
                if (member is not FunctionDeclaration func) continue;

                bool isInstance = !func.IsStatic;
                var overloads = clrType
                    .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static)
                    .Where(m => m.Name.Equals(func.Name, StringComparison.Ordinal))
                    .Where(m => m.IsStatic == !isInstance)
                    .ToList();

                if (isInstance && !hasInstanceFields)
                    continue; // treated as static below (force-static path)

                // Older compiled facade modules lost the instance/static flag
                // on field-less CLR types (interfaces such as IComponent).
                // Repair the synthesized declaration in place when the CLR
                // method exists only with the opposite staticness.
                if (overloads.Count == 0 && contract.IsExternal)
                {
                    var opposite = clrType
                        .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static)
                        .Where(m => m.Name.Equals(func.Name, StringComparison.Ordinal))
                        .Where(m => m.IsStatic == isInstance)
                        .ToList();
                    if (opposite.Count > 0)
                    {
                        func.IsStatic = !func.IsStatic;
                        func.IsInstance = !func.IsStatic;
                        isInstance = !func.IsStatic;
                        if (isInstance) hasInstanceFields = true;
                        overloads = opposite;
                    }
                }

                if (overloads.Count == 0)
                {
                    // Compiled facade modules are trusted generated artifacts;
                    // an older package can carry members (or staticness) that
                    // no longer match the current assembly (e.g. extension
                    // methods folded into an interface facade). Do not turn
                    // that into a compiler storm in consuming projects.
                    if (contract.IsExternal) continue;
                    Error($"ClrImport type '{clrTypeName}' has no public {(isInstance ? "instance" : "static")} method named '{func.Name}'", func.Line, func.Column);
                    continue;
                }

                if (!overloads.Any(m => m.GetParameters().Length == func.Parameters.Count))
                {
                    var arities = string.Join(" or ", overloads.Select(m => m.GetParameters().Length.ToString()).Distinct());
                    Error(
                        $"ClrImport method '{clrTypeName}.{func.Name}' takes {arities} argument(s), got {func.Parameters.Count}",
                        func.Line, func.Column);
                    continue;
                }
            }

            // Validate a declared constructor against the CLR constructor arity.
            foreach (var ctor in contract.Constructors)
            {
                var ctors = clrType.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .Where(c => !c.IsStatic)
                    .ToList();
                if (ctors.Count == 0)
                {
                    Error($"ClrImport type '{clrTypeName}' has no public constructor", ctor.Line, ctor.Column);
                    continue;
                }
                if (!ctors.Any(c => c.GetParameters().Length == ctor.Parameters.Count))
                {
                    var arities = string.Join(" or ", ctors.Select(c => c.GetParameters().Length.ToString()).Distinct());
                    Error(
                        $"ClrImport constructor '{clrTypeName}' takes {arities} argument(s), got {ctor.Parameters.Count}",
                        ctor.Line, ctor.Column);
                }
            }
        }

        private Type? ResolveClrTypeWithFallback(string name)
        {
            if (_metadata != null)
            {
                var mt = _metadata.FindType(name);
                if (mt != null) return mt;
            }
            try { var t = Type.GetType(name); if (t != null) return t; } catch { }
            foreach (var suffix in new[] { ", System.Runtime", ", System.Private.CoreLib", ", mscorlib", ", System.Collections", ", netstandard" })
            {
                try { var t = Type.GetType(name + suffix); if (t != null) return t; } catch { }
            }
            // Scan loaded assemblies for name (with or without tick)
            string baseName = name.Contains('`') ? name[..name.IndexOf('`')] : name;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(name);
                    if (t != null) return t;
                    // try scanning all types matching short name + tick
                    foreach (var tt in asm.GetTypes())
                    {
                        if (tt.FullName == name || tt.Name == name || tt.FullName?.StartsWith(name + ",", StringComparison.Ordinal) == true)
                            return tt;
                    }
                }
                catch { }
            }
            return null;
        }

        private Type? TryResolveTickFallback(string name)
        {
            if (name.Contains('`')) return null;
            // Try adding `1..`4 tick variants
            for (int i = 1; i <= 4; i++)
            {
                var tick = name + "`" + i;
                var t = ResolveClrTypeWithFallback(tick);
                if (t != null) return t;
            }
            return null;
        }

        private static Type? ResolveWithTickFallback(System.Reflection.Assembly asm, string name)
        {
            var t = asm.GetType(name);
            if (t != null) return t;
            if (!name.Contains('`'))
            {
                for (int i = 1; i <= 4; i++)
                {
                    t = asm.GetType(name + "`" + i);
                    if (t != null) return t;
                }
            }
            return null;
        }

        private void AnalyzeConstructor(ConstructorDeclaration ctor)
        {
            _scopes.Clear();
            _varMutability.Clear();
            _scopes.Push(new Dictionary<string, VariableDeclaration>());
            _varMutability.Push(new Dictionary<string, bool>());
            BeginFunctionFrame();
            _currentReturnType = null;
            _currentSourceFile = ctor.SourceFile;
            // Generic contract constructors reference the type params (T).
            if (_currentContractName != null && FindGenericContract(_currentContractName) is { } ctorGenContract)
                PushTypeParams(ctorGenContract.TypeParameters);

            foreach (var param in ctor.Parameters)
            {
                var paramType = ResolveTypeDescriptor(param.Type);
                if (!paramType.IsEmpty && !IsValidTypeInContext(paramType))
                {
                    Error($"Unknown type '{paramType}' for parameter '{param.Name}'", param.Line, param.Column);
                }
                DeclareVariable(param.Name, paramType, param.Line, param.Column, trackUsage: false);
            }

            if (ctor.Body != null)
            {
                AnalyzeStatement(ctor.Body);
            }

            // Analyze design-by-contract pre-conditions on constructors
            AnalyzeRequiresClauses(ctor.Requires, null);

            if (_currentContractName != null && FindGenericContract(_currentContractName) != null)
                PopTypeParams();
            _scopes.Pop();
            _varMutability.Pop();
            EndFunctionFrame();
        }

        private void AnalyzeFunction(FunctionDeclaration func)
        {
            _currentIsInstance = func.IsInstance;
            _currentContractName = func.ContractName;
            _currentSourceFile = func.SourceFile;
            _scopes.Clear();
            _varMutability.Clear();
            _scopes.Push(new Dictionary<string, VariableDeclaration>());
            _varMutability.Push(new Dictionary<string, bool>());
            BeginFunctionFrame();
            PushTypeParams(func.TypeParameters);

            foreach (var param in func.Parameters)
            {
                var paramType = ResolveTypeDescriptor(param.Type);
                if (!IsValidTypeInContext(paramType))
                {
                    Error($"Unknown type '{paramType}' for parameter '{param.Name}'", param.Line, param.Column);
                }
                DeclareVariable(param.Name, paramType, param.Line, param.Column, trackUsage: false);
            }

            // C#-style entry point: `Main()` or `Main(args: string[])`.
            if (func.Name == "Main" && func.IsStatic)
            {
                if (func.Parameters.Count > 1)
                {
                    Error("Entry point 'Main' may take at most one parameter (a string[] of command-line arguments)", func.Line, func.Column);
                }
                else if (func.Parameters.Count == 1)
                {
                    var p = func.Parameters[0];
                    bool isStringArray = p.Type is TypeDescriptor.ArrayOf arr
                        && arr.Element is TypeDescriptor.Named en
                        && en.Name.Equals("string", StringComparison.OrdinalIgnoreCase);
                    if (!isStringArray)
                    {
                        Error("Entry point 'Main' parameter must be of type 'string[]'", p.Line, p.Column);
                    }
                }
            }

            if (func.ReturnType != null)
            {
                func.ReturnType = ResolveTypeDescriptor(func.ReturnType);
                if (!IsValidTypeInContext(func.ReturnType))
                {
                    Error($"Unknown return type '{func.ReturnType}' for function '{func.Name}'", func.Line, func.Column);
                }
            }

            _currentReturnType = func.ReturnType;
            if (func.Body != null)
            {
                AnalyzeStatement(func.Body);
            }
            _currentReturnType = null;

            // Analyze design-by-contract clauses
            AnalyzeRequiresClauses(func.Requires, func);
            AnalyzeEnsuresClauses(func.Ensures, func);

            EmitFunctionWarnings(func);
            PopTypeParams();
            _scopes.Pop();
            _varMutability.Pop();
            EndFunctionFrame();
        }

        private void DeclareVariable(string name, TypeDescriptor type, int line, int column, bool trackUsage = true, bool warnOnShadow = true, bool isMutable = true, bool suppressTypeValidation = false)
        {
            // Resolve short/dotted type names through namespaces/imports so
            // annotations like `var t: Terminal.Terminal` validate and match
            // the emitted wire names. Recurses into generic arguments and array
            // element types (e.g. List<int> -> ObjektRT.std.Generics.List<int>).
            type = ResolveTypeDescriptor(type);

            if (!suppressTypeValidation && !IsValidTypeInContext(type))
            {
                Error($"Unknown type '{type}'", line, column);
            }

            var currentScope = _scopes.Peek();
            if (currentScope.ContainsKey(name))
            {
                Error($"Variable '{name}' is already defined in this scope.", line, column);
            }
            else
            {
                // A declaration that hides a name from an enclosing scope is
                // usually a bug — warn (C#/Java both flag this). Lambda
                // parameters are exempt: `fun x -> x + 1` shadowing an outer
                // `x` is idiomatic.
                if (warnOnShadow && _scopes.Count >= 2 && IsDeclaredInOuterScope(name))
                {
                    Warn($"Variable '{name}' shadows a declaration in an outer scope", line, column);
                }

                // We use a dummy VariableDeclaration for tracking
                currentScope[name] = new VariableDeclaration(name, type, null, line, column);

                // Track mutability for let vs var enforcement.
                _varMutability.Peek()[name] = isMutable;

                if (trackUsage)
                    _fnDeclared.Add((name, line, column));
            }
        }

        private bool IsDeclaredInOuterScope(string name)
        {
            var arr = _scopes.ToArray();   // index 0 = innermost
            for (int i = 1; i < arr.Length; i++)
            {
                if (arr[i].ContainsKey(name)) return true;
            }
            return false;
        }

        /// <summary>Adds an error attributed to the file currently being analyzed,
        /// unless the call site names a file explicitly.</summary>
        private void Error(string message, int line, int column, string? sourceFile = null)
            => _diagnostics.AddError(message, line, column, sourceFile ?? _currentSourceFile ?? _mainSourceFile, code: "CT3000");

        /// <summary>Adds a warning attributed to the file currently being analyzed.</summary>
        private void Warn(string message, int line, int column)
            => _diagnostics.AddWarning(message, line, column, _currentSourceFile, code: "CT4000");

        // ── Function-local usage frames (unused locals, missing returns) ──

        private void BeginFunctionFrame()
        {
            _fnReadNames.Clear();
            _fnWrittenNames.Clear();
            _fnDeclared.Clear();
        }

        private void EndFunctionFrame()
        {
            _fnReadNames.Clear();
            _fnWrittenNames.Clear();
            _fnDeclared.Clear();
        }

        private void EmitFunctionWarnings(FunctionDeclaration func)
        {
            // Unused locals: declared but never read.
            foreach (var (name, line, column) in _fnDeclared)
            {
                if (!_fnReadNames.Contains(name) && _fnWrittenNames.Contains(name))
                {
                    Warn($"Variable '{name}' is assigned but its value is never used", line, column);
                }
                else if (!_fnReadNames.Contains(name))
                {
                    Warn($"Variable '{name}' is declared but never used", line, column);
                }
            }

            // Missing return: a non-void function that can fall off the end.
            // Native-import facade methods are declarations only (empty body,
            // dispatch to a host binding / CLR type / native library) — their
            // declared return types come from the target, so a missing return
            // is expected, not a bug.
            bool isNativeFacade = func.ContractName != null
                && _contractsByName.TryGetValue(func.ContractName, out var declaringContract)
                && (declaringContract.NativeBindingName != null
                    || declaringContract.ClrImportType != null
                    || declaringContract.DllImportLibrary != null);
            // Shadowed bodyless methods are emitted as native stubs that
            // forward to the host binding — the declared return type comes
            // from the host, so a missing return is expected here too.
            bool isShadowForwarder = func.ContractName != null
                && _contractsByName.TryGetValue(func.ContractName, out var shadowContract)
                && shadowContract.IsShadowed
                && shadowContract.ShadowTarget != null
                && func.Body is { Statements.Count: 0 };
            if (!isNativeFacade
                && !isShadowForwarder
                && func.Body != null
                && func.ReturnType is TypeDescriptor.Named retNamed
                && !string.Equals(retNamed.Name, "void", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(retNamed.Name, "null", StringComparison.OrdinalIgnoreCase)
                && CanFallThrough(func.Body))
            {
                Warn(
                    $"Function '{func.Name}' declares return type '{retNamed.Name}' but not all code paths return a value",
                    func.Line, func.Column);
            }
        }

        /// <summary>True when control can reach the end of a statement (i.e. it doesn't always return/break/continue).</summary>
        private static bool CanFallThrough(Statement? s) => s switch
        {
            null => true,
            BlockStatement b => b.Statements.Count == 0 || CanFallThrough(b.Statements[^1]),
            ReturnStatement => false,
            BreakStatement => false,
            ContinueStatement => false,
            ExpressionStatement => true,
            VariableDeclaration => true,
            IfStatement i => i.ElseBranch == null
                || CanFallThrough(i.ThenBranch)
                || CanFallThrough(i.ElseBranch),
            WhileStatement w => !IsAlwaysTrueCondition(w.Condition) || CanFallThrough(w.Body),
            ForStatement f => (f.Condition != null && !IsAlwaysTrueCondition(f.Condition)) || CanFallThrough(f.Body),
            SwitchStatement sw => !(sw.Cases.Count > 0
                && sw.Cases.Any(c => !CanFallThrough(c.Statements))
                && sw.Cases.Any(c => (c.Value == null && c.StringValue == null) && !CanFallThrough(c.Statements))),
            ThrowStatement => false,
            TryStatement t => CanFallThrough(t.TryBlock)
                || t.CatchClauses.Count > 0
                || (t.FinallyBlock != null && CanFallThrough(t.FinallyBlock)),
            _ => true,
        };

        private static bool CanFallThrough(IReadOnlyList<Statement> statements)
            => statements.Count == 0 || CanFallThrough(statements[^1]);

        private static bool IsAlwaysTrueCondition(Expression? e)
            => e is LiteralExpression lit && lit.Value switch
            {
                bool b => b,
                int i => i != 0,
                double d => d != 0.0,
                _ => false
            };

        private void AnalyzeStatement(Statement statement)
        {
            switch (statement)
            {
                case BlockStatement block:
                    _scopes.Push(new Dictionary<string, VariableDeclaration>());
                    _varMutability.Push(new Dictionary<string, bool>());
                    bool reachable = true;
                    foreach (var stmt in block.Statements)
                    {
                        if (!reachable)
                        {
                            Warn("Unreachable code — this statement follows a 'return', 'break', or 'continue'", stmt.Line, stmt.Column);
                        }
                        else if (!CanFallThrough(stmt))
                        {
                            reachable = false;
                        }
                        AnalyzeStatement(stmt);
                    }
                    _scopes.Pop();
                    _varMutability.Pop();
                    break;
                case ExpressionStatement exprStmt:
                    AnalyzeExpression(exprStmt.Expression);
                    break;
                case VariableDeclaration varDecl:
                    // Analyze the initializer first so calls get symbol-linked and
                    // their return types are available for inference.
                    bool hadExplicitType = !varDecl.Type.IsEmpty;
                    int initializerErrors = _diagnostics.ErrorCount;
                    if (varDecl.Initializer != null)
                        AnalyzeExpression(varDecl.Initializer);
                    else if (!varDecl.IsMutable && varDecl.Type.IsEmpty)
                    {
                        // Immutable variables without explicit type MUST have initializer
                        // to infer the type. Mutable variables can be uninitialized.
                        Error(
                            $"Variable '{varDecl.Name}' requires an initializer to infer its type (or use explicit type annotation)",
                            varDecl.Line, varDecl.Column);
                    }

                    // Destructuring: var (a, b) = f(); — bind each name to the
                    // corresponding tuple element type.
                    if (varDecl.Names.Count > 0)
                    {
                        var tupleType = varDecl.Initializer != null ? InferType(varDecl.Initializer) : null;
                        if (tupleType is TypeDescriptor.Tuple tuple)
                        {
                            for (int i = 0; i < varDecl.Names.Count; i++)
                            {
                                var elemType = i < tuple.Elements.Count ? tuple.Elements[i] : TypeDescriptor.Empty;
                                DeclareVariable(varDecl.Names[i], elemType, varDecl.Line, varDecl.Column, isMutable: varDecl.IsMutable);
                            }
                        }
                        else
                        {
                            Error(
                                $"Cannot destructure a value of type '{(tupleType?.ToString() ?? "unknown")}' — expected a tuple return",
                                varDecl.Line, varDecl.Column);
                        }
                        break;
                    }

                    if (varDecl.Type.IsEmpty)
                    {
                        if (varDecl.Initializer != null)
                        {
                            varDecl.Type = InferType(varDecl.Initializer) ?? TypeDescriptor.Empty;
                        }
                    }
                    else
                    {
                        // Resolve explicit annotations (including generic instances
                        // and arrays) through namespaces/imports so the AST (and
                        // thus codegen) carries the wire name and the import is
                        // marked used.
                        varDecl.Type = ResolveTypeDescriptor(varDecl.Type);
                    }

                    if (varDecl.Type.IsEmpty)
                    {
                        Error($"Variable '{varDecl.Name}' must have an explicit type (using 'var name: type').", varDecl.Line, varDecl.Column);
                    }
                    else if (varDecl.Initializer != null)
                    {
                        var initType = InferType(varDecl.Initializer);
                        if (initType != null)
                            CheckInitializerAssignable(varDecl.Name, varDecl.Type, initType, varDecl.Line, varDecl.Column);
                    }

                    // An inferred type came from a broken initializer — the
                    // initializer's own diagnostic already explains the problem;
                    // don't add a second "Unknown type" cascade here.
                    bool typeCameFromBrokenInitializer = !hadExplicitType && _diagnostics.ErrorCount > initializerErrors;
                    DeclareVariable(varDecl.Name, varDecl.Type, varDecl.Line, varDecl.Column,
                        isMutable: varDecl.IsMutable, suppressTypeValidation: typeCameFromBrokenInitializer);
                    break;
                case IfStatement ifStmt:
                    AnalyzeConditionWarnings("if", ifStmt.Condition, ifStmt.Line, ifStmt.Column);
                    AnalyzeExpression(ifStmt.Condition);
                    AnalyzeStatement(ifStmt.ThenBranch);
                    if (ifStmt.ElseBranch != null)
                        AnalyzeStatement(ifStmt.ElseBranch);
                    if (IsEmptyBlock(ifStmt.ThenBranch) || (ifStmt.ElseBranch != null && IsEmptyBlock(ifStmt.ElseBranch)))
                        Warn("Empty block — the branch does nothing", ifStmt.Line, ifStmt.Column);
                    break;
                case WhileStatement whileStmt:
                    AnalyzeConditionWarnings("while", whileStmt.Condition, whileStmt.Line, whileStmt.Column);
                    AnalyzeExpression(whileStmt.Condition);
                    AnalyzeStatement(whileStmt.Body);
                    if (IsEmptyBlock(whileStmt.Body))
                        Warn("Empty loop body — the loop does nothing", whileStmt.Line, whileStmt.Column);
                    break;
                case ForInStatement forIn:
                    AnalyzeForInStatement(forIn);
                    break;
                case ForStatement forStmt:
                    // The loop variable is scoped to the loop itself (like C),
                    // so two sequential 'for (var i = ...)' loops don't collide.
                    _scopes.Push(new Dictionary<string, VariableDeclaration>());
                    _varMutability.Push(new Dictionary<string, bool>());
                    if (forStmt.Condition != null)
                        AnalyzeConditionWarnings("for", forStmt.Condition, forStmt.Line, forStmt.Column);
                    if (forStmt.Initializer != null)
                    {
                        if (forStmt.Initializer is BlockStatement initBlock)
                        {
                            // foreach desugar: the temp declarations live in a
                            // block initializer — analyze them FLAT into the
                            // loop's own scope so the condition/update can see
                            // the temps (a nested scope would hide them).
                            foreach (var s in initBlock.Statements)
                                AnalyzeStatement(s);
                        }
                        else
                        {
                            AnalyzeStatement(forStmt.Initializer);
                        }
                    }
                    if (forStmt.Condition != null)
                        AnalyzeExpression(forStmt.Condition);
                    AnalyzeStatement(forStmt.Body);
                    if (forStmt.Update != null)
                        AnalyzeExpression(forStmt.Update);
                    _scopes.Pop();
                    _varMutability.Pop();
                    if (IsEmptyBlock(forStmt.Body))
                        Warn("Empty loop body — the loop does nothing", forStmt.Line, forStmt.Column);
                    break;
                case BreakStatement:
                case ContinueStatement:
                    break;
                case ReturnStatement retStmt:
                    if (retStmt.Value != null)
                        AnalyzeExpression(retStmt.Value);
                    else if (_currentReturnType is TypeDescriptor.Named retVoid
                             && !string.Equals(retVoid.Name, "void", StringComparison.OrdinalIgnoreCase)
                             && !string.Equals(retVoid.Name, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        Warn(
                            $"'return' with no value in a function returning '{retVoid.Name}'",
                            retStmt.Line, retStmt.Column);
                    }
                    break;
                case SwitchStatement sw:
                    AnalyzeExpression(sw.Expression);
                    foreach (var @case in sw.Cases)
                    {
                        foreach (var stmt in @case.Statements)
                            AnalyzeStatement(stmt);
                    }
                    if (sw.Cases.Count == 0)
                        Warn("Switch statement has no cases", sw.Line, sw.Column);
                    break;
                case TryStatement tryStmt:
                    AnalyzeStatement(tryStmt.TryBlock);
                    foreach (var cc in tryStmt.CatchClauses)
                    {
                        // Register the exception variable in its own scope so
                        // references resolve and unused-var analysis is scoped.
                        _scopes.Push(new Dictionary<string, VariableDeclaration>());
                        _varMutability.Push(new Dictionary<string, bool>());
                        if (!string.IsNullOrEmpty(cc.ExceptionVar))
                        {
                            var decl = new VariableDeclaration(cc.ExceptionVar, new TypeDescriptor.Named("object"), null,
                                cc.Line, cc.Column) { IsMutable = false };
                            _scopes.Peek()[cc.ExceptionVar] = decl;
                            _varMutability.Peek()[cc.ExceptionVar] = false;
                        }
                        AnalyzeStatement(cc.Body);
                        _scopes.Pop();
                        _varMutability.Pop();
                    }
                    if (tryStmt.FinallyBlock != null)
                        AnalyzeStatement(tryStmt.FinallyBlock);
                    break;
                case ThrowStatement throwStmt:
                    AnalyzeExpression(throwStmt.Value);
                    break;
            }
        }

        private void AnalyzeConditionWarnings(string kind, Expression condition, int line, int column)
        {
            // Assignment used as a condition is almost always '==' meant.
            if (condition is BinaryExpression condBin && condBin.Operator == "=")
            {
                Warn($"'{kind}' condition is an assignment — did you mean '=='?", line, column);
            }
            // Literal conditions: if (true), for (; 1;), while (false) — dead logic.
            else if (condition is LiteralExpression condLit)
            {
                bool always = condLit.Value switch
                {
                    bool b => b,
                    int i => i != 0,
                    double d => d != 0.0,
                    _ => false
                };
                if (kind == "while" && always) return;   // while (true) is idiomatic
                Warn($"'{kind}' condition is always {(always ? "true" : "false")}", line, column);
            }
        }

        private static bool IsEmptyBlock(Statement? s)
            => s is BlockStatement b && b.Statements.Count == 0;

        // ── for-in iteration (FEATURE_PROPOSALS §5) ────────────────────

        /// <summary>
        /// Analyzes <c>for x in iterable</c> (and the colon <c>foreach</c> form,
        /// which parses to the same node): scopes the loop variable to the
        /// loop, resolves the iterable's element type, and records the
        /// iteration protocol for codegen. Protocols, in order: array index
        /// loop, string characters, then the
        /// .NET-foreach-style enumerator pattern — any contract with
        /// <c>GetEnumerator()</c> returning a contract with
        /// <c>MoveNext() -&gt; bool</c> and <c>Current()</c>. The prelude
        /// <c>Range</c> type and <c>Dict&lt;K,V&gt;</c>'s
        /// <c>KeyValuePair&lt;K,V&gt;</c> elements flow through the same
        /// machinery as user types. The <c>(k, v)</c> pair form binds
        /// <c>element.Key</c>/<c>element.Value</c> (fields on the element type).
        /// </summary>
        private void AnalyzeForInStatement(ForInStatement stmt)
        {
            _scopes.Push(new Dictionary<string, VariableDeclaration>());
            _varMutability.Push(new Dictionary<string, bool>());

            AnalyzeExpression(stmt.Iterable);
            var iterType = InferType(stmt.Iterable) ?? TypeDescriptor.Empty;
            stmt.IterableType = iterType;

            TypeDescriptor? elem = null;
            bool pairForm = stmt.ValueVariable != null;

            void PairFormError(string what)
            {
                Error(
                    $"The (key, value) pair form requires elements with Key and Value fields — {what}",
                    stmt.Line, stmt.Column);
            }

            switch (iterType)
            {
                case TypeDescriptor.ArrayOf arr:
                    stmt.Kind = IterationKind.Array;
                    elem = arr.Element;
                    if (pairForm)
                        PairFormError("arrays iterate their elements directly — use 'for x in arr'");
                    break;

                case TypeDescriptor.Named named when named.IsString:
                    stmt.Kind = IterationKind.StringChars;
                    elem = new TypeDescriptor.Named("string");
                    if (pairForm)
                        PairFormError("a string iterates its characters — use 'for c in str'");
                    break;

                case TypeDescriptor.GenericInstance g:
                    elem = AnalyzeForInPattern(stmt, iterType, pairForm, PairFormError)
                        ?? new TypeDescriptor.Named("object");
                    break;

                default:
                    elem = AnalyzeForInPattern(stmt, iterType, pairForm, PairFormError)
                        ?? new TypeDescriptor.Named("object");
                    break;
            }

            stmt.ResolvedElementType = elem ?? TypeDescriptor.Empty;
            stmt.IsArray = stmt.Kind == IterationKind.Array;

            DeclareVariable(stmt.Variable, stmt.ResolvedElementType, stmt.Line, stmt.Column, warnOnShadow: false);
            if (pairForm)
                DeclareVariable(stmt.ValueVariable!, stmt.ResolvedValueType ?? new TypeDescriptor.Named("object"), stmt.Line, stmt.Column, warnOnShadow: false);

            AnalyzeStatement(stmt.Body);

            if (IsEmptyBlock(stmt.Body))
                Warn("Empty loop body — the loop does nothing", stmt.Line, stmt.Column);

            _scopes.Pop();
            _varMutability.Pop();
        }

        /// <summary>Finds the contract behind a (possibly generic) type descriptor.</summary>
        private ContractDeclaration? FindContractForType(TypeDescriptor type)
        {
            return type switch
            {
                TypeDescriptor.Named n => FindContract(n.Name),
                TypeDescriptor.GenericInstance g => FindContract(g.Name),
                _ => null
            };
        }

        /// <summary>
        /// Resolves the enumerator-pattern protocol for an iterable type:
        /// <c>GetEnumerator()</c> on the type, <c>MoveNext()</c>/<c>Current()</c>
        /// on the returned enumerator contract, with generic type parameters
        /// substituted from the iterable/enumerator instantiations. Records
        /// everything codegen needs on the statement and returns the element
        /// type (null when resolution failed; an error is already reported).
        /// </summary>
        private TypeDescriptor? AnalyzeForInPattern(
            ForInStatement stmt,
            TypeDescriptor iterType,
            bool pairForm,
            Action<string> pairFormError)
        {
            stmt.Kind = IterationKind.Pattern;

            void Fail(string message)
            {
                Error(
                    $"Cannot iterate '{iterType}' — {message}. Iteration requires an array, a string, a range, or a contract with GetEnumerator() returning an enumerator with MoveNext() -> bool and Current()",
                    stmt.Line, stmt.Column);
            }

            var contract = FindContractForType(iterType);
            if (contract == null)
            {
                Fail($"'{iterType}' is not a contract type");
                return null;
            }

            var getEnum = FindMethodIncludingBase(contract, "GetEnumerator", instanceOnly: true, argCount: 0);
            if (getEnum == null || getEnum.Parameters.Count != 0)
            {
                Fail($"'{contract.Name}' has no GetEnumerator()");
                return null;
            }
            if (getEnum.ReturnType == null || getEnum.ReturnType.IsEmpty)
            {
                Fail($"'{contract.Name}.GetEnumerator()' must return an enumerator type");
                return null;
            }

            // Substitute the iterable's own type parameters (Bag<T>.GetEnumerator
            // returns BagEnum<T>) to get the concrete enumerator type.
            var enumType = getEnum.ReturnType;
            if (iterType is TypeDescriptor.GenericInstance iterGen && contract.IsGeneric)
                enumType = SubstituteType(enumType, TypeParamMap(contract, iterGen));

            var enumContract = FindContractForType(enumType);
            if (enumContract == null)
            {
                Fail($"enumerator type '{enumType}' is not a contract type");
                return null;
            }

            var moveNext = FindMethodIncludingBase(enumContract, "MoveNext", instanceOnly: true, argCount: 0);
            if (moveNext == null || moveNext.Parameters.Count != 0)
            {
                Fail($"enumerator '{enumContract.Name}' has no MoveNext()");
                return null;
            }
            if (moveNext.ReturnType is TypeDescriptor.Named mn
                && !mn.Name.Equals("bool", StringComparison.OrdinalIgnoreCase))
            {
                Fail($"enumerator '{enumContract.Name}.MoveNext()' must return bool");
                return null;
            }

            var current = FindMethodIncludingBase(enumContract, "Current", instanceOnly: true, argCount: 0);
            if (current == null || current.Parameters.Count != 0)
            {
                Fail($"enumerator '{enumContract.Name}' has no Current()");
                return null;
            }
            if (current.ReturnType == null)
            {
                Fail($"enumerator '{enumContract.Name}.Current()' must declare a return type");
                return null;
            }

            // Element type: Current()'s return with the enumerator's own type
            // parameters substituted from the concrete enumerator type.
            var elem = current.ReturnType;
            if (enumType is TypeDescriptor.GenericInstance enumGen && enumContract.IsGeneric)
                elem = SubstituteType(elem, TypeParamMap(enumContract, enumGen));

            stmt.EnumeratorType = enumType;
            stmt.GetEnumeratorContractName = getEnum.ContractName ?? contract.FullName;
            stmt.EnumeratorContractName = DeclaringContractName(enumContract, current);

            if (pairForm)
            {
                var elemContract = FindContractForType(elem);
                if (elemContract == null)
                {
                    pairFormError($"element type '{elem}' is not a contract with Key/Value fields");
                    return elem;
                }

                var keyDecl = FindFieldDeclaringContract(elemContract, "Key", staticOnly: false);
                var valDecl = FindFieldDeclaringContract(elemContract, "Value", staticOnly: false);
                if (keyDecl == null || valDecl == null)
                {
                    pairFormError($"'{elemContract.Name}' has no Key/Value fields — enumerate KeyValuePair<K, V> (like Dict<K, V> does) or use the single-variable form");
                    return elem;
                }

                IReadOnlyDictionary<string, TypeDescriptor> elemMap = new Dictionary<string, TypeDescriptor>();
                if (elem is TypeDescriptor.GenericInstance elemGen && elemContract.IsGeneric)
                    elemMap = TypeParamMap(elemContract, elemGen);

                var keyField = keyDecl.Fields.FirstOrDefault(f => f.Name == "Key");
                var valField = valDecl.Fields.FirstOrDefault(f => f.Name == "Value");
                stmt.ResolvedKeyType = keyField != null ? SubstituteType(keyField.Type, elemMap) : TypeDescriptor.Empty;
                stmt.ResolvedValueType = valField != null ? SubstituteType(valField.Type, elemMap) : TypeDescriptor.Empty;
                stmt.KeyFieldContractName = keyDecl.FullName;
                stmt.ValueFieldContractName = valDecl.FullName;
            }

            return elem;
        }

        private static string DeclaringContractName(ContractDeclaration fallback, FunctionDeclaration fn)
            => fn.ContractName ?? fallback.FullName;

        // ── Match expressions (FEATURE_PROPOSALS §1, §2) ───────────────

        /// <summary>
        /// Analyzes a match expression: resolves variant patterns against the
        /// scrutinee's sum type, scopes binding patterns to their arm,
        /// validates guards and results, and — when the scrutinee is a sum
        /// type with no wildcard/binding catch-all — checks exhaustiveness
        /// (every variant must be covered).
        /// </summary>
        private void AnalyzeMatchExpression(MatchExpression match)
        {
            AnalyzeExpression(match.Scrutinee);
            var scrutineeType = InferType(match.Scrutinee);

            // The sum base when the scrutinee is a variant-bearing type.
            ContractDeclaration? sumBase = null;
            if (scrutineeType is TypeDescriptor.Named sn && !sn.IsEmpty)
            {
                var c = FindContract(sn.Name);
                if (c != null)
                {
                    if (c.IsSumTypeBase) sumBase = c;
                    else if (c.SumTypeOf != null) sumBase = FindContract(c.SumTypeOf);
                }
            }
            match.SumTypeName = sumBase?.FullName ?? sumBase?.Name;

            var coveredVariants = new HashSet<string>(StringComparer.Ordinal);
            bool hasCatchAll = false;

            foreach (var arm in match.Arms)
            {
                // A bare identifier that names one of the sum's variants is a
                // fieldless variant pattern (`Unit => ...`), not a binding.
                if (sumBase != null)
                {
                    for (int pi = 0; pi < arm.Patterns.Count; pi++)
                    {
                        if (arm.Patterns[pi] is BindingPattern bp
                            && sumBase.SumVariants.Contains(bp.Name))
                        {
                            arm.Patterns[pi] = new VariantPattern(bp.Name, bp.Line, bp.Column);
                        }
                    }
                }

                foreach (var pattern in arm.Patterns)
                {
                    switch (pattern)
                    {
                        case LiteralPattern lit:
                            break;
                        case WildcardPattern:
                            hasCatchAll = true;
                            break;
                        case BindingPattern bind:
                            hasCatchAll = true;
                            arm.BoundNames[bind.Name] = scrutineeType ?? TypeDescriptor.Empty;
                            break;
                        case VariantPattern vp:
                        {
                            if (sumBase == null)
                            {
                                Error(
                                    $"Variant pattern '{vp.VariantName}(' requires a match over a sum type (declared with 'type ... {{ ... }}')",
                                    vp.Line, vp.Column);
                                break;
                            }
                            int idx = sumBase.SumVariants.IndexOf(vp.VariantName);
                            if (idx < 0)
                            {
                                Error(
                                    $"'{vp.VariantName}' is not a variant of sum type '{sumBase.Name}'",
                                    vp.Line, vp.Column);
                                break;
                            }
                            var variantContract = FindContract($"{sumBase.Name}.{vp.VariantName}");
                            if (variantContract == null) break;

                            vp.ResolvedVariantName = variantContract.FullName;
                            vp.VariantIndex = idx;
                            coveredVariants.Add(vp.VariantName);

                            var fields = variantContract.Fields.Where(f => !f.IsStatic).ToList();
                            if (vp.Arguments.Count > fields.Count)
                            {
                                Error(
                                    $"Variant '{vp.VariantName}' has {fields.Count} field(s), but the pattern binds {vp.Arguments.Count}",
                                    vp.Line, vp.Column);
                            }

                            for (int i = 0; i < vp.Arguments.Count && i < fields.Count; i++)
                            {
                                var sub = vp.Arguments[i];
                                var fieldType = fields[i].Type;
                                switch (sub)
                                {
                                    case WildcardPattern:
                                        break;
                                    case BindingPattern b:
                                        arm.BoundNames[b.Name] = fieldType;
                                        break;
                                    case VariantPattern nested:
                                        Error("Nested variant patterns are not supported yet", sub.Line, sub.Column);
                                        break;
                                    case LiteralPattern litSub:
                                        Error("Literal patterns inside variants are not supported yet", litSub.Line, litSub.Column);
                                        break;
                                }
                                vp.BoundFields.Add(fields[i].Name);
                            }
                            // A bare variant name with no parens still counts as
                            // covering the variant; with parens it must consume
                            // all fields positionally.
                            if (vp.Arguments.Count == 0)
                            {
                                foreach (var f in fields)
                                    vp.BoundFields.Add(f.Name);
                            }
                            break;
                        }
                    }
                }

                // Bindings + guard + result are analyzed in an arm-local scope.
                _scopes.Push(new Dictionary<string, VariableDeclaration>());
                _varMutability.Push(new Dictionary<string, bool>());
                foreach (var (boundName, boundType) in arm.BoundNames)
                    DeclareVariable(boundName, boundType, arm.Line, arm.Column, warnOnShadow: false);

                if (arm.Guard != null)
                {
                    AnalyzeConditionWarnings("match guard", arm.Guard, arm.Line, arm.Column);
                    AnalyzeExpression(arm.Guard);
                }
                AnalyzeExpression(arm.Result);

                _scopes.Pop();
                _varMutability.Pop();
            }

            // Exhaustiveness: a match over a sum type without a wildcard or
            // binding catch-all must cover every variant.
            if (sumBase != null && !hasCatchAll)
            {
                var missing = sumBase.SumVariants.Where(v => !coveredVariants.Contains(v)).ToList();
                if (missing.Count > 0)
                {
                    Error(
                        $"Non-exhaustive match over '{sumBase.Name}' — no arm covers: {string.Join(", ", missing)}" +
                        " (add arms for every variant or a '_' catch-all)",
                        match.Line, match.Column);
                }
            }

            if (match.Arms.All(a => a.Patterns.All(p => p is not WildcardPattern && p is not BindingPattern))
                && sumBase == null && match.Arms.Count > 0)
            {
                // Non-sum matches without a catch-all fall through at runtime
                // to a fault; surface that once per match.
                Warn("Match has no '_' arm — non-matching input faults at runtime", match.Line, match.Column);
            }
        }

        private void AnalyzeExpression(Expression expression)
        {            switch (expression)
            {
                case BinaryExpression bin:
                    // Division/modulo by a constant zero is a runtime crash.
                    if (bin.Operator is "/" or "%"
                        && bin.Right is LiteralExpression zeroLit
                        && IsZeroLiteral(zeroLit))
                    {
                        Warn(
                            $"Division by zero — '{bin.Operator}' with a constant zero denominator will fail at runtime",
                            bin.Line, bin.Column);
                    }

                    if (bin.Operator == "=" && bin.Left is IdentifierExpression assignTarget)
                    {
                        // Local write: record for the unused-variable pass.
                        AnalyzeExpression(bin.Right);
                        _fnWrittenNames.Add(assignTarget.Name);
                        if (IsContractField(assignTarget.Name))
                        {
                            // Locals shadow fields; a bare name that is not a
                            // local resolves to the field — reject constants.
                            if (!IsVariableDefined(assignTarget.Name) && IsCurrentContractConstField(assignTarget.Name))
                            {
                                Error(
                                    $"Cannot assign to constant '{assignTarget.Name}' — comptime constants are immutable",
                                    assignTarget.Line, assignTarget.Column);
                            }
                            else if (!IsVariableDefined(assignTarget.Name)
                                     && !_currentIsInstance
                                     && IsInstanceFieldOfCurrentContract(assignTarget.Name))
                            {
                                // Assigning to a bare instance field needs a
                                // `this` receiver — impossible in a static method.
                                Error(
                                    $"Cannot assign to instance field '{assignTarget.Name}' without an instance: " +
                                    "this static context has no `this` receiver. Use an explicit instance " +
                                    "(e.g. obj.Field = v) or declare the field `static` if it should be shared.",
                                    assignTarget.Line, assignTarget.Column);
                            }
                            else
                            {
                                _writtenFields.Add((_currentContractName ?? "", assignTarget.Name));
                            }
                        }
                        else if (IsVariableDefined(assignTarget.Name) && !IsVariableMutable(assignTarget.Name))
                        {
                            Error(
                                $"Cannot assign to 'let' variable '{assignTarget.Name}' — it is immutable. Use 'var' instead.",
                                assignTarget.Line, assignTarget.Column);
                        }
                        else if (!IsVariableDefined(assignTarget.Name)
                                 && !_definedFunctions.Contains(assignTarget.Name)
                                 && !_symbolTable.GetBoundClasses().Contains(assignTarget.Name)
                                 && !_symbolTable.IsBoundModule(assignTarget.Name)
                                 && !IsEnumType(assignTarget.Name))
                        {
                            // Bare assignment must target a local or a field of
                            // the CURRENT contract — reaching into another
                            // contract's field without `this` is an error.
                            Error($"Undefined variable: '{assignTarget.Name}'", assignTarget.Line, assignTarget.Column);
                        }
                        bin.ResolvedType = InferType(bin);
                        break;
                    }
                    if (bin.Operator is "=" or "+=" or "-=" or "*=" or "/=" or "%="
                        && bin.Left is MemberExpression memWrite)
                    {
                        // obj.field = v / obj.field += v — record the write.
                        AnalyzeExpression(bin.Right);
                        AnalyzeExpression(memWrite.Object);
                        if (ResolveOwnerContract(memWrite.Object) is { } writeOwner)
                        {
                            CheckMemberAccess(writeOwner, memWrite.Property, memWrite.Line, memWrite.Column, checkMethods: false);
                            // Static member write on a comptime constant
                            // (Config.VERSION = 2 / Config.VERSION += 1).
                            if (IsConstField(writeOwner, memWrite.Property))
                            {
                                Error(
                                    $"Cannot assign to constant '{writeOwner.Name}.{memWrite.Property}' — comptime constants are immutable",
                                    memWrite.Line, memWrite.Column);
                            }
                        }
                        RecordFieldAccess(memWrite, isWrite: true);
                        bin.ResolvedType = InferType(bin);
                        break;
                    }

                    // Compound assignment to a comptime constant (VERSION += 1).
                    if (bin.Operator is "+=" or "-=" or "*=" or "/=" or "%="
                        && bin.Left is IdentifierExpression constCompound
                        && !IsVariableDefined(constCompound.Name)
                        && IsCurrentContractConstField(constCompound.Name))
                    {
                        AnalyzeExpression(bin.Left);
                        AnalyzeExpression(bin.Right);
                        Error(
                            $"Cannot assign to constant '{constCompound.Name}' — comptime constants are immutable",
                            constCompound.Line, constCompound.Column);
                        bin.ResolvedType = InferType(bin);
                        break;
                    }

                    // Compound assignment to an immutable local: +=, -=, etc.
                    if (bin.Operator is "+=" or "-=" or "*=" or "/=" or "%="
                        && bin.Left is IdentifierExpression compoundTarget
                        && IsVariableDefined(compoundTarget.Name)
                        && !IsVariableMutable(compoundTarget.Name))
                    {
                        AnalyzeExpression(bin.Left);
                        AnalyzeExpression(bin.Right);
                        Error(
                            $"Cannot assign to 'let' variable '{compoundTarget.Name}' — it is immutable. Use 'var' instead.",
                            compoundTarget.Line, compoundTarget.Column);
                        bin.ResolvedType = InferType(bin);
                        break;
                    }

                    AnalyzeExpression(bin.Left);
                    AnalyzeExpression(bin.Right);
                    bin.ResolvedType = InferType(bin);
                    break;
                case CallExpression call:
                    AnalyzeExpression(call.Callee);
                    foreach (var arg in call.Arguments)
                        AnalyzeExpression(arg);

                    ResolveCall(call);
                    if (call.Initializer != null && call.ImplicitNew == null)
                    {
                        Error(
                            "An initializer '{ ... }' may only follow a contract/struct construction (use 'new Type(...) { ... }' or the Type(...) { ... } shorthand)",
                            call.Line, call.Column);
                    }

                    // ── Arity validation for user-contract methods ─────────
                    // Module <c>ExternalMethod</c> symbols match by arity
                    // already (SymbolTable.TryResolveMethod), but user-contract
                    // instance/static methods were resolved by name only — a
                    // wrong-arity call was silently accepted and generated
                    // garbage at runtime. Catch it here: a call to a resolved
                    // Contract function must supply exactly its declared
                    // parameters. Extension methods carry the receiver as both
                    // their first parameter and the first call argument, so the
                    // counts still line up. The delegate case f()(args) has its
                    // own arity check in ResolveCall.
                    if (call.Callee is not CallExpression
                        && call.Symbol is FunctionDeclaration resolvedFn && !resolvedFn.IsExtension)
                    {
                        if (resolvedFn.Parameters.Count != call.Arguments.Count)
                        {
                            Error(
                                $"Function '{resolvedFn.Name}' expects {resolvedFn.Parameters.Count} argument(s), got {call.Arguments.Count}",
                                call.Line, call.Column);
                        }
                    }
                    break;
                case ScopedAccessExpression scoped:
                    // Module::member — an stdlib module, a static member on a
                    // user contract (Contract::staticMethod works like the dot form),
                    // or an enum member (Color::Red).
                    _usedModulePaths.Add(scoped.Module);
                    _usedTypes.Add(scoped.Module);
                    if (_symbolTable.IsBoundModule(scoped.Module))
                    {
                        if (!_symbolTable.TryGetMethod(scoped.Module, scoped.Member, out _))
                        {
                            Error($"Member '{scoped.Member}' not found in module '{scoped.Module}'", scoped.Line, scoped.Column);
                        }
                    }
                    else if (IsEnumType(scoped.Module))
                    {
                        _usedTypes.Add(FindEnum(scoped.Module)?.FullName ?? scoped.Module);
                        if (!IsEnumMember(scoped.Module, scoped.Member))
                        {
                            Error($"'{scoped.Member}' is not a member of enum '{scoped.Module}'", scoped.Line, scoped.Column);
                        }
                    }
                    else if (_symbolTable.IsUserContract(scoped.Module))
                    {
                        // Static members: Contract::Method() or Contract::field.
                        // Inherited statics resolve through the base chain, and
                        // instance methods reached this way are an error.
                        var scopedContract = FindContract(scoped.Module);
                        bool isStaticField = FindContractStaticField(scoped.Module, scoped.Member) != null;
                        if (isStaticField)
                        {
                            if (scopedContract != null)
                                CheckMemberAccess(scopedContract, scoped.Member, scoped.Line, scoped.Column);
                            _readFields.Add((scoped.Module, scoped.Member));
                        }
                        else
                        {
                            var cm = scopedContract != null
                                ? FindMethodIncludingBase(scopedContract, scoped.Member, instanceOnly: false)
                                : null;
                            if (cm == null || !cm.IsStatic)
                            {
                                Error($"Member '{scoped.Member}' not found in contract '{scoped.Module}'", scoped.Line, scoped.Column);
                            }
                            else
                            {
                                if (!IsAccessibleFrom(cm.Access, cm.ContractName ?? ""))
                                {
                                    Error(
                                        $"Method '{cm.ContractName}.{scoped.Member}' is {AccessName(cm.Access)} — not accessible from '{_currentContractName}'",
                                        scoped.Line, scoped.Column);
                                }
                                _usedFunctions.Add(cm.Name);
                            }
                        }
                    }
                    else
                    {
                        Error($"Undefined module: '{scoped.Module}'", scoped.Line, scoped.Column);
                    }
                    break;
                case MemberExpression mem:
                    if (IsModuleAccessChain(mem))
                    {
                        // It's a standard library call, don't analyze the spine as variables.
                        if (TryGetModuleAccessPath(mem, out var modPath))
                            _usedModulePaths.Add(modPath);
                    }
                    else if (IsTypeAccessChain(mem))
                    {
                        // Dotted qualified-type access: com.lib.Geo.staticMember or
                        // com.lib.Direction.North — the spine is a type name, not a
                        // variable. Validate enum members here; static method/field
                        // validation happens in ResolveCall / the scoped branch.
                        if (TryGetModuleAccessPath(mem, out var typePath))
                        {
                            _usedTypes.Add(typePath);
                            if (IsEnumType(typePath))
                            {
                                if (!IsEnumMember(typePath, mem.Property))
                                {
                                    Error($"'{mem.Property}' is not a member of enum '{typePath}'", mem.Line, mem.Column);
                                }
                            }
                            else if (FindContract(typePath) is { } staticOwner)
                            {
                                _usedTypes.Add(staticOwner.FullName);
                                if (FindContractStaticField(typePath, mem.Property) != null)
                                {
                                    CheckMemberAccess(staticOwner, mem.Property, mem.Line, mem.Column);
                                    _readFields.Add((typePath, mem.Property));
                                }
                                else if (FindMethodIncludingBase(staticOwner, mem.Property, instanceOnly: false) is { IsStatic: true } staticGroupUse)
                                {
                                    // Static method referenced as a value: Type.Method.
                                    _usedFunctions.Add(staticGroupUse.Name);
                                }
                            }
                        }
                    }
                    else if (IsEnumType(GetMemberObjectName(mem)))
                    {
                        // Enum member read: Color.Red — the spine isn't a variable.
                        _usedTypes.Add(FindEnum(GetMemberObjectName(mem))?.FullName ?? GetMemberObjectName(mem));
                        if (!IsEnumMember(GetMemberObjectName(mem), mem.Property))
                        {
                            Error($"'{mem.Property}' is not a member of enum '{GetMemberObjectName(mem)}'", mem.Line, mem.Column);
                        }
                    }
                    else
                    {
                        AnalyzeExpression(mem.Object);
                        if (ResolveOwnerContract(mem.Object) is { } readOwner)
                        {
                            CheckMemberAccess(readOwner, mem.Property, mem.Line, mem.Column, checkMethods: false);
                            if (FindFieldType(readOwner.Name, mem.Property) == null
                                && FindMethodIncludingBase(readOwner, mem.Property, instanceOnly: true) is { } instanceGroupUse)
                            {
                                // Instance method referenced as a value: obj.Method.
                                _usedFunctions.Add(instanceGroupUse.Name);
                            }
                        }
                        RecordFieldAccess(mem, isWrite: false);
                    }
                    break;
                case IndexExpression indexExpr:
                    AnalyzeExpression(indexExpr.Target);
                    foreach (var idx in indexExpr.Indices)
                        AnalyzeExpression(idx);
                    // Fire arity/access checks for contract indexers at
                    // analysis time (InferType also resolves, but a read that
                    // is never type-checked still deserves the errors).
                    ResolveIndexType(indexExpr.Target, indexExpr.Indices, indexExpr.Line, indexExpr.Column);
                    break;
                case PipeExpression pipe:
                    // Parse-time lowering turns `|>` into plain calls except
                    // when the RHS is a lambda; analyze both sides regardless
                    // so variables and functions used through the pipe count.
                    AnalyzeExpression(pipe.Left);
                    AnalyzeExpression(pipe.Right);
                    break;
                case IdentifierExpression id:
                    if (id.Name == "this") break; // instance context
                    // A variable read (bare field access is also a read of the
                    // declaring contract's field, recorded via IsContractField).
                    if (IsVariableDefined(id.Name))
                        _fnReadNames.Add(id.Name);
                    else if (IsContractField(id.Name))
                    {
                        // Record against the DECLARING contract (an inherited
                        // field read via a derived `this` belongs to the base).
                        string owner = DeclaringContractName(_currentContractName ?? "", id.Name, staticOnly: false);
                        _readFields.Add((owner, id.Name));
                    }

                    // Reading an instance field from a static context has no
                    // `this` receiver — reject it so it never silently degrades
                    // into a (nonexistent) local variable access.
                    if (!_currentIsInstance
                        && !IsVariableDefined(id.Name)
                        && IsInstanceFieldOfCurrentContract(id.Name))
                    {
                        Error(
                            $"'{id.Name}' is an instance field but is read here without an instance: " +
                            "this static context has no `this` receiver. Access it via an instance " +
                            "(e.g. obj.Field) or declare it a `static` field if it should be shared.",
                            id.Line, id.Column);
                    }

                    if (!IsVariableDefined(id.Name)
                        && !_definedFunctions.Contains(id.Name)
                        && !_symbolTable.GetBoundClasses().Contains(id.Name)
                        && !_symbolTable.IsBoundModule(id.Name)
                        && !IsContractField(id.Name)
                        && !IsEnumType(id.Name))
                    {
                        Error($"Undefined variable: '{id.Name}'", id.Line, id.Column);
                    }
                    else if (!IsVariableDefined(id.Name) && _definedFunctions.Contains(id.Name))
                    {
                        // A function referenced as a value (method group) is a
                        // use, not dead code.
                        _usedFunctions.Add(id.Name);
                    }
                    break;
                case LiteralExpression _:
                    break;
                case TupleLiteralExpression tupleLit:
                    foreach (var element in tupleLit.Elements)
                        AnalyzeExpression(element);
                    break;
                case UnaryExpression unary:
                    AnalyzeExpression(unary.Operand);
                    break;
                case TernaryExpression ternary:
                    AnalyzeExpression(ternary.Condition);
                    AnalyzeExpression(ternary.ThenBranch);
                    AnalyzeExpression(ternary.ElseBranch);
                    break;
                case IfExpression ifExpr:
                    AnalyzeConditionWarnings("if", ifExpr.Condition, ifExpr.Line, ifExpr.Column);
                    AnalyzeExpression(ifExpr.Condition);
                    AnalyzeExpression(ifExpr.ThenBranch);
                    AnalyzeExpression(ifExpr.ElseBranch);
                    break;
                case RangeExpression rangeExpr:
                    // A range is a Range value (prelude contract); analyze its
                    // bounds and optional step wherever it appears.
                    AnalyzeExpression(rangeExpr.Start);
                    AnalyzeExpression(rangeExpr.End);
                    if (rangeExpr.Step != null)
                        AnalyzeExpression(rangeExpr.Step);
                    break;
                case MatchExpression match:
                    AnalyzeMatchExpression(match);
                    break;
                case IsExpression isExpr:
                    AnalyzeExpression(isExpr.Value);
                    // Validate the type name
                    if (!_typeRegistry.IsValidTypeName(isExpr.TypeName) && !IsTypeParamInScope(isExpr.TypeName))
                    {
                        Warn($"Unknown type '{isExpr.TypeName}' in type check", isExpr.Line, isExpr.Column);
                    }
                    // Pattern variable: `x is Type varName` binds varName as Type in this scope
                    if (isExpr.PatternVariable != null)
                    {
                        var resolved = ResolveTypeName(isExpr.TypeName);
                        DeclareVariable(isExpr.PatternVariable, new TypeDescriptor.Named(resolved), isExpr.Line, isExpr.Column, isMutable: true, warnOnShadow: false);
                    }
                    break;
                case AsExpression asExpr:
                    AnalyzeExpression(asExpr.Value);
                    if (!_typeRegistry.IsValidTypeName(asExpr.TypeName) && !IsTypeParamInScope(asExpr.TypeName))
                    {
                        Warn($"Unknown type '{asExpr.TypeName}' in cast", asExpr.Line, asExpr.Column);
                    }
                    break;
                case NullCoalesceExpression ncExpr:
                    AnalyzeExpression(ncExpr.Left);
                    AnalyzeExpression(ncExpr.Right);
                    break;                case SafeAccessExpression safeExpr:
                    AnalyzeExpression(safeExpr.Object);
                    break;
                case ArrayLiteralExpression arrLit:
                    foreach (var element in arrLit.Elements)
                        AnalyzeExpression(element);
                    break;
                case NewExpression newExpr:
                    // Resolve the written type name (short, dotted, or
                    // Module::Type) to its fully-qualified wire name through
                    // namespaces/imports, so validation, the inferred variable
                    // type, and the emitted newobj all agree.
                    newExpr.TypeName = ResolveTypeName(newExpr.TypeName);

                    if (newExpr.Size != null && newExpr.Initializer.Count > 0)
                    {
                        Error(
                            "Array allocation does not take an initializer list — use an array literal ('[a, b, ...]') instead",
                            newExpr.Line, newExpr.Column);
                    }

                    // Generic instantiation: new Box<int>(5) — validate the
                    // type arguments (arity + each arg valid) and record the
                    // unbound name as a type usage.
                    if (newExpr.TypeArguments.Count > 0)
                    {
                        if (!_typeRegistry.IsGenericType(newExpr.TypeName))
                        {
                            Error($"Type '{newExpr.TypeName}' is not generic — cannot supply type arguments", newExpr.Line, newExpr.Column);
                        }
                        else if (newExpr.TypeArguments.Count != _typeRegistry.GetArity(newExpr.TypeName))
                        {
                            Error(
                                $"Type '{newExpr.TypeName}' expects {_typeRegistry.GetArity(newExpr.TypeName)} type argument(s), got {newExpr.TypeArguments.Count}",
                                newExpr.Line, newExpr.Column);
                        }
                        foreach (var ta in newExpr.TypeArguments)
                        {
                            if (!IsValidTypeInContext(ta))
                                Error($"Unknown type argument '{ta}'", newExpr.Line, newExpr.Column);
                        }
                        _usedTypes.Add(newExpr.TypeName);
                    }
                    else if (newExpr.Size != null)
                    {
                        AnalyzeExpression(newExpr.Size);
                        if (!_typeRegistry.IsValidTypeName(newExpr.TypeName) && !IsTypeParamInScope(newExpr.TypeName))
                        {
                            Error($"Unknown type '{newExpr.TypeName}'", newExpr.Line, newExpr.Column);
                        }
                    }
                    else if (!_typeRegistry.IsValidTypeName(newExpr.TypeName))
                    {
                        Error($"Unknown type '{newExpr.TypeName}'", newExpr.Line, newExpr.Column);
                    }
                    else if (_typeRegistry.IsGenericType(newExpr.TypeName)
                             && FindGenericContract(newExpr.TypeName) != null)
                    {
                        // Sum-type variant contracts inherit type parameters from
                        // the base but don't require explicit type arguments —
                        // the base's materialization handles substitution.
                        var newContract = FindContract(newExpr.TypeName);
                        if (newContract == null || newContract.SumTypeOf == null)
                        {
                            Error(
                                $"Generic contract '{newExpr.TypeName}' requires type arguments — use 'new {newExpr.TypeName}<...>(...)'",
                                newExpr.Line, newExpr.Column);
                        }
                    }
                    else if (newExpr.Size == null
                             && _typeRegistry.IsGenericType(newExpr.TypeName)
                             && FindContract(newExpr.TypeName) == null)
                    {
                        Error(
                            $"Generic type '{newExpr.TypeName}' requires type arguments — use 'new {newExpr.TypeName}<...>(...)'",
                            newExpr.Line, newExpr.Column);
                    }

                    // Native-bound contracts construct through the host module's
                    // Create method: new Window() → binding.Create().
                    if (_contractsByName.TryGetValue(newExpr.TypeName, out var nbContract)
                        && nbContract.NativeBindingName != null
                        && !_symbolTable.TryGetMethod(nbContract.NativeBindingName, "Create", out _))
                    {
                        Error($"Native binding '{nbContract.NativeBindingName}' has no method named 'Create' (required for 'new {newExpr.TypeName}')", newExpr.Line, newExpr.Column);
                    }

                    // Sum-type bases are never constructed directly — use a
                    // variant constructor (Shape.Circle(2.0)) or variant.
                    if (_contractsByName.TryGetValue(newExpr.TypeName, out var sumCheck)
                        && sumCheck.IsSumTypeBase)
                    {
                        Error(
                            $"'{sumCheck.Name}' is a sum type — create a variant instead (e.g. {sumCheck.Name}.{sumCheck.SumVariants.FirstOrDefault() ?? "Variant"}(...))",
                            newExpr.Line, newExpr.Column);
                    }

                    // Abstract contracts (unimplemented inherited/interface
                    // methods) cannot be instantiated.
                    else if (_contractsByName.TryGetValue(newExpr.TypeName, out var absCheck)
                             && absCheck.PendingAbstractMethods.Count > 0)
                    {
                        Error(
                            $"Cannot instantiate '{absCheck.Name}' — it does not implement: {string.Join(", ", absCheck.PendingAbstractMethods.Select(m => m.Name + "()"))}",
                            newExpr.Line, newExpr.Column);
                    }

                    // A plain contract with declared constructors but no match:
                    // the codegen silently skips the ctor, leaving fields default.
                    if (_contractsByName.TryGetValue(newExpr.TypeName, out var ctorContract)
                        && ctorContract.NativeBindingName == null
                        && ctorContract.Constructors.Count > 0
                        && !ctorContract.Constructors.Any(c => c.Parameters.Count == newExpr.Arguments.Count))
                    {
                        Error(
                            $"No constructor of '{newExpr.TypeName}' takes {newExpr.Arguments.Count} argument(s) — the constructor will not run and fields stay at their defaults",
                            newExpr.Line, newExpr.Column);
                    }

                    // Structs: new Color(a, b, ...) assigns fields positionally;
                    // extra arguments beyond the field count are silently ignored.
                    if (_program != null)
                    {
                        var targetStruct = FindStruct(newExpr.TypeName);
                        if (targetStruct != null && newExpr.Arguments.Count > targetStruct.Fields.Count)
                        {
                            Error(
                                $"'{newExpr.TypeName}' has {targetStruct.Fields.Count} field(s), but {newExpr.Arguments.Count} argument(s) were supplied — the extra argument(s) will be ignored",
                                newExpr.Line, newExpr.Column);
                        }
                    }

                    // Constructor arguments are ordinary expressions: analyze
                    // them so nested calls get symbols (without this, a call
                    // argument like new Box(m.Seven()) never resolves and
                    // codegen emits nothing for it, corrupting the stack).
                    foreach (var arg in newExpr.Arguments)
                        AnalyzeExpression(arg);

                    TypeDescriptor constructedType = newExpr.TypeArguments.Count > 0
                        ? new TypeDescriptor.GenericInstance(
                            newExpr.TypeName, newExpr.TypeArguments.ToList())
                        : new TypeDescriptor.Named(newExpr.TypeName);

                    if (newExpr.Size == null && newExpr.Initializer.Count > 0)
                        AnalyzeInitializer(newExpr, constructedType);
                    break;
                case LambdaExpression lambda:
                    // Validate annotated param types and analyze the body so
                    // calls inside lambdas get symbol-linked and errors surface.
                    for (int i = 0; i < lambda.Parameters.Count; i++)
                    {
                        string pt = i < lambda.ParameterTypes.Count ? lambda.ParameterTypes[i] : "";
                        if (!string.IsNullOrEmpty(pt) && !_typeRegistry.IsValidType(pt) && !IsTypeParamInScope(pt))
                        {
                            Error($"Unknown type '{pt}' for lambda parameter '{lambda.Parameters[i]}'", lambda.Line, lambda.Column);
                        }
                    }
                    _scopes.Push(new Dictionary<string, VariableDeclaration>());
                    _varMutability.Push(new Dictionary<string, bool>());
                    foreach (var p in lambda.Parameters)
                    {
                        int pi = lambda.Parameters.IndexOf(p);
                        string pt = pi < lambda.ParameterTypes.Count ? lambda.ParameterTypes[pi] : "";
                        var paramType = !string.IsNullOrEmpty(pt) ? TypeDescriptor.Parse(pt) : new TypeDescriptor.Named("int");
                        DeclareVariable(p, paramType, lambda.Line, lambda.Column, trackUsage: false, warnOnShadow: false);
                    }
                    if (lambda.BlockBody != null)
                    {
                        foreach (var stmt in lambda.BlockBody.Statements)
                            AnalyzeStatement(stmt);
                    }
                    else if (lambda.Body != null)
                    {
                        AnalyzeExpression(lambda.Body);
                    }
                    _scopes.Pop();
                    _varMutability.Pop();
                    break;
            }
        }

        /// <summary>
        /// Records a member read/write against the owning contract type when the
        /// object is a known variable (or <c>this</c>), so dead-field detection
        /// works for instance fields.
        /// </summary>
        private void RecordFieldAccess(MemberExpression mem, bool isWrite)
        {
            if (mem.Object is not IdentifierExpression objId) return;
            if (objId.Name == "this")
            {
                if (_currentContractName != null)
                {
                    if (isWrite) _writtenFields.Add((_currentContractName, mem.Property));
                    else _readFields.Add((_currentContractName, mem.Property));
                }
                return;
            }
            if (FindVariableType(objId.Name) is TypeDescriptor.Named ownerType)
            {
                if (isWrite) _writtenFields.Add((ownerType.Name, mem.Property));
                else _readFields.Add((ownerType.Name, mem.Property));
            }
        }

        // ── Access control ───────────────────────────────────────────

        /// <summary>Human-readable name of an access level for error messages.</summary>
        private static string AccessName(AccessModifier access) => access switch
        {
            AccessModifier.Public => "public",
            AccessModifier.Private => "private",
            AccessModifier.Protected => "protected",
            AccessModifier.Internal => "internal",
            _ => "default"
        };

        /// <summary>
        /// True when a member with <paramref name="access"/> declared on
        /// <paramref name="declaringContractName"/> is reachable from the
        /// current analysis context (the contract whose body is being analyzed).
        /// </summary>
        private bool IsAccessibleFrom(AccessModifier access, string declaringContractName)
        {
            switch (access)
            {
                case AccessModifier.Public:
                case AccessModifier.Default:
                    return true;
                case AccessModifier.Private:
                    return _currentContractName == declaringContractName;
                case AccessModifier.Protected:
                    if (_currentContractName == declaringContractName) return true;
                    var current = FindContract(_currentContractName ?? "");
                    var declaring = FindContract(declaringContractName);
                    return current != null && declaring != null && IsDerivedFrom(current, declaring);
                case AccessModifier.Internal:
                    var cur = FindContract(_currentContractName ?? "");
                    var decl = FindContract(declaringContractName);
                    return cur != null && decl != null && cur.Namespace == decl.Namespace;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Checks that a member (field or method) named <paramref name="member"/>
        /// on <paramref name="ownerContract"/> is accessible from the current
        /// context. Reports an error when the access level forbids it. When
        /// <paramref name="checkMethods"/> is false only field access is
        /// validated (method access is reported by ResolveCall).
        /// </summary>
        private void CheckMemberAccess(ContractDeclaration ownerContract, string member, int line, int column, bool checkMethods = true)
        {
            var fieldDecl = FindFieldDeclaringContract(ownerContract, member, staticOnly: false);
            if (fieldDecl != null)
            {
                var field = fieldDecl.Fields.First(f => f.Name == member);
                if (!IsAccessibleFrom(field.Access, fieldDecl.Name))
                {
                    Error(
                        $"Field '{fieldDecl.Name}.{member}' is {AccessName(field.Access)} — not accessible from '{_currentContractName}'",
                        line, column);
                }
                return;
            }

            if (!checkMethods) return;

            var method = FindMethodIncludingBase(ownerContract, member, instanceOnly: false);
            if (method != null && !IsAccessibleFrom(method.Access, method.ContractName ?? ""))
            {
                Error(
                    $"Method '{method.ContractName}.{member}' is {AccessName(method.Access)} — not accessible from '{_currentContractName}'",
                    line, column);
            }
        }

        /// <summary>
        /// Resolves the contract that owns a member-access receiver: <c>this</c>
        /// → the current contract, a variable → its declared contract type, a
        /// bare name → a contract by that name. Null when the receiver isn't a
        /// known contract.
        /// </summary>
        private ContractDeclaration? ResolveOwnerContract(Expression obj)
        {
            if (obj is not IdentifierExpression id) return null;
            if (id.Name == "this") return FindContract(_currentContractName ?? "");
            if (FindVariableType(id.Name) is TypeDescriptor.Named n) return FindContract(n.Name);
            return FindContract(id.Name);
        }

        private static bool IsZeroLiteral(LiteralExpression lit)
            => lit.Value switch
            {
                int i => i == 0,
                double d => d == 0.0,
                _ => false
            };

        private static TypeDescriptor? FindBlockReturnType(Contract.Compiler.AST.BlockStatement block)
        {
            foreach (var stmt in block.Statements)
            {
                if (stmt is ReturnStatement ret && ret.Value != null)
                {
                    var t = ret.Value switch
                    {
                        LiteralExpression lit => lit.Value switch
                        {
                            int => "int",
                            string => "string",
                            bool => "bool",
                            double => "double",
                            _ => null
                        },
                        _ => "int" // default for other expression forms
                    };
                    if (t != null) return TypeDescriptor.Parse(t);
                }
            }
            return null;
        }

        private bool IsVariableDefined(string name)
        {
            foreach (var scope in _scopes)
            {
                if (scope.ContainsKey(name)) return true;
            }
            return false;
        }

        /// <summary>
        /// True when the variable was declared with <c>var</c> (mutable).
        /// Returns true (safe default) when the name is not found — the
        /// undefined-variable error is raised elsewhere.
        /// </summary>
        private bool IsVariableMutable(string name)
        {
            foreach (var mutability in _varMutability)
            {
                if (mutability.TryGetValue(name, out bool mutable))
                    return mutable;
            }
            return true; // default: don't block assignment for unknowns
        }

        private bool IsContractField(string name)
        {
            // True when the CURRENT contract (or a base) declares a field with
            // this name — bare field access in an instance method must not
            // reach into another contract's fields without `this`. Static
            // fields of the current contract are also reachable bare.
            if (_currentContractName == null) return false;
            var contract = FindContract(_currentContractName);
            if (contract == null) return false;
            return FindFieldDeclaringContract(contract, name, staticOnly: false) != null
                || FindFieldDeclaringContract(contract, name, staticOnly: true) != null;
        }

        /// <summary>
        /// True when 'name' is an INSTANCE field (not static) of the current
        /// contract or one of its bases. Used to diagnose bare instance-field
        /// access from a static context, which has no <c>this</c> receiver.
        /// </summary>
        private bool IsInstanceFieldOfCurrentContract(string name)
        {
            if (_currentContractName == null) return false;
            var contract = FindContract(_currentContractName);
            if (contract == null) return false;
            return FindFieldDeclaringContract(contract, name, staticOnly: false) != null;
        }

        /// <summary>
        /// True when 'fieldName' on 'ownerContract' (walking base chains)
        /// resolves to a comptime constant field (<c>let X: T = &lt;const&gt;;</c>,
        /// FEATURE_PROPOSALS §15). Constants are immutable — writes are errors.
        /// </summary>
        private bool IsConstField(ContractDeclaration ownerContract, string fieldName)
        {
            var declaring = FindFieldDeclaringContract(ownerContract, fieldName, staticOnly: true);
            return declaring?.Fields.Any(f => f.Name == fieldName && f.IsConst) == true;
        }

        /// <summary>Const-field check against the contract being analyzed.</summary>
        private bool IsCurrentContractConstField(string name)
        {
            if (_currentContractName == null) return false;
            var contract = FindContract(_currentContractName);
            return contract != null && IsConstField(contract, name);
        }

        // ── Enums ───────────────────────────────────────────────────

        private EnumDeclaration? FindEnum(string name)
        {
            var topLevel = _program?.Enums.FirstOrDefault(e => e.Name == name || e.FullName == name);
            if (topLevel != null) return topLevel;
            foreach (var contract in _program?.Contracts ?? Enumerable.Empty<ContractDeclaration>())
            {
                var nested = contract.Members.OfType<EnumDeclaration>().FirstOrDefault(e => e.Name == name || e.FullName == name);
                if (nested != null) return nested;
            }
            return null;
        }

        /// <summary>Finds a struct by short or namespace-qualified name (top-level or nested in a contract).</summary>
        private StructDeclaration? FindStruct(string name)
        {
            var topLevel = _program?.Structs.FirstOrDefault(s => s.Name == name || s.FullName == name);
            if (topLevel != null) return topLevel;
            foreach (var contract in _program?.Contracts ?? Enumerable.Empty<ContractDeclaration>())
            {
                var nested = contract.Members.OfType<StructDeclaration>().FirstOrDefault(s => s.Name == name || s.FullName == name);
                if (nested != null) return nested;
            }
            return null;
        }

        private bool IsEnumType(string name) => FindEnum(name) != null;

        private bool IsEnumMember(string enumName, string member) =>
            FindEnum(enumName)?.Members.Contains(member) == true;

        private static string GetMemberObjectName(MemberExpression mem) =>
            mem.Object is IdentifierExpression id ? id.Name : "";

        /// <summary>Finds a contract by short or namespace-qualified name.</summary>
        private ContractDeclaration? FindContract(string name)
        {
            if (_program == null) return null;
            return _program.Contracts.FirstOrDefault(c => c.Name == name || c.FullName == name);
        }

        // ── Inheritance (base-chain resolution) ────────────────────────

        /// <summary>The direct base contract of <paramref name="contract"/>, or null.</summary>
        private ContractDeclaration? BaseContract(ContractDeclaration contract)
            => contract.BaseTypeName != null ? FindContract(contract.BaseTypeName) : null;

        /// <summary>True when <paramref name="derived"/> is <paramref name="baseContract"/> or derives from it.</summary>
        private bool IsDerivedFrom(ContractDeclaration derived, ContractDeclaration baseContract)
        {
            for (var c = derived; c != null; c = BaseContract(c))
                if (ReferenceEquals(c, baseContract)) return true;
            return false;
        }

        /// <summary>
        /// Finds a member function on a contract or any of its bases (most-derived
        /// first, so an override hides the base declaration). When
        /// <paramref name="instanceOnly"/> is true, static functions are skipped.
        /// </summary>
        private FunctionDeclaration? FindMethodIncludingBase(ContractDeclaration contract, string name, bool instanceOnly, int? argCount = null)
        {
            FunctionDeclaration? fallback = null;
            for (var c = contract; c != null; c = BaseContract(c))
            {
                foreach (var f in c.Members.OfType<FunctionDeclaration>())
                {
                    if (f.Name != name || (instanceOnly && !f.IsInstance)) continue;
                    if (argCount == null || f.Parameters.Count == argCount) return f;
                    fallback ??= f;   // name/instance match but arity differs — keep looking
                }
            }
            return fallback;
        }

        /// <summary>
        /// The contract that declares <paramref name="fieldName"/> (walking the
        /// base chain most-derived first), or null when no contract in the chain
        /// declares it. <paramref name="staticOnly"/> restricts to static fields.
        /// </summary>
        private ContractDeclaration? FindFieldDeclaringContract(ContractDeclaration contract, string fieldName, bool staticOnly)
        {
            for (var c = contract; c != null; c = BaseContract(c))
            {
                var f = c.Fields.FirstOrDefault(f => f.Name == fieldName && f.IsStatic == staticOnly);
                if (f != null) return c;
            }
            return null;
        }

        /// <summary>The declaring contract's name for a field, or the original name when unknown.</summary>
        private string DeclaringContractName(string contractName, string fieldName, bool staticOnly)
        {
            var contract = FindContract(contractName);
            return contract != null && FindFieldDeclaringContract(contract, fieldName, staticOnly) is { } decl
                ? decl.Name
                : contractName;
        }

        // ── Type-name resolution (namespaces & imports) ──────────────

        private void AddShortIndex(string shortName, string fullName)
        {
            if (shortName == fullName) return;
            if (!_shortToFull.TryGetValue(shortName, out var list))
                _shortToFull[shortName] = list = new List<string>();
            if (!list.Contains(fullName)) list.Add(fullName);
        }

        /// <summary>The namespace of the contract currently being analyzed, if any.</summary>
        private string? CurrentContractNamespace()
        {
            if (_currentContractName == null || _program == null) return null;
            return _program.Contracts.FirstOrDefault(c => c.Name == _currentContractName)?.Namespace;
        }

        /// <summary>True when <paramref name="ns"/> was the import that gave access
        /// to the used module path <paramref name="path"/> (which may be a short
        /// name like "Chip" that resolves to OwnAudioSharp.Chip).</summary>
        private bool ImportMatchesModulePath(string path, string ns)
        {
            if (path == ns
                || path.StartsWith(ns + ".", StringComparison.Ordinal)
                || ns.StartsWith(path + ".", StringComparison.Ordinal))
                return true;

            // A short path reaches a namespace-declared user type iff its unique
            // full name lives under the import prefix.
            string? full = UniqueShortMatch(path);
            if (full == null) return false;
            return full == ns || full.StartsWith(ns + ".", StringComparison.Ordinal);
        }

        /// <summary>The single qualified name for a short name, or null when ambiguous/absent.</summary>
        private string? UniqueShortMatch(string shortName)
            => _shortToFull.TryGetValue(shortName, out var list) && list.Count == 1 ? list[0] : null;

        /// <summary>
        /// Resolves a possibly-short type name to its fully-qualified wire name
        /// through the current contract's namespace and the program's namespace
        /// imports (Python/Java-style). Records the name (short + full) as a
        /// type usage and marks the resolving import as used. Returns the name
        /// unchanged when nothing resolves.
        /// </summary>
        private string ResolveTypeName(string name)
        {
            string resolved = TypeNameResolver.Resolve(
                name,
                _program?.NamespaceImports ?? new List<string>(),
                candidate => _typeRegistry.IsValidTypeName(candidate),
                CurrentContractNamespace(),
                UniqueShortMatch,
                importIndex => _usedNamespaceImports.Add(importIndex));

            // The registry accepts any case; the emitted wire name must match
            // the declared type exactly, so canonicalize (Raylib.color → Raylib.Color).
            string? canonical = _typeRegistry.CanonicalName(resolved);
            if (canonical != null) resolved = canonical;

            _usedTypes.Add(name);
            if (resolved != name) _usedTypes.Add(resolved);
            return resolved;
        }

        /// <summary>Finds a function declaration by name (top-level or contract member).</summary>
        private FunctionDeclaration? FindFunctionDecl(string name)
        {
            if (_program == null) return null;
            foreach (var f in _program.Functions)
                if (f.Name == name) return f;
            foreach (var c in _program.Contracts)
                foreach (var m in c.Members)
                    if (m is FunctionDeclaration f && f.Name == name) return f;
            return null;
        }

        /// <summary>
        /// True when a bare call to <paramref name="name"/> targets an instance
        /// method that has no implicit receiver here: we're not inside an
        /// instance method, or the method belongs to neither the current contract
        /// nor its bases (a derived method can call an inherited method bare —
        /// `this` is the implicit receiver).
        /// </summary>
        private bool IsInvalidBareInstanceCall(string name)
        {
            var target = FindFunctionDecl(name);
            if (target is not { IsInstance: true }) return false;
            if (!_currentIsInstance || _currentContractName == null) return true;   // no implicit this
            var current = FindContract(_currentContractName);
            if (current == null) return true;
            // Valid when the method is declared on the current contract or any base.
            return FindMethodIncludingBase(current, name, instanceOnly: true) == null;
        }

        /// <summary>Type of a static field on a contract (or its bases), or null when it isn't one.</summary>
        private TypeDescriptor? FindContractStaticField(string contractName, string fieldName)
        {
            var contract = FindContract(contractName);
            var declaring = contract != null ? FindFieldDeclaringContract(contract, fieldName, staticOnly: true) : null;
            return declaring?.Fields.FirstOrDefault(f => f.Name == fieldName && f.IsStatic)?.Type;
        }

        /// <summary>Type of a bare static field access, or null when no contract declares it.</summary>
        private TypeDescriptor? FindStaticFieldTypeAnywhere(string fieldName)
        {
            if (_program == null) return null;
            foreach (var contract in _program.Contracts)
            {
                var field = contract.Fields.FirstOrDefault(f => f.Name == fieldName && f.IsStatic);
                if (field != null) return field.Type;
            }
            return null;
        }

        /// <summary>
        /// Function type of a method group member on a contract (or its base):
        /// an instance method first, then a static one. Returns null when
        /// <paramref name="methodName"/> isn't a method. Used for method groups
        /// (<c>c.Bump</c>, <c>Program.Add</c>) used as delegate values.
        /// </summary>
        private TypeDescriptor? FindMethodGroupType(string contractName, string methodName)
        {
            var contract = FindContract(contractName);
            if (contract == null) return null;
            var method = FindMethodIncludingBase(contract, methodName, instanceOnly: true);
            if (method == null)
            {
                var staticCandidate = FindMethodIncludingBase(contract, methodName, instanceOnly: false);
                if (staticCandidate is { IsStatic: true }) method = staticCandidate;
            }
            if (method == null) return null;
            return new TypeDescriptor.Function(
                method.Parameters.Select(p => p.Type).ToList(),
                method.ReturnType is { IsEmpty: false } ret ? ret : new TypeDescriptor.Named("int"));
        }

        /// <summary>
        /// Type of a field read where <paramref name="ownerName"/> is either a
        /// contract name (static field) or a variable of a contract type (instance
        /// field). Walks the base chain so inherited fields resolve. Returns null
        /// when it isn't a known field.
        /// </summary>
        private TypeDescriptor? FindFieldType(string ownerName, string fieldName)
        {
            if (_program == null) return null;

            // Try contract fields first
            var contract = FindContract(ownerName);
            if (contract != null)
            {
                var declaring = FindFieldDeclaringContract(contract, fieldName, staticOnly: false);
                if (declaring != null)
                    return declaring.Fields.First(f => f.Name == fieldName).Type;
            }

            // Try struct fields: variable of struct type (e.g. expr.listVal)
            if (FindVariableType(ownerName) is TypeDescriptor.Named n)
            {
                var owner = FindContract(n.Name);
                if (owner != null)
                {
                    var declaring = FindFieldDeclaringContract(owner, fieldName, staticOnly: false);
                    if (declaring != null)
                        return declaring.Fields.First(f => f.Name == fieldName).Type;
                }
                // Struct field: e.g. expr.listVal where expr is of struct Value
                var structDecl = FindStruct(n.Name);
                if (structDecl != null)
                {
                    var field = structDecl.Fields.FirstOrDefault(f => f.Name == fieldName);
                    if (field != null) return field.Type;
                }
            }

            // Try struct fields by direct name (e.g. owner is "Value" itself)
            var structByName = FindStruct(ownerName);
            if (structByName != null)
            {
                var field = structByName.Fields.FirstOrDefault(f => f.Name == fieldName);
                if (field != null) return field.Type;
            }

            return null;
        }

        /// <summary>
        /// The indexer on <paramref name="contract"/> or any of its bases,
        /// most-derived first, or null when none is declared. A contract
        /// declares at most one indexer.
        /// </summary>
        private IndexerDeclaration? FindIndexerIncludingBase(ContractDeclaration contract)
        {
            for (var c = contract; c != null; c = BaseContract(c))
            {
                if (c.Indexers.Count > 0) return c.Indexers[0];
            }
            return null;
        }

        /// <summary>
        /// Resolves the contract owning an indexer applied to
        /// <paramref name="obj"/> (a variable of contract type, <c>this</c>, or
        /// a contract-typed member access). Returns null when the receiver
        /// cannot be an indexable contract.
        /// </summary>
        private ContractDeclaration? ResolveIndexerOwner(Expression obj)
        {
            var desc = ResolveIndexerReceiverType(obj);
            return desc switch
            {
                TypeDescriptor.Named n => FindContract(n.Name) ?? FindContract(ResolveTypeName(n.Name)),
                TypeDescriptor.GenericInstance g => FindContract(g.Name),
                _ => null
            };
        }

        /// <summary>The declared type descriptor of an indexer receiver: a
        /// variable's type, a member field's type, or <c>this</c>'s contract.</summary>
        private TypeDescriptor? ResolveIndexerReceiverType(Expression obj)
        {
            switch (obj)
            {
                case IdentifierExpression id:
                    if (id.Name == "this")
                        return _currentContractName != null ? new TypeDescriptor.Named(_currentContractName) : null;
                    return FindVariableType(id.Name);
                case MemberExpression mem:
                    if (mem.Object is IdentifierExpression memObj)
                        return FindFieldType(memObj.Name, mem.Property);
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Validates and symbol-links a C#-style initializer on a construction:
        /// object member assignments, collection Add entries, indexer/dictionary
        /// entries.
        /// </summary>
        private void AnalyzeInitializer(NewExpression newExpr, TypeDescriptor constructedType)
        {
            ContractDeclaration? contract = constructedType switch
            {
                TypeDescriptor.Named n => FindContract(n.Name) ?? FindContract(ResolveTypeName(n.Name)),
                TypeDescriptor.GenericInstance g => FindContract(g.Name),
                _ => null
            };
            StructDeclaration? structDecl = constructedType is TypeDescriptor.Named sn
                ? FindStruct(sn.Name)
                : null;

            if (contract != null && (contract.ClrImportType != null || contract.NativeBindingName != null))
            {
                Error(
                    $"Initializer lists on external/native-bound type '{contract.Name}' are not supported yet — assign members or call methods after construction",
                    newExpr.Line, newExpr.Column);
                foreach (var extItem in newExpr.Initializer)
                    foreach (var arg in extItem.Arguments.Concat(extItem.Indices))
                        AnalyzeExpression(arg);
                return;
            }

            foreach (var item in newExpr.Initializer)
            {
                switch (item.Kind)
                {
                    case InitializerItemKind.MemberAssignment:
                    {
                        foreach (var val in item.Arguments)
                            AnalyzeExpression(val);
                        string name = item.MemberName ?? "";
                        if (contract != null)
                        {
                            var declaring = FindFieldDeclaringContract(contract, name, staticOnly: false);
                            if (declaring == null)
                            {
                                if (FindFieldDeclaringContract(contract, name, staticOnly: true) != null)
                                {
                                    Error(
                                        $"Cannot assign static field '{contract.Name}.{name}' in an object initializer — only instance fields may be initialized",
                                        item.Line, item.Column);
                                }
                                else
                                {
                                    Error(
                                        $"Contract '{contract.Name}' has no instance field '{name}' for the object initializer",
                                        item.Line, item.Column);
                                }
                            }
                            else
                            {
                                CheckMemberAccess(declaring, name, item.Line, item.Column, checkMethods: false);
                                _writtenFields.Add((declaring.Name, name));
                            }
                        }
                        else if (structDecl != null)
                        {
                            if (structDecl.Fields.All(f => f.Name != name))
                            {
                                Error(
                                    $"Struct '{structDecl.Name}' has no field '{name}' for the object initializer",
                                    item.Line, item.Column);
                            }
                        }
                        else
                        {
                            Error(
                                $"Type '{constructedType}' does not support object initializer member assignments (field '{name}')",
                                item.Line, item.Column);
                        }
                        break;
                    }

                    case InitializerItemKind.CollectionAdd:
                    {
                        foreach (var val in item.Arguments)
                            AnalyzeExpression(val);
                        if (contract != null)
                        {
                            var method = FindMethodIncludingBase(contract, "Add", instanceOnly: true, argCount: item.Arguments.Count);
                            if (method == null)
                            {
                                Error(
                                    $"Contract '{contract.Name}' has no instance method 'Add' working with {item.Arguments.Count} argument(s) for the collection initializer",
                                    item.Line, item.Column);
                            }
                            else
                            {
                                CheckMemberAccess(contract, method.Name, item.Line, item.Column);
                                item.Symbol = SubstituteInitializerMethod(method, contract, constructedType);
                                _usedFunctions.Add(method.Name);
                            }
                        }
                        else
                        {
                            Error(
                                $"Type '{constructedType}' does not support collection initializer entries (no Add method)",
                                item.Line, item.Column);
                        }
                        break;
                    }

                    case InitializerItemKind.IndexAssignment:
                    {
                        foreach (var idx in item.Indices)
                            AnalyzeExpression(idx);
                        foreach (var val in item.Arguments)
                            AnalyzeExpression(val);
                        if (contract != null)
                        {
                            var idxOwner = FindIndexerDeclaringContract(contract, out var indexer);
                            if (idxOwner == null || indexer == null)
                            {
                                Error($"Contract '{contract.Name}' has no indexer for index initializer entries", item.Line, item.Column);
                                break;
                            }
                            if (indexer.Parameters.Count != item.Indices.Count)
                            {
                                Error(
                                    $"Indexer '{contract.Name}' requires {indexer.Parameters.Count} index argument(s), got {item.Indices.Count}",
                                    item.Line, item.Column);
                            }
                            if (!IsAccessibleFrom(indexer.Access, idxOwner.Name))
                            {
                                Error(
                                    $"Indexer '{idxOwner.Name}' is {AccessName(indexer.Access)} — not accessible from '{_currentContractName}'",
                                    item.Line, item.Column);
                            }
                            if (!indexer.HasSetter || string.IsNullOrEmpty(indexer.SetterMethodName))
                            {
                                Error($"Indexer '{contract.Name}' is read-only — cannot use it in an initializer", item.Line, item.Column);
                                break;
                            }
                            if (item.Arguments.Count != 1)
                            {
                                Error("Indexer initializer entries take exactly one value ([index] = value)", item.Line, item.Column);
                                break;
                            }
                            var setter = idxOwner.Members.OfType<FunctionDeclaration>()
                                .FirstOrDefault(f => f.Name == indexer.SetterMethodName);
                            if (setter == null)
                            {
                                Error($"Indexer setter '{indexer.SetterMethodName}' was not synthesized for '{idxOwner.Name}'", item.Line, item.Column);
                                break;
                            }
                            item.Symbol = SubstituteInitializerMethod(setter, contract, constructedType);
                            _usedFunctions.Add(setter.Name);
                        }
                        else
                        {
                            Error(
                                $"Type '{constructedType}' does not support index initializer entries (no indexer)",
                                item.Line, item.Column);
                        }
                        break;
                    }
                }
            }
        }

        private ContractDeclaration? FindIndexerDeclaringContract(ContractDeclaration contract, out IndexerDeclaration? indexer)
        {
            for (var c = contract; c != null; c = BaseContract(c))
            {
                if (c.Indexers.Count > 0)
                {
                    indexer = c.Indexers[0];
                    return c;
                }
            }
            indexer = null;
            return null;
        }

        private FunctionDeclaration SubstituteInitializerMethod(
            FunctionDeclaration member, ContractDeclaration contract, TypeDescriptor constructedType)
        {
            if (constructedType is TypeDescriptor.GenericInstance g && contract.IsGeneric)
                return SubstituteFunction(member, TypeParamMap(contract, g), contract);
            return member;
        }

        /// <summary>
        /// Resolves the element type produced by indexing <paramref name="obj"/>
        /// with <paramref name="indices"/>, respecting generic substitution.
        /// Returns null when the receiver has no indexer. Reports arity and
        /// access errors. This mirrors how functions resolve their return type
        /// (generic type parameters substituted from the receiver's concrete type).
        /// </summary>
        private TypeDescriptor? ResolveIndexType(Expression obj, List<Expression> indices, int line, int column)
        {
            var owner = ResolveIndexerOwner(obj);
            if (owner == null || FindIndexerIncludingBase(owner) is not IndexerDeclaration idx)
                return null;

            if (idx.Parameters.Count != indices.Count)
            {
                Error(
                    $"Indexer '{owner.Name}' requires {idx.Parameters.Count} index argument(s), but {indices.Count} {Plural(indices.Count)} given",
                    line, column);
            }

            if (idx.Access != AccessModifier.Public && idx.Access != AccessModifier.Default
                && !IsAccessibleFrom(idx.Access, owner.Name))
            {
                Error(
                    $"Indexer '{owner.Name}' is {AccessName(idx.Access)} — not accessible from '{_currentContractName}'",
                    line, column);
            }

            var rawType = idx.ReturnType;
            if (rawType == null) return null;

            if (owner.IsGeneric && ResolveIndexerReceiverType(obj) is TypeDescriptor.GenericInstance gi)
            {
                return SubstituteType(rawType, TypeParamMap(owner, gi));
            }

            if (rawType is TypeDescriptor.Named named
                && owner.TypeParameters.Any(t => t == named.Name))
            {
                return new TypeDescriptor.Named("object");
            }

            return rawType;
        }

        private string Plural(int n) => n == 1 ? "argument" : "arguments";

        private TypeDescriptor? InferType(Expression expression)
        {
            switch (expression)
            {
                case LiteralExpression lit:
                    return lit.Value switch
                    {
                        int => new TypeDescriptor.Named("int"),
                        string => new TypeDescriptor.Named("string"),
                        bool => new TypeDescriptor.Named("bool"),
                        double => new TypeDescriptor.Named("double"),
                        _ => null
                    };
                case TupleLiteralExpression tupleLit:
                    return new TypeDescriptor.Tuple(
                        tupleLit.Elements.Select(e => InferType(e) ?? TypeDescriptor.Empty).ToList());
                case IdentifierExpression id:
                {
                    var found = FindVariableType(id.Name);
                    if (found != null) return found;
                    // Bare static field access (shared state on a contract).
                    var staticFieldType = FindStaticFieldTypeAnywhere(id.Name);
                    if (staticFieldType != null) return staticFieldType;
                    // A named function used as a value (method group) carries
                    // its declared function type, so `var f = SomeFunc;` works.
                    if (FindFunctionDecl(id.Name) is FunctionDeclaration fnDecl)
                        return new TypeDescriptor.Function(
                            fnDecl.Parameters.Select(p => p.Type).ToList(),
                            fnDecl.ReturnType is { IsEmpty: false } ret ? ret : new TypeDescriptor.Named("int"));
                    return null;
                }
                case UnaryExpression unary:
                    return InferType(unary.Operand);
                case TernaryExpression ternary:
                    return InferType(ternary.ThenBranch) ?? InferType(ternary.ElseBranch);
                case IfExpression ifExpr:
                    return InferType(ifExpr.ThenBranch) ?? InferType(ifExpr.ElseBranch);
                case MatchExpression match:
                {
                    foreach (var arm in match.Arms)
                    {
                        var t = InferType(arm.Result);
                        if (t != null && !t.IsEmpty) return t;
                    }
                    return null;
                }
                case IsExpression:
                    return new TypeDescriptor.Named("bool");
                case AsExpression asExpr:
                    return new TypeDescriptor.Named(ResolveTypeName(asExpr.TypeName));
                case NullCoalesceExpression ncExpr:
                    return InferType(ncExpr.Left) ?? InferType(ncExpr.Right);
                case SafeAccessExpression safeExpr:
                    return InferType(safeExpr.Object);
                case RangeExpression:
                    // A range expression produces a Range value (prelude contract).
                    return new TypeDescriptor.Named("Range");
                case IndexExpression indexExpr:
                    // arr[i] — the element type of the target's array type.
                    if (indexExpr.Target is IdentifierExpression targetId
                        && FindVariableType(targetId.Name) is TypeDescriptor.ArrayOf arrType)
                    {
                        return arrType.Element;
                    }
                    // obj[i] — the element type of the contract's indexer when the
                    // receiver is indexable; otherwise fall through to int.
                    var indexerType = ResolveIndexType(indexExpr.Target, indexExpr.Indices, indexExpr.Line, indexExpr.Column);
                    if (indexerType != null) return indexerType;
                    return new TypeDescriptor.Named("int");
                case NewExpression newExpr:
                    // Resolve through namespaces/imports (defensive — normally
                    // already rewritten by AnalyzeExpression).
                    if (newExpr.TypeArguments.Count > 0)
                    {
                        // new Box<int>(5) — the variable's type is the
                        // instantiation, not the unbound name.
                        return new TypeDescriptor.GenericInstance(
                            ResolveTypeName(newExpr.TypeName),
                            newExpr.TypeArguments);
                    }
                    return newExpr.Size != null
                        ? new TypeDescriptor.ArrayOf(new TypeDescriptor.Named(ResolveTypeName(newExpr.TypeName)))
                        : new TypeDescriptor.Named(ResolveTypeName(newExpr.TypeName));
                case ArrayLiteralExpression arrLit:
                    if (arrLit.Elements.Count == 0)
                    {
                        // Empty array literal: infer object[] (the language's
                        // dynamic array handle) unless a type hint is set.
                        arrLit.ElementType = TypeDescriptor.Empty;
                        return new TypeDescriptor.ArrayOf(new TypeDescriptor.Named("object"));
                    }
                    var element = InferType(arrLit.Elements[0]);
                    if (element == null) return null;
                    foreach (var e in arrLit.Elements)
                    {
                        if (!Equals(InferType(e), element)) return null;
                    }
                    arrLit.ElementType = element;
                    return new TypeDescriptor.ArrayOf(element);
                case LambdaExpression lambda:
                    var lambdaParams = lambda.Parameters
                        .Select((p, i) => (TypeDescriptor)(i < lambda.ParameterTypes.Count && !string.IsNullOrEmpty(lambda.ParameterTypes[i])
                            ? TypeDescriptor.Parse(lambda.ParameterTypes[i])
                            : new TypeDescriptor.Named("int")))
                        .ToList();
                    TypeDescriptor? lambdaReturn;
                    if (lambda.BlockBody != null)
                    {
                        // Block bodies: default to int unless we can find a return.
                        lambdaReturn = FindBlockReturnType(lambda.BlockBody);
                    }
                    else
                    {
                        lambdaReturn = InferType(lambda.Body);
                    }
                    return new TypeDescriptor.Function(lambdaParams, lambdaReturn ?? new TypeDescriptor.Named("int"));
                case CallExpression call:
                    if (call.ImplicitNew != null)
                        return call.ImplicitNew.TypeArguments.Count > 0
                            ? new TypeDescriptor.GenericInstance(
                                ResolveTypeName(call.ImplicitNew.TypeName),
                                call.ImplicitNew.TypeArguments.ToList())
                            : new TypeDescriptor.Named(ResolveTypeName(call.ImplicitNew.TypeName));
                    if (call.Symbol is ExternalMethod em)
                    {
                        return MapSystemTypeToLanguageType(em.ReturnType);
                    }
                    // A resolved user function's declared return type (covers
                    // member calls like `obj.makeFn()` returning a function type).
                    if (call.Symbol is FunctionDeclaration symFd
                        && symFd.ReturnType != null
                        && !symFd.ReturnType.IsEmpty)
                    {
                        return symFd.ReturnType;
                    }
                    if (call.Callee is IdentifierExpression calleeIdent &&
                        _functionReturnTypes.TryGetValue(calleeIdent.Name, out var funcReturnType))
                    {
                        return funcReturnType;
                    }
                    // f()(args): the result of invoking a delegate is the
                    // function type's return.
                    if (call.Callee is CallExpression innerCall)
                    {
                        var innerFn = GetCallResultFunctionType(innerCall);
                        if (innerFn != null)
                        {
                            return innerFn.Return;
                        }
                    }
                    return new TypeDescriptor.Named("int");
                case MemberExpression mem:
                    // Field read: Config.count (static), p.count (instance field
                    // of a contract-typed variable), or expr.listVal (struct field).
                    // Falls back to int otherwise.
                    if (mem.Object is IdentifierExpression memObj)
                    {
                        // Enum member: Color.Red → the enum type.
                        if (IsEnumType(memObj.Name)) return new TypeDescriptor.Named(memObj.Name);
                        var fieldType = FindFieldType(memObj.Name, mem.Property);
                        if (fieldType != null) return fieldType;
                        // Instance method used as a value (method group):
                        // c.Bump / this.Bump carries its function type.
                        var recvType = memObj.Name == "this" && _currentContractName != null
                            ? new TypeDescriptor.Named(_currentContractName)
                            : FindVariableType(memObj.Name)
                              ?? (FindContract(ResolveTypeName(memObj.Name)) is { } namedRecv
                                  ? new TypeDescriptor.Named(namedRecv.Name) : null);
                        if (recvType is TypeDescriptor.Named recvNamed
                            && FindMethodGroupType(recvNamed.Name, mem.Property) is { } groupType)
                            return groupType;
                    }
                    // Chained: eval(...).listVal — infer the call's return type,
                    // then look up the field on that type.
                    if (mem.Object is CallExpression callObj && callObj.Symbol is FunctionDeclaration callFn
                        && callFn.ReturnType is TypeDescriptor.Named callRet && !callRet.IsEmpty)
                    {
                        var fieldType = FindFieldType(callRet.Name, mem.Property);
                        if (fieldType != null) return fieldType;
                    }
                    return new TypeDescriptor.Named("int");
                case BinaryExpression bin:
                    if (bin.Operator is "+" or "+=")
                    {
                        var leftType = InferType(bin.Left);
                        var rightType = InferType(bin.Right);
                        if (leftType?.IsString == true || rightType?.IsString == true)
                            return new TypeDescriptor.Named("string");
                    }
                    return new TypeDescriptor.Named("int");
                default:
                    // Pipes and other expressions default to int in v1.
                    return new TypeDescriptor.Named("int");
            }
        }

        private TypeDescriptor? FindVariableType(string name)
        {
            foreach (var scope in _scopes)
            {
                if (scope.TryGetValue(name, out var decl))
                {
                    return decl.Type.IsEmpty ? null : decl.Type;
                }
            }
            return null;
        }

        private static TypeDescriptor MapSystemTypeToLanguageType(MetadataTypeRef t)
        {
            if (t.IsArray)
            {
                var elementType = t.ElementType;
                return elementType != null
                    ? new TypeDescriptor.ArrayOf(MapSystemTypeToLanguageType(elementType))
                    : new TypeDescriptor.ArrayOf(new TypeDescriptor.Named("int"));
            }
            if (t.Is("System.String")) return new TypeDescriptor.Named("string");
            if (t.Is("System.Object")) return new TypeDescriptor.Named("object");
            if (t.Is("System.Boolean")) return new TypeDescriptor.Named("bool");
            if (t.Is("System.Double")) return new TypeDescriptor.Named("double");
            if (t.Is("System.Single")) return new TypeDescriptor.Named("float");
            if (t.Is("System.Int64")) return new TypeDescriptor.Named("int64");
            if (t.Is("System.Void")) return new TypeDescriptor.Named("void");
            return new TypeDescriptor.Named("int");
        }

        // ── Generic call-site resolution ─────────────────────────────

        /// <summary>True when a function is a generic target: it declares type
        /// parameters itself, or lives on a generic contract.</summary>
        private bool IsGenericTarget(FunctionDeclaration fn)
            => fn.IsGeneric || (fn.ContractName != null && FindGenericContract(fn.ContractName) != null);

        private ContractDeclaration? FindGenericContract(string name)
        {
            if (_program == null) return null;
            return _program.Contracts.FirstOrDefault(c => c.IsGeneric && (c.Name == name || c.FullName == name));
        }

        /// <summary>
        /// Substitutes type parameters in a descriptor using <paramref name="map"/>.
        /// Only mapped parameters (actual type parameters like T) are substituted;
        /// concrete types like int, string, etc. pass through unchanged.
        /// </summary>
        private static TypeDescriptor SubstituteType(TypeDescriptor type, IReadOnlyDictionary<string, TypeDescriptor> map)
        {
            switch (type)
            {
                case TypeDescriptor.Named n:
                    return map.TryGetValue(n.Name, out var mapped) ? mapped : type;
                case TypeDescriptor.ArrayOf a:
                    return new TypeDescriptor.ArrayOf(SubstituteType(a.Element, map));
                case TypeDescriptor.Function f:
                    return new TypeDescriptor.Function(
                        f.Parameters.Select(p => SubstituteType(p, map)).ToList(),
                        SubstituteType(f.Return, map));
                case TypeDescriptor.GenericInstance g:
                    return new TypeDescriptor.GenericInstance(
                        g.Name,
                        g.Arguments.Select(a => SubstituteType(a, map)).ToList());
                default:
                    return type;
            }
        }

        /// <summary>
        /// A copy of <paramref name="fn"/> with its type parameters (and its
        /// generic contract's parameters) substituted to concrete types, so
        /// inference and codegen see the specialized signature. The concrete
        /// contract type arguments are recorded on the copy's
        /// <see cref="FunctionDeclaration.TypeArguments"/> so the codegen can
        /// emit the materialized declaring name.
        /// </summary>
        private static FunctionDeclaration SubstituteFunction(FunctionDeclaration fn, IReadOnlyDictionary<string, TypeDescriptor> map, ContractDeclaration? genericContract = null)
        {
            var copy = new FunctionDeclaration(fn.Name, fn.Line, fn.Column)
            {
                IsStatic = fn.IsStatic,
                IsInstance = fn.IsInstance,
                Access = fn.Access,
                ContractName = fn.ContractName,
                ReturnType = fn.ReturnType != null ? SubstituteType(fn.ReturnType, map) : null,
                SourceFile = fn.SourceFile,
                GenericOrigin = fn.GenericOrigin ?? fn,
            };
            if (genericContract != null)
            {
                foreach (var tp in genericContract.TypeParameters)
                    copy.TypeArguments.Add(map.TryGetValue(tp, out var arg) ? arg : new TypeDescriptor.Named("object"));
            }
            foreach (var tp in fn.TypeParameters)
                copy.FunctionTypeArguments.Add(map.TryGetValue(tp, out var arg) ? arg : new TypeDescriptor.Named("object"));
            foreach (var p in fn.Parameters)
                copy.Parameters.Add(new Parameter(p.Name, SubstituteType(p.Type, map), p.Line, p.Column));
            return copy;
        }

        /// <summary>
        /// The type-parameter map for a generic contract instantiation:
        /// <c>Box&lt;int&gt;</c> → <c>{ T → int }</c>.
        /// </summary>
        private Dictionary<string, TypeDescriptor> TypeParamMap(ContractDeclaration contract, TypeDescriptor.GenericInstance g)
        {
            var map = new Dictionary<string, TypeDescriptor>();
            for (int i = 0; i < contract.TypeParameters.Count && i < g.Arguments.Count; i++)
                map[contract.TypeParameters[i]] = g.Arguments[i];
            return map;
        }

        /// <summary>
        /// Infers the type-parameter substitution for a call to a generic
        /// function: explicit type args seed the map, then each argument's type
        /// is unified against the parameter's type (a parameter typed with a
        /// type parameter binds it). Unbound parameters default to <c>object</c>.
        /// </summary>
        private Dictionary<string, TypeDescriptor> InferSubstitution(FunctionDeclaration fn, CallExpression call, IReadOnlyDictionary<string, TypeDescriptor>? seed = null)
        {
            var map = new Dictionary<string, TypeDescriptor>();
            if (seed != null)
                foreach (var (k, v) in seed) map[k] = v;

            // Explicit type args seed the function's own parameters in order.
            var fixedTypeParams = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < fn.TypeParameters.Count && i < call.TypeArguments.Count; i++)
            {
                map[fn.TypeParameters[i]] = call.TypeArguments[i];
                fixedTypeParams.Add(fn.TypeParameters[i]);
            }

            // Unify argument types against parameter types.
            var functionTypeParams = new HashSet<string>(fn.TypeParameters, StringComparer.Ordinal);
            for (int i = 0; i < fn.Parameters.Count && i < call.Arguments.Count; i++)
            {
                var paramType = fn.Parameters[i].Type;
                var argType = InferType(call.Arguments[i]);
                if (argType == null) continue;
                BindFrom(paramType, argType, map, functionTypeParams, fixedTypeParams);
            }

            // Unbound function type parameters default to object so a
            // specialized signature never leaks a bare type-parameter name.
            foreach (var tp in fn.TypeParameters)
                if (!map.ContainsKey(tp)) map[tp] = new TypeDescriptor.Named("object");

            return map;
        }

        /// <summary>Binds type parameters in <paramref name="paramType"/> from
        /// the concrete <paramref name="argType"/> (e.g. <c>T</c> ← <c>int</c>,
        /// <c>T[]</c> ← <c>int[]</c>).</summary>
        private static void BindFrom(
            TypeDescriptor paramType,
            TypeDescriptor argType,
            Dictionary<string, TypeDescriptor> map,
            IReadOnlySet<string> functionTypeParams,
            IReadOnlySet<string> fixedTypeParams)
        {
            switch (paramType)
            {
                case TypeDescriptor.Named n
                    when functionTypeParams.Contains(n.Name) && !fixedTypeParams.Contains(n.Name):
                    map[n.Name] = argType;
                    break;
                case TypeDescriptor.ArrayOf pa when argType is TypeDescriptor.ArrayOf aa:
                    BindFrom(pa.Element, aa.Element, map, functionTypeParams, fixedTypeParams);
                    break;
                case TypeDescriptor.Function pf when argType is TypeDescriptor.Function af:
                    for (int i = 0; i < pf.Parameters.Count && i < af.Parameters.Count; i++)
                        BindFrom(pf.Parameters[i], af.Parameters[i], map, functionTypeParams, fixedTypeParams);
                    BindFrom(pf.Return, af.Return, map, functionTypeParams, fixedTypeParams);
                    break;
                case TypeDescriptor.GenericInstance pg when argType is TypeDescriptor.GenericInstance ag
                    && pg.Name.Equals(ag.Name, StringComparison.OrdinalIgnoreCase):
                    for (int i = 0; i < pg.Arguments.Count && i < ag.Arguments.Count; i++)
                        BindFrom(pg.Arguments[i], ag.Arguments[i], map, functionTypeParams, fixedTypeParams);
                    break;
            }
        }

        /// <summary>
        /// Resolves a generic call target: validates explicit type args, infers
        /// the substitution (explicit args + argument unification + seed), and
        /// returns the substituted copy of the declaration. Returns the original
        /// when the target isn't generic.
        /// </summary>
        private FunctionDeclaration? ResolveGenericTarget(FunctionDeclaration fn, CallExpression call, IReadOnlyDictionary<string, TypeDescriptor>? seed = null)
        {
            // Explicit type args must be validated even for non-generic targets
            // (doubleIt<int>(x) is an error), so check them before the
            // IsGenericTarget early return.
            if (call.TypeArguments.Count > 0)
            {
                if (!fn.IsGeneric)
                {
                    Error($"Function '{fn.Name}' is not generic — cannot supply type arguments", call.Line, call.Column);
                    return fn;
                }
                if (call.TypeArguments.Count != fn.TypeParameters.Count)
                {
                    Error(
                        $"Function '{fn.Name}' expects {fn.TypeParameters.Count} type argument(s), got {call.TypeArguments.Count}",
                        call.Line, call.Column);
                    return fn;
                }
                foreach (var ta in call.TypeArguments)
                {
                    if (!IsValidTypeInContext(ta))
                        Error($"Unknown type argument '{ta}'", call.Line, call.Column);
                }
            }

            if (!IsGenericTarget(fn)) return fn;

            var map = InferSubstitution(fn, call, seed);
            var genericContract = fn.ContractName != null ? FindGenericContract(fn.ContractName) : null;
            return SubstituteFunction(fn, map, genericContract);
        }

        /// <summary>
        /// Resolves the static type of an arbitrary member-access chain used as
        /// a receiver: <c>this.Module.Classes</c> → the <c>List&lt;ClassNode&gt;</c>
        /// field type. Walks Identifier / MemberExpression / CallExpression /
        /// IndexExpression roots, deriving each hop's declared type descriptor.
        /// Returns null when the type cannot be determined.
        /// </summary>
        private TypeDescriptor? ResolveChainType(Expression expr)
        {
            switch (expr)
            {
                case IdentifierExpression id:
                    // `this` → the current contract; a variable → its declared type.
                    if (id.Name == "this" && _currentContractName != null)
                        return new TypeDescriptor.Named(_currentContractName);
                    var varType = FindVariableType(id.Name);
                    if (varType != null) return varType;
                    // Type-rooted chain (`GameRoot.SelectedWorld.Add(...)`): the
                    // identifier names a contract, not a variable, and the next
                    // hop is a static field on it. Without this the chain type
                    // is null and the whole call fails to resolve.
                    string resolvedType = ResolveTypeName(id.Name);
                    return FindContract(resolvedType) != null
                        ? new TypeDescriptor.Named(resolvedType)
                        : null;
                case MemberExpression mem:
                {
                    var ownerType = ResolveChainType(mem.Object);
                    return ResolveFieldTypeOnDescriptor(ownerType, mem.Property);
                }
                case CallExpression call:
                    if (call.ImplicitNew != null)
                        return call.ImplicitNew.TypeArguments.Count > 0
                            ? new TypeDescriptor.GenericInstance(
                                ResolveTypeName(call.ImplicitNew.TypeName),
                                call.ImplicitNew.TypeArguments.ToList())
                            : new TypeDescriptor.Named(ResolveTypeName(call.ImplicitNew.TypeName));
                    if (call.Symbol is ExternalMethod em)
                        return MapSystemTypeToLanguageType(em.ReturnType);
                    if (call.Symbol is FunctionDeclaration fd && fd.ReturnType != null && !fd.ReturnType.IsEmpty)
                        return fd.ReturnType;
                    return null;
                case IndexExpression idx:
                    if (idx.Target is IdentifierExpression idxId
                        && FindVariableType(idxId.Name) is TypeDescriptor.ArrayOf arrT)
                        return arrT.Element;
                    return null;
                default:
                    return InferType(expr);
            }
        }

        /// <summary>
        /// The declared type descriptor of <paramref name="fieldName"/> on the
        /// owners represented by <paramref name="ownerType"/> (a contract name,
        /// a struct name, or a generic-instance name). Handles inherited and
        /// statically-declared fields. Returns null when the field isn't found.
        /// </summary>
        private TypeDescriptor? ResolveFieldTypeOnDescriptor(TypeDescriptor? ownerType, string fieldName)
        {
            if (ownerType == null) return null;
            switch (ownerType)
            {
                case TypeDescriptor.Named n:
                    return FindFieldType(n.Name, fieldName)
                        ?? FindStaticFieldType(n.Name, fieldName);
                case TypeDescriptor.GenericInstance g:
                    // Field on a generic instance's contract (e.g. an indexer or
                    // backing collection declared on the generic contract), or on
                    // an external helper module's static field.
                    if (FindGenericContract(g.Name) is { } genContract)
                    {
                        var declaring = FindFieldDeclaringContract(genContract, fieldName, staticOnly: false);
                        return declaring?.Fields.FirstOrDefault(f => f.Name == fieldName)?.Type;
                    }
                    var staticField = FindStaticFieldType(g.Name, fieldName);
                    if (staticField != null) return staticField;
                    // Hop on the element type of a List<T>-style external: a
                    // genuine multi-word chain like list.SubList isn't a thing
                    // here, so fall through.
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>The static field type of <paramref name="fieldName"/> on a contract.</summary>
        private TypeDescriptor? FindStaticFieldType(string ownerName, string fieldName)
        {
            if (_program == null) return null;
            var contract = FindContract(ownerName);
            if (contract == null) return null;
            var declaring = FindFieldDeclaringContract(contract, fieldName, staticOnly: true);
            return declaring?.Fields.FirstOrDefault(f => f.Name == fieldName)?.Type;
        }

        /// <summary>
        /// Resolves a method <c>receiverExpr.methodName(args)</c> where
        /// <paramref name="receiverType"/> is the receiver's static type. Binds
        /// user contract instance methods, generic-contract methods, and
        /// external helper modules reached instance-style (receiver as first
        /// argument). Returns true when the call was bound.
        /// </summary>
        private bool ResolveMethodOnReceiverType(TypeDescriptor receiverType, string methodName, CallExpression call, Expression receiverExpr)
        {
            switch (receiverType)
            {
                case TypeDescriptor.Named n:
                    if (FindContract(n.Name) is { } contract)
                    {
                        var member = FindMethodIncludingBase(contract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                        if (member != null)
                        {
                            if (!IsAccessibleFrom(member.Access, member.ContractName ?? ""))
                            {
                                Error(
                                    $"Method '{member.ContractName}.{methodName}' is {AccessName(member.Access)} — not accessible from '{_currentContractName}'",
                                    call.Line, call.Column);
                            }
                            call.Symbol = member;
                            _usedFunctions.Add(member.Name);
                            _usedTypes.Add(contract.FullName);
                            return true;
                        }
                    }
                    break;

                case TypeDescriptor.GenericInstance g:
                    // User generic contract instance: a.getValue().
                    if (FindGenericContract(g.Name) is { } genContract
                        && FindMethodIncludingBase(genContract, methodName, instanceOnly: true, argCount: call.Arguments.Count) is { } genMethod)
                    {
                        call.Symbol = ResolveGenericTarget(genMethod, call, TypeParamMap(genContract, g));
                        _usedFunctions.Add(genMethod.Name);
                        _usedTypes.Add(g.Name);
                        _usedTypes.Add(genContract.FullName);
                        return true;
                    }
                    // External helper module reached instance-style: the receiver
                    // is the static method's first argument
                    // (this.Module.Classes.Add(node) → List.Add(recv, node)).
                    if (_symbolTable.TryResolveMethod(g.Name, methodName, call.Arguments.Count, out var helperMethod)
                        && helperMethod is ExternalMethod helper)
                    {
                        if (IsAccessibleFrom(helper))
                        {
                            helper.ReceiverAsFirstArg = true;
                            call.Symbol = helper;
                            _usedTypes.Add(g.Name);
                            return true;
                        }
                    }
                    break;
            }
            return false;
        }

        /// <summary>
        /// True when an external method is public (external modules are only
        /// reachable through their public surface).
        /// </summary>
        private static bool IsAccessibleFrom(ExternalMethod em) => em.IsPublic;

        private void ResolveCall(CallExpression call)
        {
            if (call.Callee is MemberExpression mem)
            {
                // Chain receiver: this.Module.Classes.Add(node) — a multi-level
                // member chain (or a call/index result) as the receiver. The
                // single-level cases below assume an identifier root, so resolve
                // the receiver's type through the chain and bind the method on it.
                if (mem.Object is not IdentifierExpression)
                {
                    var chainType = ResolveChainType(mem.Object);
                    if (chainType != null && ResolveMethodOnReceiverType(chainType, mem.Property, call, mem.Object))
                    {
                        return;
                    }
                    // Fall through — an unknown chain still reports the standard
                    // error below rather than emitting a misbound call.
                }
                // General extension dispatch — handles receivers that are not
                // identifier-rooted paths (e.g. 5.DoubleIt(), "hi".Ext()).
                // TryGetModuleAccessPath below requires Identifier root and
                // would skip literals, so infer the receiver type directly.
                {
                    var recvType = InferType(mem.Object);
                    if (recvType is TypeDescriptor.Named recvNamed)
                    {
                        var ext = FindExtensionMethod(recvNamed.Name, mem.Property);
                        if (ext != null)
                        {
                            call.Symbol = ext;
                            _usedFunctions.Add(ext.Name);
                            _usedTypes.Add(recvNamed.Name);
                            return;
                        }
                    }
                    else if (recvType is TypeDescriptor.GenericInstance recvGen)
                    {
                        var ext = FindExtensionMethod(recvGen.Name, mem.Property);
                        if (ext != null)
                        {
                            call.Symbol = ext;
                            _usedFunctions.Add(ext.Name);
                            _usedTypes.Add(recvGen.Name);
                            return;
                        }
                    }
                }

                // Collect the dotted base path: IO.Println → "IO",
                // ObjektRT.Stdlib.System.IO.Println → "ObjektRT.Stdlib.System.IO".
                if (TryGetModuleAccessPath(mem, out var moduleName))
                {
                    string methodName = mem.Property;

                    if (_symbolTable.TryResolveMethod(moduleName, methodName, call.Arguments.Count, out var moduleMethod))
                    {
                        // A method reached through a type/module name must be
                        // static — an instance method needs an object created
                        // with `new`. (Stdlib modules resolve as ExternalMethod.)
                        if (moduleMethod is FunctionDeclaration udf && !udf.IsStatic)
                        {
                            Error(
                                $"Instance method '{methodName}' cannot be called on type '{moduleName}' — create an instance with 'new {moduleName}()' first.",
                                call.Line, call.Column);
                            return;
                        }
                        if (moduleMethod is FunctionDeclaration moduleFn)
                        {
                            // Generic static on a generic contract: Box.wrap(7)
                            // — the contract's T is inferred from the argument.
                            var genericContract = FindGenericContract(moduleName);
                            var seed = genericContract != null
                                ? new Dictionary<string, TypeDescriptor>()
                                : null;
                            call.Symbol = ResolveGenericTarget(moduleFn, call, seed);
                            _usedFunctions.Add(moduleFn.Name);
                            _usedTypes.Add(moduleName);
                        }
                        else
                        {
                            call.Symbol = moduleMethod;
                        }
                        _usedModulePaths.Add(moduleName);
                        return;
                    }

                    // Inherited static: Dog.species() where species lives on
                    // Animal (the dotted form of Dog::species()).
                    if (FindContract(moduleName) is { } staticOwnerContract
                        && FindMethodIncludingBase(staticOwnerContract, methodName, instanceOnly: false, argCount: call.Arguments.Count) is { IsStatic: true } inheritedStaticDot)
                    {
                        if (!IsAccessibleFrom(inheritedStaticDot.Access, inheritedStaticDot.ContractName ?? ""))
                        {
                            Error(
                                $"Method '{inheritedStaticDot.ContractName}.{methodName}' is {AccessName(inheritedStaticDot.Access)} — not accessible from '{_currentContractName}'",
                                call.Line, call.Column);
                        }
                        call.Symbol = inheritedStaticDot;
                        _usedFunctions.Add(inheritedStaticDot.Name);
                        _usedTypes.Add(moduleName);
                        _usedTypes.Add(staticOwnerContract.FullName);
                        return;
                    }

                    if (moduleName.Contains('.'))
                    {
                        // Dotted chain that isn't a bound module. Try to resolve
                        // the first segment as a variable of struct type with a
                        // field of GenericInstance type that has the method.
                        // e.g. bindings.listVal.Count() where "bindings" is a
                        // Value struct with field listVal: ValueList<Value>.
                        var firstSeg = moduleName;
                        int dotIdx = moduleName.IndexOf('.');
                        if (dotIdx > 0) firstSeg = moduleName.Substring(0, dotIdx);
                        if (IsVariableDefined(firstSeg)
                            && FindVariableType(firstSeg) is TypeDescriptor.Named firstVarType
                            && FindStruct(firstVarType.Name) is { } firstStruct)
                        {
                            foreach (var field in firstStruct.Fields)
                            {
                                if (field.Type is TypeDescriptor.GenericInstance fg
                                    && FindGenericContract(fg.Name) is { } fieldGenContract)
                                {
                                    var fm = FindMethodIncludingBase(fieldGenContract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                                    if (fm != null)
                                    {
                                        call.Symbol = ResolveGenericTarget(fm, call, TypeParamMap(fieldGenContract, fg));
                                        _usedFunctions.Add(fm.Name);
                                        _usedTypes.Add(firstVarType.Name);
                                        return;
                                    }
                                }
                            }
                        }
                        // Extension methods on facade-typed receivers:
                        // owner.GetOrAddTransform() where owner is a linked-type
                        // expression (dotted path that isn't a bound module or
                        // struct field). Fall back to the extension lookup on the
                        // receiver's type — inferred when possible, else resolved
                        // from the current contract's field table for
                        // `this.<field>` receivers (incl. fields materialized
                        // from external bases like ComponentBase.Owner).
                        TypeDescriptor.Named? recvExtType = InferType(mem.Object) as TypeDescriptor.Named;
                        if (recvExtType == null)
                        {
                            string recvExpr = moduleName;   // dotted base path, e.g. "this.Owner"
                            int lastDot = recvExpr.LastIndexOf('.');
                            if (lastDot >= 0
                                && recvExpr[..lastDot].Trim() is "this" or "self"
                                && _currentContractName != null
                                && FindContract(_currentContractName) is { } curExtContract)
                            {
                                string fieldName = recvExpr[(lastDot + 1)..].Trim();
                                for (var bc = curExtContract; bc != null; bc = BaseContract(bc))
                                {
                                    var fld = bc.Fields.FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
                                    if (fld != null && fld.Type is TypeDescriptor.Named fieldNamed)
                                    {
                                        recvExtType = fieldNamed;
                                        break;
                                    }
                                }
                            }
                        }
                        if (recvExtType != null)
                        {
                            var extFallback = FindExtensionMethod(recvExtType.Name, methodName)
                                ?? FindExtensionMethod(recvExtType.Name.Split('.').Last(), methodName);
                            if (extFallback != null)
                            {
                                call.Symbol = extFallback;
                                _usedFunctions.Add(extFallback.Name);
                                _usedTypes.Add(recvExtType.Name);
                                return;
                            }
                        }
                        Error($"External method '{moduleName}.{methodName}' not found.", call.Line, call.Column);
                        return;
                    }

                    // Single-segment base: try the existing instance-method resolution
                    // (c.method() where c is a variable of a contract type).
                    string className = moduleName;

                    // this.method() — an instance method call on the implicit
                    // receiver. Resolves against the current contract (or its
                    // bases); inside a generic contract body the member is the
                    // ORIGINAL declaration (the VM substitutes during
                    // materialization).
                    if (className == "this" && _currentIsInstance && _currentContractName != null)
                    {
                        var thisContract = FindContract(_currentContractName);
                        if (thisContract != null)
                        {
                            var member = FindMethodIncludingBase(thisContract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                            if (member != null)
                            {
                                if (!IsAccessibleFrom(member.Access, member.ContractName ?? ""))
                                {
                                    Error(
                                        $"Method '{member.ContractName}.{methodName}' is {AccessName(member.Access)} — not accessible from '{_currentContractName}'",
                                        call.Line, call.Column);
                                }
                                call.Symbol = member;
                                _usedFunctions.Add(member.Name);
                                _usedTypes.Add(thisContract.FullName);
                                return;
                            }
                        }
                    }

                    // Chained member access: bindings.listVal.Count() — when
                    // the first segment is a variable of struct type, resolve
                    // the field, then check for methods on the field's type.
                    if (IsVariableDefined(className))
                    {
                        var varType = FindVariableType(className);
                        if (varType is TypeDescriptor.Named n && FindStruct(n.Name) is { } structDecl)
                        {
                            // Check if any struct field of GenericInstance type
                            // has the method — this handles chained access like
                            // bindings.listVal.Count() where "Count" is on the
                            // field's type, not the struct itself.
                            foreach (var field in structDecl.Fields)
                            {
                                if (field.Type is TypeDescriptor.GenericInstance fg
                                    && FindGenericContract(fg.Name) is { } fieldGenContract)
                                {
                                    var fm = FindMethodIncludingBase(fieldGenContract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                                    if (fm != null)
                                    {
                                        call.Symbol = ResolveGenericTarget(fm, call, TypeParamMap(fieldGenContract, fg));
                                        _usedFunctions.Add(fm.Name);
                                        _usedTypes.Add(n.Name);
                                        return;
                                    }
                                }
                            }
                        }
                    }

                    // User-contract instance method call: c.method() where c is a
                    // variable whose type is a contract with that method. Walks
                    // the base chain so inherited methods resolve (Dog.speak()
                    // finds Animal.speak).
                    if (IsVariableDefined(className))
                    {
                        var varType = FindVariableType(className);
                        if (varType is TypeDescriptor.Named n
                            && _contractsByName.TryGetValue(n.Name, out var contract))
                        {
                            var member = FindMethodIncludingBase(contract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                            if (member != null)
                            {
                                if (!IsAccessibleFrom(member.Access, member.ContractName ?? ""))
                                {
                                    Error(
                                        $"Method '{member.ContractName}.{methodName}' is {AccessName(member.Access)} — not accessible from '{_currentContractName}'",
                                        call.Line, call.Column);
                                }
                                call.Symbol = member;
                                _usedFunctions.Add(member.Name);
                                _usedTypes.Add(n.Name);
                                _usedTypes.Add(contract.FullName);
                                return;
                            }
                        }
                        // Generic contract instance: b.get() where b: Box<int>.
                        if (varType is TypeDescriptor.GenericInstance g
                            && FindGenericContract(g.Name) is { } genContract)
                        {
                            var member = FindMethodIncludingBase(genContract, methodName, instanceOnly: true, argCount: call.Arguments.Count);
                            if (member != null)
                            {
                                if (!IsAccessibleFrom(member.Access, member.ContractName ?? ""))
                                {
                                    Error(
                                        $"Method '{member.ContractName}.{methodName}' is {AccessName(member.Access)} — not accessible from '{_currentContractName}'",
                                        call.Line, call.Column);
                                }
                                call.Symbol = ResolveGenericTarget(member, call, TypeParamMap(genContract, g));
                                _usedFunctions.Add(member.Name);
                                _usedTypes.Add(g.Name);
                                _usedTypes.Add(genContract.FullName);
                                return;
                            }
                        }
                        // Fall through to error below.
                    }

                    // A field of function/delegate type being called directly:
                    // a struct field (h.add(args)), a contract instance field
                    // (this.add(args)), or a field reached through a contract/
                    // struct-typed variable (box.add(args)). The field type is a
                    // Function or Delegate<F>. We don't set call.Symbol — the
                    // codegen resolves the field access and emits a delegate
                    // Invoke.
                    if (TryResolveDelegateFieldCall(className, methodName))
                    {
                        _usedTypes.Add(className);
                        return;
                    }

                    // Extension fallback for dotted paths that passed
                    // TryGetModuleAccessPath (e.g. chained struct field
                    // receivers). The general literal/variable case is already
                    // handled at the top of ResolveCall via InferType.
                    if (IsVariableDefined(className))
                    {
                        var recvVarType = FindVariableType(className);
                        if (recvVarType is TypeDescriptor.Named rvn)
                        {
                            var extMethod = FindExtensionMethod(rvn.Name, methodName);
                            if (extMethod != null)
                            {
                                call.Symbol = extMethod;
                                _usedFunctions.Add(extMethod.Name);
                                _usedTypes.Add(rvn.Name);
                                return;
                            }
                        }
                        if (recvVarType is TypeDescriptor.GenericInstance rgv)
                        {
                            var extMethod = FindExtensionMethod(rgv.Name, methodName);
                            if (extMethod != null)
                            {
                                call.Symbol = extMethod;
                                _usedFunctions.Add(extMethod.Name);
                                _usedTypes.Add(rgv.Name);
                                return;
                            }
                        }
                    }

                    // Shadow host fallback for instance variable: c.shadowMethod() where shadowMethod only on host
                    if (IsVariableDefined(className))
                    {
                        var vt = FindVariableType(className);
                        string? typeName = vt is TypeDescriptor.Named nn ? nn.Name : vt is TypeDescriptor.GenericInstance gg ? gg.Name : null;
                        if (typeName != null && _symbolTable.IsShadowedModule(typeName))
                        {
                            var wire = _symbolTable.GetShadowWireName(typeName);
                            if (wire != null && _symbolTable.TryResolveMethod(wire, methodName, call.Arguments.Count, out var hostM))
                            {
                                call.Symbol = hostM;
                                _usedFunctions.Add(methodName);
                                _usedTypes.Add(typeName);
                                return;
                            }
                            // also try direct name if wire lookup failed
                            if (_symbolTable.TryResolveMethod(typeName, methodName, call.Arguments.Count, out var hostM2))
                            {
                                call.Symbol = hostM2;
                                _usedFunctions.Add(methodName);
                                _usedTypes.Add(typeName);
                                return;
                            }
                        }
                    }

                    Error($"External method '{className}.{methodName}' not found.", call.Line, call.Column);
                }
            }
            else if (call.Callee is ScopedAccessExpression scoped)
            {
                // Module::Method(...) — external stdlib or a static function on a contract.
                if (_symbolTable.TryResolveMethod(scoped.Module, scoped.Member, call.Arguments.Count, out var scopedMethod))
                {
                    if (scopedMethod is FunctionDeclaration scopedFn)
                    {
                        // Box::wrap(7) — generic static on a generic contract;
                        // Box<int>::reset() — explicit type args on the module.
                        var genericContract = FindGenericContract(scoped.Module);
                        var seed = genericContract != null
                            ? new Dictionary<string, TypeDescriptor>()
                            : null;
                        call.Symbol = ResolveGenericTarget(scopedFn, call, seed);
                        _usedFunctions.Add(scopedFn.Name);
                        _usedTypes.Add(scoped.Module);
                    }
                    else
                    {
                        call.Symbol = scopedMethod;
                    }
                    return;
                }
                // Inherited static: Dog::Speak() where Speak lives on Animal.
                // (The undefined-module/member case is reported here too so the
                // symbol links and call.Symbol is set for the codegen.)
                if (FindContract(scoped.Module) is { } scopedContract
                    && FindMethodIncludingBase(scopedContract, scoped.Member, instanceOnly: false, argCount: call.Arguments.Count) is { IsStatic: true } inheritedStatic)
                {
                    if (!IsAccessibleFrom(inheritedStatic.Access, inheritedStatic.ContractName ?? ""))
                    {
                        Error(
                            $"Method '{inheritedStatic.ContractName}.{scoped.Member}' is {AccessName(inheritedStatic.Access)} — not accessible from '{_currentContractName}'",
                            call.Line, call.Column);
                    }
                    call.Symbol = ResolveGenericTarget(inheritedStatic, call);
                    _usedFunctions.Add(inheritedStatic.Name);
                    _usedTypes.Add(scoped.Module);
                    return;
                }
                // (The undefined-module/member case is already reported by
                // AnalyzeExpression's ScopedAccessExpression branch.)
            }
            else if (call.Callee is HostCallExpression hostCall)
            {
                // host.Method(args) — explicit call to the shadow target's C#
                // binding. Valid only inside a shadowed contract; host wins.
                if (_currentContractName == null || !_symbolTable.IsShadowedModule(_currentContractName))
                {
                    Error(
                        "'host' can only be used inside a contract marked <ShadowBinding(...)>",
                        call.Line, call.Column);
                    return;
                }
                var shadowWire = _symbolTable.GetShadowWireName(_currentContractName);
                if (shadowWire == null)
                {
                    Error(
                        $"'{_currentContractName}' has no shadow target", call.Line, call.Column);
                    return;
                }
                string shortWire = shadowWire.Contains('.')
                    ? shadowWire[(shadowWire.LastIndexOf('.') + 1)..]
                    : shadowWire;
                if (_symbolTable.TryResolveHostMethod(shortWire, hostCall.MethodName, call.Arguments.Count, out var hostMethod))
                {
                    call.Symbol = hostMethod;
                    _usedFunctions.Add(hostMethod!.MethodName);
                    _usedTypes.Add(_currentContractName);
                    return;
                }
                Error(
                    $"Host method '{hostCall.MethodName}' not found on shadow target '{shortWire}'",
                    call.Line, call.Column);
            }
            else if (call.Callee is IdentifierExpression ident)
            {
                // Bare call: a defined function, a lambda, a function-typed
                // value, or implicit construction <c>TypeName(args)</c>.
                bool isFunctionValue = ident.Name.StartsWith("__lambda_") || IsVariableDefined(ident.Name);
                if (!_definedFunctions.Contains(ident.Name) && !isFunctionValue)
                {
                    var implicitContract = FindContract(ident.Name);
                    var implicitStruct = FindStruct(ident.Name);
                    if (implicitContract != null || implicitStruct != null)
                    {
                        var newExpr = new NewExpression(ident.Name, call.Line, call.Column);
                        newExpr.Arguments.AddRange(call.Arguments);
                        newExpr.TypeArguments.AddRange(call.TypeArguments);
                        if (call.Initializer != null)
                        {
                            newExpr.Initializer.AddRange(call.Initializer);
                            call.Initializer = null;
                        }
                        call.ImplicitNew = newExpr;
                        AnalyzeExpression(newExpr);
                        _usedTypes.Add(ident.Name);
                        return;
                    }
                    Error($"Undefined function: '{ident.Name}'", call.Line, call.Column);
                }
                else if (!isFunctionValue && IsInvalidBareInstanceCall(ident.Name))
                {
                    // An instance method called bare from a context that has no
                    // implicit `this` (or that belongs to another contract).
                    Error(
                        $"Instance method '{ident.Name}' requires an instance — call it on a 'new' object or declare it 'static fn'",
                        call.Line, call.Column);
                }
                else if (!isFunctionValue)
                {
                    // Prefer a method of the CURRENT contract (or a base) over
                    // a same-named method elsewhere: inside List<T>, a bare
                    // Get(0) is List.Get, not the first contract declaring
                    // Get. Falls back to the global function lookup.
                    FunctionDeclaration? fn = null;
                    if (_currentContractName != null && FindContract(_currentContractName) is { } currentContract)
                    {
                        fn = FindMethodIncludingBase(currentContract, ident.Name,
                            instanceOnly: _currentIsInstance, argCount: call.Arguments.Count);
                    }
                    fn ??= FindFunctionDecl(ident.Name);
                    if (fn != null)
                        call.Symbol = ResolveGenericTarget(fn, call);
                    _usedFunctions.Add(ident.Name);
                }
            }
            else if (call.Callee is CallExpression innerCall)
            {
                // f()(args) — calling the result of a call (a delegate/closure).
                var fnType = GetCallResultFunctionType(innerCall);
                if (fnType == null)
                {
                    Error($"Expression is not callable: it does not return a function", call.Line, call.Column);
                    return;
                }
                if (call.Arguments.Count != fnType.Parameters.Count)
                {
                    Error($"Function expects {fnType.Parameters.Count} argument(s), got {call.Arguments.Count}", call.Line, call.Column);
                    return;
                }
                call.Symbol = innerCall.Symbol;
            }
        }

        /// <summary>
        /// The function type of the delegate that a call produces — the call's
        /// result type when that result is a function type. Used to resolve
        /// <c>f()(args)</c>: the inner call must produce a delegate whose
        /// signature drives the outer invocation.
        /// </summary>
        private TypeDescriptor.Function? GetCallResultFunctionType(CallExpression call)
        {
            // f() where f's declared return type is a function type.
            if (call.Symbol is FunctionDeclaration fd)
            {
                if (fd.ReturnType is TypeDescriptor.Function fn)
                    return fn;
                // f() where f's declared return type is Delegate<F> — the
                // angle-bracket generic delegate form — unwrap to F so the
                // double-call f()(args) resolves its parameter list.
                if (fd.ReturnType is TypeDescriptor.GenericInstance gRet
                    && gRet.Name.Equals("Delegate", StringComparison.OrdinalIgnoreCase)
                    && gRet.Arguments.Count == 1
                    && gRet.Arguments[0] is TypeDescriptor.Function fnRet)
                    return fnRet;
            }

            // Bare function call by name: f() with f declared elsewhere.
            if (call.Callee is IdentifierExpression id
                && _functionReturnTypes.TryGetValue(id.Name, out var ret)
                && ret is TypeDescriptor.Function fnById)
            {
                return fnById;
            }

            // Calling a function-typed value: the value's type is the function
            // type of the call result (a delegate), so the delegate produced by
            // calling it has the value's function type's return.
            if (call.Callee is IdentifierExpression idVal)
            {
                var vType = FindVariableType(idVal.Name);
                if (vType is TypeDescriptor.Function f1 && f1.Return is TypeDescriptor.Function nested)
                    return nested;
                if (vType is TypeDescriptor.GenericInstance g
                    && g.Name.Equals("Delegate", StringComparison.OrdinalIgnoreCase)
                    && g.Arguments.Count == 1
                    && g.Arguments[0] is TypeDescriptor.Function gf
                    && gf.Return is TypeDescriptor.Function nestedDelegate)
                {
                    return nestedDelegate;
                }
            }

            return null;
        }

        /// <summary>True when a type descriptor is a function type or a
        /// <c>Delegate&lt;F&gt;</c> generic delegate type.</summary>
        private static bool IsFunctionOrDelegateType(TypeDescriptor t)
        {
            if (t is TypeDescriptor.Function) return true;
            return t is TypeDescriptor.GenericInstance g
                && g.Name.Equals("Delegate", StringComparison.OrdinalIgnoreCase)
                && g.Arguments.Count == 1
                && g.Arguments[0] is TypeDescriptor.Function;
        }

        /// <summary>
        /// True when <c>className.methodName(args)</c> is an invocation of a
        /// field whose type is a function/delegate. Handles a struct field
        /// (<c>h.add(args)</c>), a contract instance field through the implicit
        /// receiver (<c>this.add(args)</c>), and a contract instance field
        /// reached through a variable (<c>box.add(args)</c>). Sets nothing on
        /// <c>call</c> — the codegen resolves the field access and emits a
        /// delegate invoke.
        /// </summary>
        private bool TryResolveDelegateFieldCall(string receiverName, string fieldName)
        {
            if (receiverName == "this" && _currentIsInstance && _currentContractName != null)
            {
                if (FindContract(_currentContractName) is { } thisContract
                    && FindFieldDeclaringContract(thisContract, fieldName, staticOnly: false) is { } thisDecl)
                {
                    var thisField = thisDecl.Fields.FirstOrDefault(x => x.Name == fieldName);
                    return thisField != null && IsFunctionOrDelegateType(thisField.Type);
                }
                return false;
            }

            if (!IsVariableDefined(receiverName)) return false;
            if (FindVariableType(receiverName) is not TypeDescriptor.Named n) return false;

            if (FindContract(n.Name) is { } contract
                && FindFieldDeclaringContract(contract, fieldName, staticOnly: false) is { } decl)
            {
                var f = decl.Fields.FirstOrDefault(x => x.Name == fieldName);
                return f != null && IsFunctionOrDelegateType(f.Type);
            }

            if (FindStruct(n.Name) is { } structDecl)
            {
                var f = structDecl.Fields.FirstOrDefault(x => x.Name == fieldName);
                return f != null && IsFunctionOrDelegateType(f.Type);
            }
            return false;
        }
        /// IO.Println → "IO"; ObjektRT.Stdlib.System.IO.Println → "ObjektRT.Stdlib.System.IO".
        /// The outermost <see cref="MemberExpression.Property"/> is the member, not part of the path.
        /// Returns false when the base is not a pure identifier chain.
        /// </summary>
        private static bool TryGetModuleAccessPath(MemberExpression mem, out string modulePath)
        {
            modulePath = "";
            var segments = new Stack<string>();
            var current = mem.Object;
            while (current is MemberExpression inner)
            {
                segments.Push(inner.Property);
                current = inner.Object;
            }
            if (current is not IdentifierExpression root) return false;
            segments.Push(root.Name);
            modulePath = string.Join(".", segments);
            return true;
        }

        /// <summary>True when the member chain's base is a bound stdlib module (possibly dotted).</summary>
        private bool IsModuleAccessChain(MemberExpression mem)
            => TryGetModuleAccessPath(mem, out var modulePath) && _symbolTable.IsBoundModule(modulePath);

        /// <summary>True when a (possibly dotted) name is a user-declared contract, struct, or enum.</summary>
        private bool IsUserType(string name)
        {
            if (FindContract(name) != null) return true;
            if (FindStruct(name) != null) return true;
            return FindEnum(name) != null;
        }

        /// <summary>True when a member chain's base is a qualified user type reference (com.lib.Geo.Member).</summary>
        private bool IsTypeAccessChain(MemberExpression mem)
            => TryGetModuleAccessPath(mem, out var path) && IsUserType(path);

        // ── Design-by-contract analysis ──────────────────────────────

        /// <summary>
        /// Type-checks requires clauses. Each condition must be a boolean expression.
        /// Parameters are in scope (from the enclosing function/constructor).
        /// </summary>
        private void AnalyzeRequiresClauses(List<RequiresClause> requires, FunctionDeclaration? func)
        {
            foreach (var req in requires)
            {
                AnalyzeExpression(req.Condition);
                var condType = InferType(req.Condition);
                if (condType != null && condType is TypeDescriptor.Named n
                    && !n.Name.Equals("bool", StringComparison.OrdinalIgnoreCase)
                    && !n.IsEmpty)
                {
                    Warn(
                        $"Requires condition should be a boolean expression, got '{condType}'",
                        req.Line, req.Column);
                }
            }
        }

        /// <summary>
        /// Type-checks ensures clauses. A synthetic 'result' variable is in scope
        /// with the function's return type.
        /// </summary>
        private void AnalyzeEnsuresClauses(List<EnsuresClause> ensures, FunctionDeclaration func)
        {
            if (func.ReturnType == null || func.ReturnType is TypeDescriptor.Named r && r.Name.Equals("void", StringComparison.OrdinalIgnoreCase))
            {
                if (ensures.Count > 0)
                {
                    Error(
                        "ensures clauses cannot be used on void functions",
                        ensures[0].Line, ensures[0].Column);
                }
                return;
            }

            // Push a synthetic 'result' variable with the function's return type
            _scopes.Push(new Dictionary<string, VariableDeclaration>());
            _varMutability.Push(new Dictionary<string, bool>());
            DeclareVariable("result", func.ReturnType, func.Line, func.Column, trackUsage: false, warnOnShadow: false);

            foreach (var ens in ensures)
            {
                AnalyzeExpression(ens.Condition);
                var condType = InferType(ens.Condition);
                if (condType != null && condType is TypeDescriptor.Named n
                    && !n.Name.Equals("bool", StringComparison.OrdinalIgnoreCase)
                    && !n.IsEmpty)
                {
                    Warn(
                        $"Ensures condition should be a boolean expression, got '{condType}'",
                        ens.Line, ens.Column);
                }
            }

            _scopes.Pop();
            _varMutability.Pop();
        }

        /// <summary>
        /// Type-checks invariant clauses on a contract. 'this' is in scope.
        /// </summary>
        private void AnalyzeInvariantClauses(ContractDeclaration contract)
        {
            if (contract.Invariants.Count == 0) return;

            // Push a scope with 'this' for the invariant expressions
            _scopes.Push(new Dictionary<string, VariableDeclaration>());
            _varMutability.Push(new Dictionary<string, bool>());
            DeclareVariable("this", new TypeDescriptor.Named(contract.Name), contract.Line, contract.Column, trackUsage: false, warnOnShadow: false);

            foreach (var inv in contract.Invariants)
            {
                foreach (var cond in inv.Conditions)
                {
                    AnalyzeExpression(cond);
                    var condType = InferType(cond);
                    if (condType != null && condType is TypeDescriptor.Named n
                        && !n.Name.Equals("bool", StringComparison.OrdinalIgnoreCase)
                        && !n.IsEmpty)
                    {
                        Warn(
                            $"Invariant condition should be a boolean expression, got '{condType}'",
                            cond.Line, cond.Column);
                    }
                }
            }

            _scopes.Pop();
            _varMutability.Pop();
        }

        /// <summary>
        /// Checks if a method name exists as an extension method on the given type.
        /// Returns the FunctionDeclaration if found, null otherwise.
        /// </summary>
        public FunctionDeclaration? FindExtensionMethod(string targetType, string methodName)
        {
            if (_extensionMethods.TryGetValue(targetType, out var methods)
                && methods.TryGetValue(methodName, out var func))
            {
                return func;
            }
            return null;
        }
    }
}
