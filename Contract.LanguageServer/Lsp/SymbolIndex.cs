using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Contract.Compiler;
using Contract.Compiler.AST;
using Contract.Compiler.Parsing;
using Contract.Compiler.StandardLibrary;

namespace Contract.LanguageServer.Lsp;

public enum SymbolCategory
{
    Contract,
    Struct,
    Enum,
    Function,
    Constructor,
    Field,
    Parameter,
    Local,
}

/// <summary>A declaration discovered in the source: contract, struct, function, field, param or local.</summary>
public class SymbolInfo
{
    public required string Name { get; init; }
    /// <summary>Namespace-qualified wire name (com.example.Foo), or the short name when unnamed.</summary>
    public string? FullName { get; init; }
    /// <summary>Base type name for contracts (single inheritance), or null.</summary>
    public string? BaseTypeName { get; init; }
    /// <summary>True when the contract inherits from the built-in <c>Attribute</c>
    /// base (directly, transitively, or via the compiled @Attribute marker).</summary>
    public bool IsAttributeType { get; init; }
    public required SymbolCategory Category { get; init; }
    public required string Uri { get; init; }
    public int Line { get; init; }      // 1-based name-token position
    public int Column { get; init; }
    public int Length { get; init; }
    public SymbolInfo? Parent { get; init; }
    public List<SymbolInfo> Children { get; } = new();
    public List<SymbolInfo> Locals { get; } = new();
    public string? Detail { get; init; }
    public string? Doc { get; init; }
    public TypeDescriptor? VarType { get; init; }
    /// <summary>True when the source wrote an explicit <c>: T</c> annotation on
    /// this local/field — inlay type hints must not be shown for it.</summary>
    public bool HasExplicitTypeAnnotation { get; init; }
    /// <summary>True for declarations synthesized from an imported compiled
    /// module (.orbt/.oil) — they have no source position to navigate to.</summary>
    public bool IsExternal { get; init; }
    /// <summary>True when this declaration was inserted by a compile-time attribute hook.</summary>
    public bool IsGenerated { get; init; }
    /// <summary>Attribute name that generated this declaration (e.g. Derive).</summary>
    public string? GeneratedBy { get; init; }
    public Range SelectionRange { get; init; } = new();
    public Range ContainerRange { get; init; } = new();
}

/// <summary>The result of resolving an identifier at a position.</summary>
public class ResolvedTarget
{
    public SymbolInfo? Symbol { get; init; }
    public string? HoverText { get; init; }   // set when there is no source declaration (stdlib, modules)
}

/// <summary>
/// Indexes declarations across all files of a compilation and resolves identifier
/// references (hover / go-to-definition) using a pragmatic lexical model:
/// nearest declaration before the cursor inside the containing function, then
/// functions, then types, then stdlib modules.
/// </summary>
public class SymbolIndex
{
    private readonly List<SymbolInfo> _all = new();
    private readonly List<SymbolInfo> _functions = new();
    private readonly List<SymbolInfo> _contracts = new();
    private readonly List<SymbolInfo> _structs = new();
    private readonly List<SymbolInfo> _enums = new();
    private readonly Dictionary<string, List<SymbolInfo>> _byUri = new();
    private IReadOnlyList<bool>? _generatedLines;
    private IReadOnlyList<int>? _generatedLineToOriginal;
    private IReadOnlyList<int>? _generatedColumnToOriginal;
    private IReadOnlyList<string?>? _generatedBy;

    /// <summary>Serializes Build (now driven by debounced background compiles)
    /// against concurrent reads from request handlers, so a completion/hover
    /// can never observe a half-cleared index.</summary>
    private readonly object _gate = new();

    /// <summary>XML docs for the stdlib (Contract.Compiler.xml), or null when unavailable.</summary>
    public XmlDocProvider? XmlDocs { get; }

    // Compiled package modules (.purr/packages/*.orbt): synthesized declarations
    // are cached per file (mtime + length validated) so every compile can index
    // installed package types/namespaces without re-parsing the module.
    private sealed class PackageModuleDecls
    {
        public required List<ContractDeclaration> Contracts { get; init; }
        public required List<StructDeclaration> Structs { get; init; }
        public required List<EnumDeclaration> Enums { get; init; }
        public required string Uri { get; init; }
    }

    private static readonly Dictionary<string, (long Ticks, long Length, PackageModuleDecls Decls)> s_packageModules =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_packageModulesGate = new();

    public SymbolIndex(XmlDocProvider? xmlDocs = null)
    {
        XmlDocs = xmlDocs;
    }

    public void Build(CompilationResult result) { lock (_gate) BuildLocked(result); }

    private void BuildLocked(CompilationResult result)
    {
        _all.Clear();
        _functions.Clear();
        _contracts.Clear();
        _structs.Clear();
        _enums.Clear();
        _byUri.Clear();

        string? mainPathNorm = result.MainFile != null ? TextUtility.NormalizePath(result.MainFile.Path) : null;

        // Compiled references (.orbt/.oil): map each module type's wire name to
        // the file it was imported from, so the synthesized declarations below
        // can be attributed to a URI.
        var externalUris = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in result.Files.Values)
        {
            foreach (var extModule in file.Program.ExternalModules)
            {
                foreach (var cls in extModule.Classes) externalUris[cls.Name] = TextUtility.PathToUri(file.Path);
                foreach (var str in extModule.Structs) externalUris[str.Name] = TextUtility.PathToUri(file.Path);
            }
        }

        foreach (var file in result.Files.Values)
        {
            string uri = mainPathNorm != null && TextUtility.NormalizePath(file.Path) == mainPathNorm
                ? result.MainUri
                : TextUtility.PathToUri(file.Path);

            _generatedLines = file.GeneratedLines;
            _generatedLineToOriginal = file.GeneratedLineToOriginal;
            _generatedColumnToOriginal = file.GeneratedColumnToOriginal;
            _generatedBy = file.GeneratedBy;

            var tops = new List<SymbolInfo>();
            foreach (var contract in file.Program.Contracts)
                tops.Add(MakeContract(contract, uri, file.Tokens, file.Source));
            foreach (var st in file.Program.Structs)
                tops.Add(MakeStruct(st, uri, file.Tokens, null, file.Source));
            foreach (var en in file.Program.Enums)
                tops.Add(MakeEnum(en, uri, file.Tokens, null, file.Source));
            foreach (var fn in file.Program.Functions)
                tops.Add(MakeFunction(fn, uri, file.Tokens, null, file.Source));
            _byUri[uri] = tops;
        }
        _generatedLines = null;
        _generatedLineToOriginal = null;
        _generatedColumnToOriginal = null;
        _generatedBy = null;

        // Imported compiled modules expose their types through IsExternal
        // declarations synthesized onto the merged program. They have no source
        // tokens, so they get synthetic positions — but indexing them makes
        // completion, hover, and signature help see the library's members.
        // They are deliberately kept out of _byUri (no document symbols).
        var noTokens = new List<Token>();
        foreach (var c in result.Program.Contracts)
            if (c.IsExternal)
                MakeContract(c, ExternalUri(externalUris, c.FullName), noTokens, "");
        foreach (var s in result.Program.Structs)
            if (s.IsExternal)
                MakeStruct(s, ExternalUri(externalUris, s.FullName), noTokens, null, "");
        foreach (var e in result.Program.Enums)
            if (e.IsExternal)
                MakeEnum(e, ExternalUri(externalUris, e.FullName), noTokens, null, "");

        // Installed .coi packages (.purr/packages): index their module types too,
        // so package namespaces/types/members appear in completion even when the
        // current file has not imported them yet.
        IndexPackageModules();
    }

    private void IndexPackageModules()
    {
        var modules = ImportResolver.GetCompiledModules();
        if (modules.Count == 0) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _contracts) if (c.FullName != null) seen.Add(c.FullName);
        foreach (var s in _structs) if (s.FullName != null) seen.Add(s.FullName);
        foreach (var e in _enums) if (e.FullName != null) seen.Add(e.FullName);

        var noTokens = new List<Token>();
        foreach (var path in modules)
        {
            var decls = GetPackageModuleDecls(path);
            if (decls == null) continue;
            foreach (var c in decls.Contracts)
            {
                if (!seen.Add(c.FullName ?? c.Name)) continue;
                MakeContract(c, decls.Uri, noTokens, "");
            }
            foreach (var s in decls.Structs)
            {
                if (!seen.Add(s.FullName ?? s.Name)) continue;
                MakeStruct(s, decls.Uri, noTokens, null, "");
            }
            foreach (var e in decls.Enums)
            {
                if (!seen.Add(e.FullName ?? e.Name)) continue;
                MakeEnum(e, decls.Uri, noTokens, null, "");
            }
        }
    }

    private static PackageModuleDecls? GetPackageModuleDecls(string path)
    {
        long ticks = 0, length = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            ticks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
        }
        catch { return null; }

        lock (s_packageModulesGate)
        {
            if (s_packageModules.TryGetValue(path, out var hit) && hit.Ticks == ticks && hit.Length == length)
                return hit.Decls;
        }

        try
        {
            var module = CompiledReferenceLoader.ParseModule(path);
            var temp = new Program(1, 1);
            CompiledReferenceLoader.Synthesize(module, temp);
            var decls = new PackageModuleDecls
            {
                Contracts = temp.Contracts.ToList(),
                Structs = temp.Structs.ToList(),
                Enums = temp.Enums.ToList(),
                Uri = TextUtility.PathToUri(path),
            };
            lock (s_packageModulesGate)
            {
                if (s_packageModules.Count > 256) s_packageModules.Clear();
                s_packageModules[path] = (ticks, length, decls);
            }
            return decls;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The URI of the compiled module file that declared <paramref name="fullName"/>, or "" when unknown.</summary>
    private static string ExternalUri(Dictionary<string, string> map, string? fullName)
        => fullName != null && map.TryGetValue(fullName, out var uri) ? uri : "";

    // ── Symbol construction ──────────────────────────────────────────────────

    private SymbolInfo MakeContract(ContractDeclaration c, string uri, List<Token> tokens, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, c.Line, c.Column, c.Name);
        string genericSuffix = c.TypeParameters.Count > 0
            ? $"<{string.Join(", ", c.TypeParameters)}>"
            : "";
        var sym = new SymbolInfo
        {
            Name = c.Name,
            FullName = c.FullName,
            BaseTypeName = c.BaseTypeName,
            IsAttributeType = c.IsAttributeType,
            Category = SymbolCategory.Contract,
            Uri = uri,
            IsExternal = c.IsExternal,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Detail = (string.IsNullOrEmpty(c.FullName) || c.FullName == c.Name
                ? $"Contract {c.Name}"
                : $"Contract {c.FullName}") + genericSuffix,
            Doc = TextUtility.ExtractDocComment(source, c.Line),
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = ComputeContainerRange(tokens, nameTok),
        };
        _contracts.Add(sym);
        _all.Add(sym);

        foreach (var field in c.Fields)
            sym.Children.Add(MakeField(field, uri, tokens, sym, source));
        foreach (var ctor in c.Constructors)
            sym.Children.Add(MakeConstructor(ctor, uri, tokens, sym, source));
        foreach (var member in c.Members)
        {
            switch (member)
            {
                case FunctionDeclaration f:
                    sym.Children.Add(MakeFunction(f, uri, tokens, sym, source));
                    break;
                case StructDeclaration s:
                    sym.Children.Add(MakeStruct(s, uri, tokens, sym, source));
                    break;
                case EnumDeclaration e:
                    sym.Children.Add(MakeEnum(e, uri, tokens, sym, source));
                    break;
            }
        }
        return sym;
    }

    private SymbolInfo MakeEnum(EnumDeclaration e, string uri, List<Token> tokens, SymbolInfo? parent, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, e.Line, e.Column, e.Name);
        var sym = new SymbolInfo
        {
            Name = e.Name,
            FullName = e.FullName,
            Category = SymbolCategory.Enum,
            Uri = uri,
            IsExternal = e.IsExternal,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = $"enum {e.Name} {{ {string.Join(", ", e.Members)} }}",
            Doc = TextUtility.ExtractDocComment(source, e.Line),
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = ComputeContainerRange(tokens, nameTok),
        };
        _enums.Add(sym);
        _all.Add(sym);

        // Enum members as constant children (each folds to its index).
        foreach (var member in e.Members)
        {
            var mTok = FindNameToken(tokens, e.Line, e.Column, member);
            var idx = e.Members.IndexOf(member);
            sym.Children.Add(new SymbolInfo
            {
                Name = member,
                Category = SymbolCategory.Field,
                Uri = uri,
                Line = mTok.Line,
                Column = mTok.Column,
                Length = mTok.Length,
                Parent = sym,
                Detail = $"{e.Name}.{member} = {idx}",
                SelectionRange = TextUtility.TokenRange(mTok),
                ContainerRange = ComputeContainerRange(tokens, mTok),
            });
        }
        return sym;
    }

    private SymbolInfo MakeStruct(StructDeclaration s, string uri, List<Token> tokens, SymbolInfo? parent, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, s.Line, s.Column, s.Name);
        var detail = new StringBuilder($"struct {s.Name}");
        if (s.Fields.Count > 0)
        {
            detail.Append(" { ");
            detail.Append(string.Join(", ", s.Fields.Select(f => $"{f.Name}: {FormatType(f.Type)}")));
            detail.Append(" }");
        }
        var sym = new SymbolInfo
        {
            Name = s.Name,
            FullName = s.FullName,
            Category = SymbolCategory.Struct,
            Uri = uri,
            IsExternal = s.IsExternal,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = detail.ToString(),
            Doc = TextUtility.ExtractDocComment(source, s.Line),
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = ComputeContainerRange(tokens, nameTok),
        };
        _structs.Add(sym);
        _all.Add(sym);

        foreach (var field in s.Fields)
            sym.Children.Add(MakeField(field, uri, tokens, sym, source));
        foreach (var method in s.Methods)
            sym.Children.Add(MakeFunction(method, uri, tokens, sym, source));
        return sym;
    }

    private SymbolInfo MakeFunction(FunctionDeclaration f, string uri, List<Token> tokens, SymbolInfo? parent, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, f.Line, f.Column, f.Name);
        // Members of an external (compiled-module) contract are library code:
        // keep them out of _functions so they don't surface as top-level
        // functions in completion and bare-call resolution.
        bool external = parent?.IsExternal ?? false;
        var sym = new SymbolInfo
        {
            Name = f.Name,
            Category = SymbolCategory.Function,
            Uri = uri,
            IsExternal = external,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = FunctionSignature(f),
            Doc = TextUtility.ExtractDocComment(source, f.Line),
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = ComputeContainerRange(tokens, nameTok),
        };
        if (!external) _functions.Add(sym);
        _all.Add(sym);

        foreach (var p in f.Parameters)
        {
            var pTok = FindNameToken(tokens, p.Line, p.Column, p.Name);
            sym.Children.Add(new SymbolInfo
            {
                Name = p.Name,
                Category = SymbolCategory.Parameter,
                Uri = uri,
                Line = pTok.Line,
                Column = pTok.Column,
                Length = pTok.Length,
                Parent = sym,
                Detail = $"{p.Name}: {FormatType(p.Type)}",
                VarType = p.Type,
                SelectionRange = TextUtility.TokenRange(pTok),
                ContainerRange = TextUtility.TokenRange(pTok),
            });
        }

        if (f.Body != null)
            CollectLocals(f.Body, sym.Locals, uri, tokens, sym, source);

        return sym;
    }

    private SymbolInfo MakeConstructor(ConstructorDeclaration c, string uri, List<Token> tokens, SymbolInfo? parent, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, c.Line, c.Column, parent?.Name ?? "constructor");
        var detail = $"constructor({string.Join(", ", c.Parameters.Select(p => $"{p.Name}: {FormatType(p.Type)}"))})";
        return new SymbolInfo
        {
            Name = parent?.Name ?? "constructor",
            Category = SymbolCategory.Constructor,
            Uri = uri,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = detail,
            Doc = TextUtility.ExtractDocComment(source, c.Line),
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = ComputeContainerRange(tokens, nameTok),
        };
    }

    private SymbolInfo MakeField(StructField f, string uri, List<Token> tokens, SymbolInfo? parent, string source)
    {
        var (nameTok, isGenerated, generatedBy) = FindDeclarationToken(tokens, f.Line, f.Column, f.Name);
        return new SymbolInfo
        {
            Name = f.Name,
            Category = SymbolCategory.Field,
            Uri = uri,
            IsGenerated = isGenerated,
            GeneratedBy = generatedBy,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = $"{f.Name}: {FormatType(f.Type)}",
            Doc = TextUtility.ExtractDocComment(source, f.Line),
            VarType = f.Type,
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = TextUtility.TokenRange(nameTok),
        };
    }

    private void CollectLocals(Statement stmt, List<SymbolInfo> locals, string uri, List<Token> tokens, SymbolInfo parent, string source)
    {
        switch (stmt)
        {
            case VariableDeclaration v:
                if (!v.Name.StartsWith("__for", StringComparison.Ordinal))
                    locals.Add(MakeLocal(v, uri, tokens, parent, source));
                break;
            case BlockStatement b:
                foreach (var s in b.Statements) CollectLocals(s, locals, uri, tokens, parent, source);
                break;
            case IfStatement i:
                CollectLocals(i.ThenBranch, locals, uri, tokens, parent, source);
                if (i.ElseBranch != null) CollectLocals(i.ElseBranch, locals, uri, tokens, parent, source);
                break;
            case WhileStatement w:
                CollectLocals(w.Body, locals, uri, tokens, parent, source);
                break;
            case ForStatement f:
                if (f.Initializer != null) CollectLocals(f.Initializer, locals, uri, tokens, parent, source);
                CollectLocals(f.Body, locals, uri, tokens, parent, source);
                break;
            case SwitchStatement s:
                foreach (var c in s.Cases)
                    foreach (var st in c.Statements) CollectLocals(st, locals, uri, tokens, parent, source);
                break;
        }
    }

    private SymbolInfo MakeLocal(VariableDeclaration v, string uri, List<Token> tokens, SymbolInfo parent, string source)
    {
        var nameTok = FindNameToken(tokens, v.Line, v.Column, v.Name);
        string keyword = "var";
        var kwTok = TextUtility.FindTokenAt(tokens, v.Line, v.Column);
        if (kwTok != null && kwTok.Type == TokenType.Let) keyword = "let";
        return new SymbolInfo
        {
            Name = v.Name,
            Category = SymbolCategory.Local,
            Uri = uri,
            Line = nameTok.Line,
            Column = nameTok.Column,
            Length = nameTok.Length,
            Parent = parent,
            Detail = $"{keyword} {v.Name}{(v.Type.IsEmpty ? "" : ": " + FormatType(v.Type))}",
            Doc = TextUtility.ExtractDocComment(source, v.Line),
            VarType = v.Type.IsEmpty ? null : v.Type,
            HasExplicitTypeAnnotation = v.HasExplicitType,
            SelectionRange = TextUtility.TokenRange(nameTok),
            ContainerRange = TextUtility.TokenRange(nameTok),
        };
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string FormatType(TypeDescriptor t) => t.IsEmpty ? "" : (t.ToString() ?? "");

    public static string FunctionSignature(FunctionDeclaration f)
    {
        var sb = new StringBuilder();
        if (f.IsStatic) sb.Append("static ");
        sb.Append("fn ").Append(f.Name).Append('(');
        sb.Append(string.Join(", ", f.Parameters.Select(p => $"{p.Name}: {FormatType(p.Type)}")));
        sb.Append(')');
        if (f.ReturnType != null && !f.ReturnType.IsEmpty)
            sb.Append(" -> ").Append(f.ReturnType);
        return sb.ToString();
    }

    /// <summary>Finds the identifier token for a declaration, scanning for the closest match to the anchor.</summary>
    private static Token FindNameToken(List<Token> tokens, int anchorLine, int anchorCol, string name)
    {
        Token? best = null;
        long bestDist = long.MaxValue;
        foreach (var t in tokens)
        {
            if (t.Type != TokenType.Identifier || t.Text != name) continue;
            long dist = Math.Abs(t.Line - anchorLine) * 100_000L + Math.Abs(t.Column - anchorCol);
            if (dist < bestDist) { bestDist = dist; best = t; }
        }
        if (best != null) return best;
        return new Token(TokenType.Identifier, name, anchorLine, anchorCol, name.Length);
    }

    /// <summary>
    /// Resolves a declaration's name token, handling lines inserted by compile-time
    /// hooks: generated declarations anchor to the original attribute application
    /// (preferring a matching argument identifier on that line, e.g. ToString in
    /// &lt;Derive(ToString)&gt;, otherwise the attribute name itself).
    /// </summary>
    private (Token Tok, bool Generated, string? GeneratedBy) FindDeclarationToken(
        List<Token> tokens, int line, int column, string name)
    {
        bool generated = _generatedLines != null
            && line >= 1 && line <= _generatedLines.Count
            && _generatedLines[line - 1];
        if (!generated)
            return (FindNameToken(tokens, line, column, name), false, null);

        int originalLine = _generatedLineToOriginal != null && line >= 1 && line <= _generatedLineToOriginal.Count
            ? _generatedLineToOriginal[line - 1]
            : line;
        int originalCol = _generatedColumnToOriginal != null && line >= 1 && line <= _generatedColumnToOriginal.Count
            ? _generatedColumnToOriginal[line - 1]
            : column;
        string? generatedBy = _generatedBy != null && line >= 1 && line <= _generatedBy.Count
            ? _generatedBy[line - 1]
            : null;

        Token? onLine = null;
        long bestDist = long.MaxValue;
        foreach (var t in tokens)
        {
            if (t.Type != TokenType.Identifier || t.Text != name || t.Line != originalLine) continue;
            long dist = Math.Abs(t.Column - originalCol);
            if (dist < bestDist) { bestDist = dist; onLine = t; }
        }
        if (onLine != null)
            return (onLine, true, generatedBy);
        return (new Token(TokenType.Identifier, name, originalLine, originalCol, name.Length), true, generatedBy);
    }

    /// <summary>Ranges a container symbol from its name token to the matching closing brace.</summary>
    private static Range ComputeContainerRange(List<Token> tokens, Token nameTok)
    {
        int i = tokens.IndexOf(nameTok);
        if (i < 0) return TextUtility.TokenRange(nameTok);
        while (i < tokens.Count && tokens[i].Type != TokenType.LBrace) i++;
        if (i >= tokens.Count) return TextUtility.TokenRange(nameTok);

        int depth = 1;
        i++;
        while (i < tokens.Count && depth > 0)
        {
            if (tokens[i].Type == TokenType.LBrace) depth++;
            else if (tokens[i].Type == TokenType.RBrace) depth--;
            i++;
        }
        if (depth > 0) return TextUtility.TokenRange(nameTok); // unterminated (parse error)

        var endTok = tokens[i - 1];
        return new Range(
            new Position(nameTok.Line - 1, nameTok.Column - 1),
            new Position(endTok.Line - 1, endTok.Column - 1 + endTok.Length));
    }

    // ── Lookups ──────────────────────────────────────────────────────────────

    private SymbolInfo? FindFunction(string name)
        => _functions.FirstOrDefault(f => f.Name == name);

    private SymbolInfo? FindType(string name)
        => _contracts.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(c.FullName, name, StringComparison.OrdinalIgnoreCase))
           ?? _structs.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
                                           || string.Equals(s.FullName, name, StringComparison.OrdinalIgnoreCase))
           ?? _enums.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)
                                         || string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>All members of a type, most-derived first, including inherited
    /// base members (deduped by name so an override hides the base declaration).</summary>
    private IEnumerable<SymbolInfo> TypeMembersIncludingBase(SymbolInfo typeSym)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = typeSym;
        while (current != null)
        {
            foreach (var child in current.Children)
                if (seen.Add(child.Name))
                    yield return child;
            current = current.BaseTypeName != null ? FindType(current.BaseTypeName) : null;
        }
    }

    /// <summary>The first member (own or inherited) of a type with the given name.</summary>
    private SymbolInfo? FindMemberIncludingBase(SymbolInfo typeSym, string memberName)
        => TypeMembersIncludingBase(typeSym).FirstOrDefault(c => c.Name == memberName);

    private SymbolInfo? FindContainingFunction(Position pos)
        => _functions.FirstOrDefault(f => f.ContainerRange.Contains(pos));

    private static long PosKey(int line, int column) => line * 1_000_000L + column;
    private static long PosKey(SymbolInfo s) => PosKey(s.Line, s.Column);
    private static long PosKey(Position p) => PosKey(p.Line + 1, p.Character + 1);

    private SymbolInfo? FindLocal(Position pos, string name)
    {
        var fn = FindContainingFunction(pos);
        if (fn == null) return null;
        SymbolInfo? best = null;
        long bestPos = -1;
        foreach (var candidate in fn.Children.Concat(fn.Locals))
        {
            if (candidate.Name != name) continue;
            if (candidate.Category is not (SymbolCategory.Parameter or SymbolCategory.Local)) continue;
            long pk = PosKey(candidate);
            if (pk <= PosKey(pos) && pk > bestPos) { best = candidate; bestPos = pk; }
        }
        return best;
    }

    // ── Resolution ───────────────────────────────────────────────────────────

    public ResolvedTarget? Resolve(CompilationResult result, Position pos) { lock (_gate) return ResolveLocked(result, pos); }

    private ResolvedTarget? ResolveLocked(CompilationResult result, Position pos)
    {
        var tokens = result.MainTokens;
        var token = TextUtility.FindTokenAt(tokens, pos);
        if (token == null || token.Type != TokenType.Identifier) return null;

        int i = tokens.IndexOf(token);
        var prev = i > 0 ? tokens[i - 1] : null;
        var next = i + 1 < tokens.Count ? tokens[i + 1] : null;

        // Member access: base.field / base.method
        if (prev != null && prev.Type == TokenType.Dot)
        {
            TryGetDottedBase(tokens, i - 1, out var baseName);
            return ResolveMember(token.Text, baseName, new Position(prev.Line - 1, prev.Column - 1), result);
        }

        // Scoped access: Module::member
        if (prev != null && prev.Type == TokenType.DoubleColon)
        {
            TryGetDottedBase(tokens, i - 1, out var module);
            if (module.Length == 0) return null;
            if (result.SymbolTable.TryGetMethod(module, token.Text, out var method))
            {
                if (method is ExternalMethod ext)
                    return new ResolvedTarget { HoverText = ExternalMethodMarkdown(ext) };
                if (method is FunctionDeclaration f)
                {
                    var fn = FindFunction(f.Name);
                    if (fn != null) return new ResolvedTarget { Symbol = fn };
                }
            }
            // Inherited member on a user type: Dog::Speak resolves to Animal.Speak.
            var typeSym = FindType(module);
            var hit = typeSym != null ? FindMemberIncludingBase(typeSym, token.Text) : null;
            if (hit != null) return new ResolvedTarget { Symbol = hit };
            return null;
        }

        // Type position after 'new' or ':'
        if (prev != null && (prev.Type == TokenType.New || prev.Type == TokenType.Colon))
        {
            var typeSym = FindType(token.Text);
            if (typeSym != null) return new ResolvedTarget { Symbol = typeSym };
            return null;
        }

        // Function call
        if (next != null && next.Type == TokenType.LParen)
        {
            var fn = FindFunction(token.Text);
            if (fn != null) return new ResolvedTarget { Symbol = fn };
            return null;
        }

        // Bare identifier: local → function → type → stdlib module
        var local = FindLocal(pos, token.Text);
        if (local != null) return new ResolvedTarget { Symbol = local };

        var func = FindFunction(token.Text);
        if (func != null) return new ResolvedTarget { Symbol = func };

        var typeSym2 = FindType(token.Text);
        if (typeSym2 != null) return new ResolvedTarget { Symbol = typeSym2 };

        if (result.SymbolTable.IsBoundModule(token.Text))
            return new ResolvedTarget { HoverText = ModuleHoverText(result, token.Text, token.Text) };

        return null;
    }

    /// <summary>Markdown for a stdlib module hover, including its XML class doc.</summary>
    private string ModuleHoverText(CompilationResult result, string displayName, string modulePath)
    {
        var moduleType = result.SymbolTable.GetExternalMethods(modulePath).FirstOrDefault()?.DeclaringTypeFullName;
        var typeDoc = moduleType != null ? XmlDocs?.GetTypeDoc(moduleType) : null;
        string hover = $"**module** `{displayName}`";
        if (typeDoc?.Summary != null) hover += $"\n\n{typeDoc.Summary}";
        hover += "\n\n*(standard library)*";
        return hover;
    }

    private ResolvedTarget? ResolveMember(string memberName, string? baseName, Position basePos, CompilationResult result)
    {
        if (baseName != null)
        {
            // this.field / this.method → the containing contract or struct
            if (baseName == "this")
            {
                var fn = FindContainingFunction(basePos);
                var owner = fn?.Parent;
                while (owner != null && owner.Category is not (SymbolCategory.Contract or SymbolCategory.Struct))
                    owner = owner.Parent;
                var hit = owner != null ? FindMemberIncludingBase(owner, memberName) : null;
                return hit != null ? new ResolvedTarget { Symbol = hit } : null;
            }

            // Stdlib module: IO.Println, Math.Sqrt, String.Length, ...
            if (result.SymbolTable.TryGetMethod(baseName, memberName, out var bound))
            {
                if (bound is ExternalMethod ext)
                    return new ResolvedTarget { HoverText = ExternalMethodMarkdown(ext) };
                if (bound is FunctionDeclaration f)
                {
                    var fn = FindFunction(f.Name);
                    if (fn != null) return new ResolvedTarget { Symbol = fn };
                }
            }
            // Host field on stdlib/shadow module
            if (result.SymbolTable.TryGetField(baseName, memberName, out var extField) && extField != null)
            {
                return new ResolvedTarget { HoverText = $"**field** `{extField.ClassName}.{extField.FieldName}: {MapSystemType(extField.FieldType)}`\n\n*(host binding)*" };
            }

            // Mid-chain module name: A.B.Numbers (hover the module itself).
            string fullPath = baseName + "." + memberName;
            if (result.SymbolTable.IsBoundModule(fullPath))
                return new ResolvedTarget { HoverText = ModuleHoverText(result, memberName, fullPath) };

            // Known base type → search that struct/contract first (including
            // inherited base members)
            var local = FindLocal(basePos, baseName);
            var localTypeName = LocalTypeName(local?.VarType);
            if (localTypeName != null)
            {
                var typeSym = FindType(localTypeName);
                var hit = typeSym != null ? FindMemberIncludingBase(typeSym, memberName) : null;
                if (hit != null) return new ResolvedTarget { Symbol = hit };
                // Shadow host fallback for variable type
                if (result.SymbolTable.IsShadowedModule(localTypeName))
                {
                    var wire = result.SymbolTable.GetShadowWireName(localTypeName);
                    if (wire != null)
                    {
                        if (result.SymbolTable.TryGetMethod(wire, memberName, out var hostBound) && hostBound is ExternalMethod hext)
                            return new ResolvedTarget { HoverText = ExternalMethodMarkdown(hext) };
                        if (result.SymbolTable.TryGetField(wire, memberName, out var hfield) && hfield != null)
                            return new ResolvedTarget { HoverText = $"**field** `{hfield.ClassName}.{hfield.FieldName}: {MapSystemType(hfield.FieldType)}`\n\n*(host binding via shadow)*" };
                    }
                }
            }
        }

        // Fallback: search all struct/contract members by name
        var field = _structs.SelectMany(s => s.Children).FirstOrDefault(c => c.Category == SymbolCategory.Field && c.Name == memberName);
        if (field != null) return new ResolvedTarget { Symbol = field };
        var member = _contracts.SelectMany(c => c.Children)
            .FirstOrDefault(c => c.Category is SymbolCategory.Field or SymbolCategory.Function && c.Name == memberName);
        return member != null ? new ResolvedTarget { Symbol = member } : null;
    }

    // ── Outputs ──────────────────────────────────────────────────────────────

    public List<DocumentSymbol> DocumentSymbols(string uri) { lock (_gate) return DocumentSymbolsLocked(uri); }

    private List<DocumentSymbol> DocumentSymbolsLocked(string uri)
    {
        if (!_byUri.TryGetValue(uri, out var tops)) return new List<DocumentSymbol>();
        return tops.Select(ToDocumentSymbol).ToList();
    }

    private static DocumentSymbol ToDocumentSymbol(SymbolInfo s)
    {
        var ds = new DocumentSymbol
        {
            Name = s.Name,
            Detail = s.Detail,
            Kind = s.Category switch
            {
                SymbolCategory.Contract => SymbolKind.Class,
                SymbolCategory.Struct => SymbolKind.Struct,
                SymbolCategory.Enum => SymbolKind.Enum,
                SymbolCategory.Function => s.Parent != null ? SymbolKind.Method : SymbolKind.Function,
                SymbolCategory.Constructor => SymbolKind.Constructor,
                SymbolCategory.Field => SymbolKind.Field,
                _ => SymbolKind.Variable,
            },
            Range = s.ContainerRange,
            SelectionRange = s.SelectionRange,
        };
        if (s.Children.Count > 0)
            ds.Children = s.Children.Select(ToDocumentSymbol).ToList();
        return ds;
    }

    public static string SymbolHoverText(SymbolInfo s)
    {
        string kind = s.Category switch
        {
            SymbolCategory.Contract => "Contract",
            SymbolCategory.Struct => "struct",
            SymbolCategory.Enum => "enum",
            SymbolCategory.Function => "function",
            SymbolCategory.Constructor => "constructor",
            SymbolCategory.Field => "field",
            SymbolCategory.Parameter => "parameter",
            _ => "variable",
        };
        var detail = s.Detail ?? s.Name;
        string head = $"**{kind}** `{s.Name}`";
        if (s.Doc != null) head += $"\n\n{s.Doc}";
        if (s.IsGenerated && !string.IsNullOrEmpty(s.GeneratedBy))
            head += $"\n\n*(generated by @{s.GeneratedBy})*";
        string text = $"{head}\n\n```contract\n{detail}\n```";
        if (s.IsExternal) text += "\n\n*(external module)*";
        return text;
    }

    public static string ExternalMethodSignature(ExternalMethod m)
        => $"**method** `{ExternalSignatureText(m)}`\n\n*(standard library)*";

    /// <summary>Plain signature text: IO.Println(contents: object) -> void.</summary>
    public static string ExternalSignatureText(ExternalMethod m)
    {
        string ps = string.Join(", ", m.Parameters.Select(p => $"{p.Name}: {MapSystemType(p.Type)}"));
        string ret = MapSystemType(m.ReturnType);
        return $"{m.ClassName}.{m.MethodName}({ps}) -> {ret}";
    }

    /// <summary>Markdown for a stdlib method, including its XML doc comment when available.</summary>
    public string ExternalMethodMarkdown(ExternalMethod m)
    {
        var doc = XmlDocs?.GetMethodDoc(m);
        if (doc == null) return ExternalMethodSignature(m);

        var sb = new StringBuilder();
        sb.Append("**method** `").Append(ExternalSignatureText(m)).Append('`');
        if (doc.Summary != null) sb.Append("\n\n").Append(doc.Summary);
        if (doc.Params.Count > 0)
        {
            sb.Append("\n\n| Param | Description |\n|---|---|\n");
            foreach (var p in m.Parameters)
            {
                if (doc.Params.TryGetValue(p.Name ?? "", out var pd))
                    sb.Append("| `").Append(p.Name).Append("` | ").Append(pd).Append(" |\n");
            }
        }
        if (doc.Returns != null) sb.Append("\n**Returns:** ").Append(doc.Returns);
        sb.Append("\n\n*(standard library)*");
        return sb.ToString();
    }

    public static string MapSystemType(MetadataTypeRef t)
    {
        if (t.Is("System.String")) return "string";
        if (t.Is("System.Int32")) return "int";
        if (t.Is("System.Double")) return "double";
        if (t.Is("System.Single")) return "float";
        if (t.Is("System.Boolean")) return "bool";
        if (t.Is("System.Int64")) return "long";
        if (t.Is("System.Object")) return "object";
        if (t.Is("System.Void")) return "void";
        if (t.IsArray) return MapSystemType(t.ElementType ?? t) + "[]";
        return t.Name;
    }

    // ── Completion ───────────────────────────────────────────────────────────

    private static readonly (string Name, int Kind, string Detail)[] CompletionKeywords =
    {
        ("if", CompletionItemKind.Keyword, "if (condition) { }"),
        ("else", CompletionItemKind.Keyword, "else { }"),
        ("while", CompletionItemKind.Keyword, "while (condition) { }"),
        ("for", CompletionItemKind.Keyword, "for (init; condition; update) { }"),
        ("switch", CompletionItemKind.Keyword, "switch (value) { }"),
        ("case", CompletionItemKind.Keyword, "case value:"),
        ("return", CompletionItemKind.Keyword, "return expression;"),
        ("var", CompletionItemKind.Keyword, "var name: Type = value;"),
        ("let", CompletionItemKind.Keyword, "let name = value;"),
        ("fun", CompletionItemKind.Keyword, "fun x -> body"),
        ("new", CompletionItemKind.Keyword, "new Type"),
        ("true", CompletionItemKind.Keyword, "true"),
        ("false", CompletionItemKind.Keyword, "false"),
        ("null", CompletionItemKind.Keyword, "null"),
        ("break", CompletionItemKind.Keyword, "break;"),
        ("continue", CompletionItemKind.Keyword, "continue;"),
    };

    private static readonly string[] BuiltinTypeNames =
        { "int", "int64", "long", "string", "bool", "double", "float", "object", "void" };

    /// <summary>Completion items for a position, context-aware (member, module, type, or expression).</summary>
    public CompletionList Completions(CompilationResult result, Position pos) { lock (_gate) return CompletionsLocked(result, pos); }

    private CompletionList CompletionsLocked(CompilationResult result, Position pos)
    {
        var items = new List<CompletionItem>();
        var tokens = result.MainTokens;

        // Context token: if the cursor is inside an identifier (the word being
        // typed), use the token *before* that word; otherwise the token before
        // the cursor. This makes "IO.|" and "Module::|" resolve as member/module
        // completion even when the doc already has the full word on screen.
        var at = TextUtility.FindTokenAt(tokens, pos);
        Token? before;
        if (at != null && at.Type == TokenType.Identifier)
        {
            int ai = tokens.IndexOf(at);
            before = ai > 0 ? tokens[ai - 1] : null;
        }
        else
        {
            before = TextUtility.TokenBefore(tokens, pos);
        }

        // Import statement: `import ` / `import ObjektRT.std.` completes known
        // namespaces (installed .purr package modules and source namespaces).
        if (TryGetImportPrefix(tokens, pos, out var importPrefix))
        {
            AddImportCompletions(result, importPrefix, items);
            return DedupAndReturn(items);
        }

        if (before != null)
        {
            int bi = tokens.IndexOf(before);

            // Module members: Module::member
            if (before.Type == TokenType.DoubleColon && bi >= 1)
            {
                if (TryGetDottedBase(tokens, bi, out var module) && module.Length > 0)
                    AddModuleMembers(result, module, items);
                return DedupAndReturn(items);
            }

            // Member access: base.member
            if (before.Type == TokenType.Dot && bi >= 1)
            {
                if (TryGetDottedBase(tokens, bi, out var dottedBase) && dottedBase.Length > 0)
                    AddMembers(result, dottedBase, new Position(before.Line - 1, before.Column - 1), items);
                return DedupAndReturn(items);
            }

            // Types after 'new' or ':'
            if (before.Type == TokenType.New || before.Type == TokenType.Colon)
            {
                AddTypes(result, items);
                return DedupAndReturn(items);
            }

            // Attribute context: after '<' or '<' followed by identifier + '('
            // Scan backward from the 'before' token to find an unmatched '<'
            // that starts an attribute (not a generic type argument).
            if (IsInAttributeContext(tokens, bi))
            {
                AddAttributeTypes(result, items);
                return DedupAndReturn(items);
            }
        }

        // The word being typed may itself be a known type or module — the user
        // has typed `Raylib` and wants to call one of its members. Offer that
        // type's members (including inherited) instead of the keyword soup.
        Token? typedWord = at != null && at.Type == TokenType.Identifier ? at
            : (before != null && before.Type == TokenType.Identifier ? before : null);
        if (typedWord != null)
        {
            int wi = tokens.IndexOf(typedWord);
            if (TryGetDottedPathEndingAt(tokens, wi, out var typedPath) && typedPath.Length > 0)
            {
                var typedType = FindType(typedPath);
                if (typedType != null)
                {
                    foreach (var child in TypeMembersIncludingBase(typedType))
                        items.Add(SymbolCompletion(child));
                    return DedupAndReturn(items);
                }
                if (result.SymbolTable.IsBoundModule(typedPath))
                {
                    foreach (var m in result.SymbolTable.GetExternalMethods(typedPath))
                        items.Add(ExternalCompletion(m));
                    return DedupAndReturn(items);
                }
            }
        }

        // Expression / statement context: keywords + functions + locals + types + modules
        foreach (var kw in CompletionKeywords)
        {
            items.Add(new CompletionItem
            {
                Label = kw.Name,
                Kind = kw.Kind,
                Detail = kw.Detail,
                SortText = "0" + kw.Name,
            });
        }

        foreach (var fn in _functions)
        {
            items.Add(new CompletionItem
            {
                Label = fn.Name,
                Kind = CompletionItemKind.Function,
                Detail = fn.Detail,
                SortText = "3" + fn.Name,
            });
        }

        var fnSym = FindContainingFunction(pos);
        if (fnSym != null)
        {
            foreach (var c in fnSym.Children.Concat(fnSym.Locals))
            {
                if (c.Category is not (SymbolCategory.Parameter or SymbolCategory.Local)) continue;
                items.Add(new CompletionItem
                {
                    Label = c.Name,
                    Kind = CompletionItemKind.Variable,
                    Detail = c.Detail,
                    SortText = "2" + c.Name,
                });
            }
        }

        AddTypes(result, items, sortPrefix: "1");
        // Bound modules: collapse every __builtin.* registration into the
        // single reserved root (the tree lives under it, so only `__builtin`
        // is offered here), and surface single-segment names only — those
        // come from namespace imports (com.lib → Foo) and are directly
        // addressable. Deeper segments would be a flat duplicate of the
        // dotted tree the user walks from `__builtin.`/imported prefixes.
        var modules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in result.SymbolTable.GetBoundClasses())
        {
            if (_contracts.Any(c => c.Name == module)
                || _structs.Any(s => s.Name == module)
                || _enums.Any(e => e.Name == module)) continue;
            if (module.StartsWith("__builtin", StringComparison.Ordinal))
                modules.Add("__builtin");
            else if (!module.Contains('.'))
                modules.Add(module);
        }
        foreach (var module in modules)
        {
            items.Add(new CompletionItem
            {
                Label = module,
                Kind = CompletionItemKind.Module,
                Detail = "module",
                SortText = "1" + module,
            });
        }

        // Installed package / imported namespaces: offer their root segments in
        // expression/type context so Ctrl+Space surfaces package content even
        // before a namespace is imported.
        foreach (var ns in KnownNamespaceRoots())
        {
            if (modules.Contains(ns)) continue;
            items.Add(new CompletionItem
            {
                Label = ns,
                Kind = CompletionItemKind.Module,
                Detail = "namespace",
                SortText = "1" + ns,
            });
        }

        return DedupAndReturn(items);
    }

    /// <summary>Type name behind a local/parameter/field type descriptor, for
    /// member lookup. Generic instances resolve through their unbound name.</summary>
    private static string? LocalTypeName(TypeDescriptor? type)
        => type switch
        {
            TypeDescriptor.Named n when !n.IsEmpty => n.Name,
            TypeDescriptor.GenericInstance g when !string.IsNullOrEmpty(g.Name) => g.Name,
            _ => null
        };

    /// <summary>All namespaces known from installed compiled packages plus the
    /// namespaces declared by indexed types.</summary>
    private HashSet<string> KnownNamespaces()
    {
        var namespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ns in ImportResolver.GetCompiledNamespaces().Keys)
            if (!string.IsNullOrWhiteSpace(ns)) namespaces.Add(ns);
        void AddFromFullName(string? fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return;
            int dot = fullName.LastIndexOf('.');
            if (dot > 0) namespaces.Add(fullName[..dot]);
        }
        foreach (var c in _contracts) AddFromFullName(c.FullName);
        foreach (var s in _structs) AddFromFullName(s.FullName);
        foreach (var e in _enums) AddFromFullName(e.FullName);
        return namespaces;
    }

    private List<string> KnownNamespaceRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ns in KnownNamespaces())
        {
            int dot = ns.IndexOf('.');
            roots.Add(dot > 0 ? ns[..dot] : ns);
        }
        if (ImportResolver.GetCompiledNamespaces().Count > 0) roots.Add("__builtin");
        var list = new List<string>(roots);
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>True when the cursor sits in an import statement; returns the
    /// dotted prefix already typed before the segment being completed (without
    /// a trailing dot).</summary>
    private static bool TryGetImportPrefix(List<Token> tokens, Position pos, out string prefix)
    {
        prefix = "";
        int line = pos.Line + 1;
        int maxCol = pos.Character + 1;
        var lineTokens = new List<Token>();
        foreach (var t in tokens)
        {
            if (t.Line > line) break;
            if (t.Line == line && t.Column <= maxCol) lineTokens.Add(t);
        }
        int importIdx = lineTokens.FindIndex(t => t.Type == TokenType.Import);
        if (importIdx < 0) return false;

        var parts = new List<string>();
        bool lastWasDot = false;
        for (int i = importIdx + 1; i < lineTokens.Count; i++)
        {
            var t = lineTokens[i];
            if (t.Type == TokenType.Semicolon) return false;
            if (t.Type == TokenType.StringLiteral) return false;
            if (t.Type == TokenType.Identifier)
            {
                parts.Add(t.Text);
                lastWasDot = false;
            }
            else if (t.Type == TokenType.Dot)
            {
                lastWasDot = true;
            }
        }
        // The trailing identifier is the segment currently being typed; the
        // completion list is the children of its parent path.
        if (parts.Count > 0 && !lastWasDot) parts.RemoveAt(parts.Count - 1);
        prefix = string.Join(".", parts);
        return true;
    }

    private void AddImportCompletions(CompilationResult result, string prefix, List<CompletionItem> items)
    {
        var namespaces = KnownNamespaces();
        if (ImportResolver.GetCompiledNamespaces().Count > 0 || namespaces.Count > 0)
        {
            namespaces.Add("__builtin");
            namespaces.Add("__builtin.std");
        }
        var prefixSegs = string.IsNullOrEmpty(prefix)
            ? Array.Empty<string>()
            : prefix.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ns in namespaces)
        {
            var segs = ns.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length <= prefixSegs.Length) continue;
            bool match = true;
            for (int i = 0; i < prefixSegs.Length; i++)
            {
                if (!string.Equals(segs[i], prefixSegs[i], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) next.Add(segs[prefixSegs.Length]);
        }
        foreach (var seg in next.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(new CompletionItem
            {
                Label = seg,
                Kind = CompletionItemKind.Module,
                Detail = "namespace",
                SortText = "0" + seg,
            });
        }
    }

    private static CompletionList DedupAndReturn(List<CompletionItem> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (!seen.Add(items[i].Label))
                items.RemoveAt(i);
        }
        return new CompletionList { Items = items };
    }

    private void AddTypes(CompilationResult result, List<CompletionItem> items, string sortPrefix = "1")
    {
        foreach (var t in BuiltinTypeNames)
        {
            items.Add(new CompletionItem
            {
                Label = t,
                Kind = CompletionItemKind.Class,
                Detail = "type",
                SortText = sortPrefix + t,
            });
        }
        foreach (var c in _contracts)
        {
            items.Add(new CompletionItem
            {
                Label = c.Name,
                Kind = CompletionItemKind.Class,
                Detail = c.Detail,
                SortText = sortPrefix + c.Name,
            });
        }
        foreach (var s in _structs)
        {
            items.Add(new CompletionItem
            {
                Label = s.Name,
                Kind = CompletionItemKind.Struct,
                Detail = s.Detail,
                SortText = sortPrefix + s.Name,
            });
        }
        foreach (var e in _enums)
        {
            items.Add(new CompletionItem
            {
                Label = e.Name,
                Kind = CompletionItemKind.Enum,
                Detail = e.Detail,
                SortText = sortPrefix + e.Name,
            });
            foreach (var child in e.Children)
            {
                items.Add(new CompletionItem
                {
                    Label = child.Name,
                    Kind = CompletionItemKind.EnumMember,
                    Detail = child.Detail,
                    SortText = sortPrefix + e.Name + "." + child.Name,
                });
            }
        }
    }

    /// <summary>
    /// Checks whether the cursor is inside an attribute context: between an
    /// unmatched '&lt;' and the next '&gt;' or '(' that is part of an attribute
    /// application, not a generic type argument or comparison.
    /// </summary>
    private bool IsInAttributeContext(List<Token> tokens, int beforeIndex)
    {
        // Walk backward from beforeIndex looking for '<' that starts an attribute.
        // An attribute '<' is one that is NOT preceded by a value-like token
        // (Identifier, ')', ']', etc.) — distinguishing it from generic args
        // like List<int> or comparisons like a < b.
        for (int i = beforeIndex; i >= 0; i--)
        {
            var t = tokens[i];
            if (t.Type == TokenType.Less)
            {
                // Check if this '<' follows a value-like token (comparison/generic)
                if (i > 0)
                {
                    var prev = tokens[i - 1].Type;
                    if (prev == TokenType.Identifier || prev == TokenType.RParen ||
                        prev == TokenType.RBracket || prev == TokenType.True ||
                        prev == TokenType.False || prev == TokenType.IntLiteral ||
                        prev == TokenType.FloatLiteral || prev == TokenType.StringLiteral)
                        return false; // comparison or generic, not attribute
                }
                return true;
            }
            // If we hit '>' or a statement boundary first, we're not in an attribute
            if (t.Type == TokenType.Greater || t.Type == TokenType.Semicolon ||
                t.Type == TokenType.LBrace || t.Type == TokenType.RBrace)
                return false;
        }
        return false;
    }

    /// <summary>
    /// Adds completions for all attribute types: contracts that inherit from
    /// <c>Attribute</c>, plus the built-in CLRImport/NativeBinding/DllImport.
    /// </summary>
    private void AddAttributeTypes(CompilationResult result, List<CompletionItem> items)
    {
        // Built-in attributes
        var builtins = new[] { "ClrImport", "NativeBinding", "DllImport", "ShadowBinding", "AssemblyRef", "AttributeUsage", "CompileTime" };
        foreach (var name in builtins)
        {
            items.Add(new CompletionItem
            {
                Label = name,
                Kind = CompletionItemKind.Class,
                Detail = "built-in attribute",
                SortText = "0" + name,
            });
        }

        // User-defined attribute types, including imported source and compiled
        // modules (the analyzer marks IsAttributeType through @Attribute and
        // inheritance chains; BaseTypeName is null on compiled attribute types).
        foreach (var c in _contracts)
        {
            if (!c.IsAttributeType && !string.Equals(c.BaseTypeName, "Attribute", StringComparison.OrdinalIgnoreCase))
                continue;
            items.Add(new CompletionItem
            {
                Label = c.Name,
                Kind = CompletionItemKind.Class,
                Detail = c.Detail,
                SortText = "1" + c.Name,
            });
        }
    }

    private void AddModuleMembers(CompilationResult result, string module, List<CompletionItem> items)
    {
        if (result.SymbolTable.IsBoundModule(module))
        {
            foreach (var m in result.SymbolTable.GetExternalMethods(module))
                items.Add(ExternalCompletion(m));
            foreach (var f in result.SymbolTable.GetExternalFields(module))
                items.Add(new CompletionItem { Label = f.FieldName, Kind = CompletionItemKind.Field, Detail = $"{f.FieldName}: {SymbolIndex.MapSystemType(f.FieldType)}", SortText = "4" + f.FieldName });
            // Shadow IL members union for Module::
            if (result.SymbolTable.IsShadowedModule(module))
            {
                var typeSym = FindType(module);
                if (typeSym != null)
                {
                    var seen = new HashSet<string>(items.Select(i => i.Label));
                    foreach (var child in TypeMembersIncludingBase(typeSym))
                        if (seen.Add(child.Name)) items.Add(SymbolCompletion(child));
                }
            }
            return;
        }
        var typeSym2 = FindType(module);
        if (typeSym2 == null) return;
        foreach (var child in TypeMembersIncludingBase(typeSym2))
            items.Add(SymbolCompletion(child));
        if (result.SymbolTable.IsShadowedModule(module))
        {
            var wire = result.SymbolTable.GetShadowWireName(module);
            if (wire != null)
            {
                var seen = new HashSet<string>(items.Select(i => i.Label));
                foreach (var m in result.SymbolTable.GetExternalMethods(wire))
                    if (seen.Add(m.MethodName)) items.Add(ExternalCompletion(m));
                foreach (var f in result.SymbolTable.GetExternalFields(wire))
                    if (seen.Add(f.FieldName)) items.Add(new CompletionItem { Label = f.FieldName, Kind = CompletionItemKind.Field, Detail = $"{f.FieldName}: {SymbolIndex.MapSystemType(f.FieldType)}", SortText = "4" + f.FieldName });
            }
        }
    }

    private void AddMembers(CompilationResult result, string baseName, Position basePos, List<CompletionItem> items)
    {
        if (baseName == "this")
        {
            var fn = FindContainingFunction(basePos);
            var owner = fn?.Parent;
            while (owner != null && owner.Category is not (SymbolCategory.Contract or SymbolCategory.Struct))
                owner = owner.Parent;
            if (owner != null)
            {
                foreach (var child in TypeMembersIncludingBase(owner)) items.Add(SymbolCompletion(child));
                // Shadow host members for 'this' if owner is shadowed
                if (owner.Name != null && result.SymbolTable.IsShadowedModule(owner.Name))
                {
                    var wire = result.SymbolTable.GetShadowWireName(owner.Name);
                    if (wire != null)
                    {
                        var seen = new HashSet<string>(items.Select(i => i.Label));
                        foreach (var m in result.SymbolTable.GetExternalMethods(wire))
                            if (seen.Add(m.MethodName)) items.Add(ExternalCompletion(m));
                        foreach (var f in result.SymbolTable.GetExternalFields(wire))
                            if (seen.Add(f.FieldName)) items.Add(new CompletionItem { Label = f.FieldName, Kind = CompletionItemKind.Field, Detail = $"{f.FieldName}: {SymbolIndex.MapSystemType(f.FieldType)}", SortText = "4" + f.FieldName });
                    }
                }
            }
            return;
        }

        bool isShadow = result.SymbolTable.IsShadowedModule(baseName);
        string? shadowWire = isShadow ? result.SymbolTable.GetShadowWireName(baseName) : null;

        if (result.SymbolTable.IsBoundModule(baseName) || (isShadow && shadowWire != null && result.SymbolTable.IsBoundModule(shadowWire)))
        {
            var hostName = isShadow && shadowWire != null ? shadowWire : baseName;
            foreach (var m in result.SymbolTable.GetExternalMethods(hostName))
                items.Add(ExternalCompletion(m));
            foreach (var f in result.SymbolTable.GetExternalFields(hostName))
                items.Add(new CompletionItem { Label = f.FieldName, Kind = CompletionItemKind.Field, Detail = $"{f.FieldName}: {SymbolIndex.MapSystemType(f.FieldType)}", SortText = "4" + f.FieldName });
            // If shadowed, also add IL members not already present
            if (isShadow)
            {
                var typeSym = FindType(baseName);
                if (typeSym != null)
                {
                    var seen = new HashSet<string>(items.Select(i => i.Label));
                    foreach (var child in TypeMembersIncludingBase(typeSym))
                        if (seen.Add(child.Name)) items.Add(SymbolCompletion(child));
                }
            }
            return;
        }

        // User-defined type (contract/struct/enum): offer its members — e.g.
        // `Util.` → [total, Bump, Total], `Status.` → [Idle, Busy, Done].
        // Inherited base members are included (Dog. → Bark + Animal's members).
        var typeMemberSym = FindType(baseName);
        // Fallback: if the full name doesn't match, try the short name (last segment)
        // This handles cases where the type is indexed by short name only (e.g., "Log" instead of "V12.Log")
        if (typeMemberSym == null)
        {
            int lastDot = baseName.LastIndexOf('.');
            string shortName = lastDot > 0 ? baseName[(lastDot + 1)..] : baseName;
            typeMemberSym = _contracts.FirstOrDefault(c => string.Equals(c.Name, shortName, StringComparison.OrdinalIgnoreCase))
                          ?? _structs.FirstOrDefault(s => string.Equals(s.Name, shortName, StringComparison.OrdinalIgnoreCase))
                          ?? _enums.FirstOrDefault(e => string.Equals(e.Name, shortName, StringComparison.OrdinalIgnoreCase));
        }
        if (typeMemberSym != null)
        {
            foreach (var child in TypeMembersIncludingBase(typeMemberSym)) items.Add(SymbolCompletion(child));
            // Shadow union: add host members dedup
            if (isShadow && shadowWire != null)
            {
                var seen = new HashSet<string>(items.Select(i => i.Label));
                foreach (var m in result.SymbolTable.GetExternalMethods(shadowWire))
                    if (seen.Add(m.MethodName)) items.Add(ExternalCompletion(m));
                foreach (var f in result.SymbolTable.GetExternalFields(shadowWire))
                    if (seen.Add(f.FieldName)) items.Add(new CompletionItem { Label = f.FieldName, Kind = CompletionItemKind.Field, Detail = $"{f.FieldName}: {SymbolIndex.MapSystemType(f.FieldType)}", SortText = "4" + f.FieldName });
            }
            return;
        }

        // Namespace-prefix completion: __builtin. → std, ObjektRT;
        // __builtin.std. → IO, Math, ...; ObjektRT. → std, Core;
        // ObjektRT.std. → Generics, Memory, Security, Hash, Vector2, ...
        // Walking both the bound __builtin registrations and declarations from
        // compiled-package modules (their wire names carry real namespaces).
        var fullNames = result.SymbolTable.GetBoundClasses()
            .Concat(_contracts.Select(c => c.FullName))
            .Concat(_structs.Select(s => s.FullName))
            .Concat(_enums.Select(e => e.FullName))
            .Concat(ImportResolver.GetCompiledNamespaces().Keys)
            .Where(n => n != null)
            .Select(n => n!)
            .ToList();
        var nextSegments = new List<string>();
        foreach (var full in fullNames)
        {
            var seg = NextNamespaceSegment(full, baseName);
            if (seg != null && !nextSegments.Contains(seg, StringComparer.OrdinalIgnoreCase))
                nextSegments.Add(seg);
        }
        nextSegments.Sort(StringComparer.OrdinalIgnoreCase);
        if (nextSegments.Count > 0)
        {
            // A dotted prefix is a namespace when something lives under it;
            // otherwise it names the type itself (contract/struct/enum), so
            // label kinds follow.
            var prefixSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var full in fullNames)
            {
                var dots = full.IndexOf('.');
                while (dots > 0)
                {
                    prefixSet.Add(full.Substring(0, dots));
                    var next = full.IndexOf('.', dots + 1);
                    if (next < 0) break;
                    dots = next;
                }
            }
            foreach (var seg in nextSegments)
            {
                var leaf = baseName + "." + seg;
                var leafSym = _contracts.FirstOrDefault(c => string.Equals(c.FullName, leaf, StringComparison.OrdinalIgnoreCase));
                leafSym ??= _structs.FirstOrDefault(s => string.Equals(s.FullName, leaf, StringComparison.OrdinalIgnoreCase));
                leafSym ??= _enums.FirstOrDefault(e => string.Equals(e.FullName, leaf, StringComparison.OrdinalIgnoreCase));
                if (leafSym != null && !prefixSet.Contains(leaf))
                {
                    int kind = leafSym.Category switch
                    {
                        SymbolCategory.Struct => CompletionItemKind.Struct,
                        SymbolCategory.Enum => CompletionItemKind.Enum,
                        _ => CompletionItemKind.Class,
                    };
                    items.Add(new CompletionItem
                    {
                        Label = seg,
                        Kind = kind,
                        Detail = leafSym.FullName,
                        SortText = "4" + seg,
                    });
                }
                else
                {
                    items.Add(new CompletionItem
                    {
                        Label = seg,
                        Kind = CompletionItemKind.Module,
                        Detail = "namespace",
                        SortText = "4" + seg,
                    });
                }
            }
            return;
        }

        // Local variable (or parameter) of a known type: d. → Dog's members +
        // inherited; xs. on a generic instance (List<int>) → the generic
        // contract's members.
        var local = FindLocal(basePos, baseName);
        var localTypeName = LocalTypeName(local?.VarType);
        if (localTypeName != null)
        {
            var typeSym = FindType(localTypeName);
            if (typeSym != null)
            {
                foreach (var child in TypeMembersIncludingBase(typeSym)) items.Add(SymbolCompletion(child));
                return;
            }
        }

        // Nothing resolved — an unknown base like `foo.` shouldn't dump every
        // contract's members, so offer nothing.
    }

    /// <summary>
    /// Walks back from a Dot/DoubleColon token index collecting the dotted
    /// identifier path: A.B.C. → "A.B.C". Returns false when the spine is not
    /// pure identifiers and dots.
    /// </summary>
    private static bool TryGetDottedBase(IReadOnlyList<Token> tokens, int dotIndex, out string path)
    {
        path = "";
        if (dotIndex < 1 || tokens[dotIndex - 1].Type != TokenType.Identifier) return false;
        var segments = new Stack<string>();
        segments.Push(tokens[dotIndex - 1].Text);
        int i = dotIndex - 2;
        while (i >= 1 && tokens[i].Type == TokenType.Dot && tokens[i - 1].Type == TokenType.Identifier)
        {
            segments.Push(tokens[i - 1].Text);
            i -= 2;
        }
        path = string.Join(".", segments);
        return true;
    }

    /// <summary>Walks back from an identifier token collecting the dotted path
    /// ending at it: A.B.C → "A.B.C". Returns false when the spine is not pure
    /// identifiers and dots.</summary>
    private static bool TryGetDottedPathEndingAt(IReadOnlyList<Token> tokens, int idIndex, out string path)
    {
        path = "";
        if (idIndex < 0 || idIndex >= tokens.Count || tokens[idIndex].Type != TokenType.Identifier) return false;
        var segments = new Stack<string>();
        segments.Push(tokens[idIndex].Text);
        int i = idIndex - 1;
        while (i >= 1 && tokens[i].Type == TokenType.Dot && tokens[i - 1].Type == TokenType.Identifier)
        {
            segments.Push(tokens[i - 1].Text);
            i -= 2;
        }
        path = string.Join(".", segments);
        return true;
    }

    /// <summary>The verbatim next dotted segment of <paramref name="full"/>
    /// after the <paramref name="baseName"/> segments (compared
    /// case-insensitively, matching the namespace resolver — so namespace
    /// fields like <c>ObjektRT.Std</c> still complete under <c>ObjektRT.std.</c>),
    /// or null when the full name is not under that base.</summary>
    private static string? NextNamespaceSegment(string full, string baseName)
    {
        var baseSegs = baseName.Split('.');
        var fullSegs = full.Split('.');
        for (int i = 0; i < baseSegs.Length; i++)
        {
            if (i >= fullSegs.Length) return null;
            if (!string.Equals(baseSegs[i], fullSegs[i], StringComparison.OrdinalIgnoreCase)) return null;
        }
        return fullSegs.Length > baseSegs.Length ? fullSegs[baseSegs.Length] : null;
    }

    private static CompletionItem SymbolCompletion(SymbolInfo s)
    {
        int kind = s.Category switch
        {
            SymbolCategory.Function => CompletionItemKind.Function,
            SymbolCategory.Constructor => CompletionItemKind.Constructor,
            SymbolCategory.Field => CompletionItemKind.Field,
            SymbolCategory.Parameter or SymbolCategory.Local => CompletionItemKind.Variable,
            SymbolCategory.Struct => CompletionItemKind.Struct,
            SymbolCategory.Enum => CompletionItemKind.Enum,
            _ => CompletionItemKind.Class,
        };
        return new CompletionItem
        {
            Label = s.Name,
            Kind = kind,
            Detail = s.Detail,
            Documentation = s.Doc != null ? new MarkupContent { Value = s.Doc } : null,
            SortText = "4" + s.Name,
        };
    }

    private CompletionItem ExternalCompletion(ExternalMethod m)
    {
        var doc = XmlDocs?.GetMethodDoc(m);
        return new CompletionItem
        {
            Label = m.MethodName,
            Kind = CompletionItemKind.Method,
            Detail = ExternalSignatureText(m),
            Documentation = new MarkupContent
            {
                Value = doc?.Summary ?? "*(standard library)*",
            },
            SortText = "4" + m.MethodName,
        };
    }

    // ── Signature help ───────────────────────────────────────────────────────

    /// <summary>Finds the enclosing call at the cursor and builds its signature + active parameter.</summary>
    public SignatureHelp? SignatureHelp(CompilationResult result, Position pos) { lock (_gate) return SignatureHelpLocked(result, pos); }

    private SignatureHelp? SignatureHelpLocked(CompilationResult result, Position pos)
    {
        var tokens = result.MainTokens;

        // Innermost open paren at/before the cursor.
        var stack = new Stack<int>();
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!TextUtility.IsAtOrBeforeStart(t, pos)) break;
            if (t.Type == TokenType.LParen) stack.Push(i);
            else if (t.Type == TokenType.RParen && stack.Count > 0) stack.Pop();
        }
        if (stack.Count == 0) return null;
        int openIdx = stack.Peek();

        // Call name: name( or Module::name( or base.name(
        int nameIdx = openIdx - 1;
        if (nameIdx < 0 || tokens[nameIdx].Type != TokenType.Identifier) return null;
        string fnName = tokens[nameIdx].Text;
        string? module = null;
        if (nameIdx >= 2 && tokens[nameIdx - 1].Type is TokenType.Dot or TokenType.DoubleColon
            && tokens[nameIdx - 2].Type == TokenType.Identifier)
        {
            module = tokens[nameIdx - 2].Text;
        }

        // Active parameter = commas at depth 0 between the open paren and the cursor.
        int active = 0;
        int depth = 0;
        for (int i = openIdx + 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!TextUtility.IsAtOrBeforeStart(t, pos)) break;
            if (t.Type == TokenType.LParen) depth++;
            else if (t.Type == TokenType.RParen) { if (depth > 0) depth--; else break; }
            else if (t.Type == TokenType.Comma && depth == 0) active++;
        }

        SignatureInformation? sig = null;
        if (module != null)
        {
            if (result.SymbolTable.TryGetMethod(module, fnName, out var m))
            {
                sig = m switch
                {
                    ExternalMethod ext => SignatureFromExternal(ext),
                    FunctionDeclaration f => SignatureFromFunction(f),
                    _ => null,
                };
            }
            else
            {
                var typeSym = FindType(module);
                var child = typeSym?.Children.FirstOrDefault(c => c.Name == fnName && c.Category == SymbolCategory.Function);
                if (child != null) sig = SignatureFromSymbol(child);
            }
        }
        else
        {
            var fn = FindFunction(fnName);
            if (fn != null) sig = SignatureFromSymbol(fn);
        }

        if (sig == null) return null;
        var help = new SignatureHelp { Signatures = { sig }, ActiveSignature = 0 };
        help.ActiveParameter = sig.Parameters.Count > 0 ? Math.Clamp(active, 0, sig.Parameters.Count - 1) : 0;
        return help;
    }

    private static SignatureInformation SignatureFromSymbol(SymbolInfo s)
    {
        var sig = new SignatureInformation { Label = s.Detail ?? s.Name, Documentation = s.Doc };
        foreach (var p in s.Children.Where(c => c.Category == SymbolCategory.Parameter))
            sig.Parameters.Add(new ParameterInformation { Label = p.Detail ?? p.Name });
        return sig;
    }

    private static SignatureInformation SignatureFromFunction(FunctionDeclaration f)
    {
        var sig = new SignatureInformation { Label = FunctionSignature(f) };
        foreach (var p in f.Parameters)
            sig.Parameters.Add(new ParameterInformation { Label = $"{p.Name}: {FormatType(p.Type)}" });
        return sig;
    }

    private SignatureInformation SignatureFromExternal(ExternalMethod m)
    {
        var doc = XmlDocs?.GetMethodDoc(m);
        var sig = new SignatureInformation
        {
            Label = ExternalSignatureText(m),
            Documentation = doc?.Summary,
        };
        foreach (var p in m.Parameters)
        {
            sig.Parameters.Add(new ParameterInformation
            {
                Label = $"{p.Name}: {MapSystemType(p.Type)}",
                Documentation = doc?.Params.GetValueOrDefault(p.Name ?? ""),
            });
        }
        return sig;
    }

    // ── Highlight / references ───────────────────────────────────────────────

    /// <summary>Highlights the declaration (write) and same-name usages (read) in the main file.</summary>
    public List<DocumentHighlight> DocumentHighlights(CompilationResult result, Position pos) { lock (_gate) return DocumentHighlightsLocked(result, pos); }

    private List<DocumentHighlight> DocumentHighlightsLocked(CompilationResult result, Position pos)
    {
        var tokens = result.MainTokens;
        var token = TextUtility.FindTokenAt(tokens, pos);
        if (token == null || token.Type != TokenType.Identifier) return new List<DocumentHighlight>();

        var highlights = new List<DocumentHighlight>();
        var target = Resolve(result, pos);
        var sym = target?.Symbol;
        string name = sym?.Name ?? token.Text;

        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Type != TokenType.Identifier || t.Text != name) continue;
            bool isDecl = sym != null && t.Line == sym.Line && t.Column == sym.Column;
            highlights.Add(new DocumentHighlight
            {
                Range = TextUtility.TokenRange(t),
                Kind = isDecl ? DocumentHighlightKind.Write : DocumentHighlightKind.Read,
            });
        }
        return highlights;
    }

    /// <summary>Finds all references to a symbol across every file of the compilation.</summary>
    public List<Location> References(CompilationResult result, Position pos, bool includeDeclaration) { lock (_gate) return ReferencesLocked(result, pos, includeDeclaration); }

    private List<Location> ReferencesLocked(CompilationResult result, Position pos, bool includeDeclaration)
    {
        var target = Resolve(result, pos);
        if (target?.Symbol == null) return new List<Location>();
        var sym = target.Symbol;

        var locs = new List<Location>();
        string? mainNorm = result.MainFile != null ? TextUtility.NormalizePath(result.MainFile.Path) : null;

        foreach (var file in result.Files.Values)
        {
            string uri = mainNorm != null && TextUtility.NormalizePath(file.Path) == mainNorm
                ? result.MainUri
                : TextUtility.PathToUri(file.Path);
            foreach (var t in file.Tokens)
            {
                if (t.Type != TokenType.Identifier || t.Text != sym.Name) continue;
                bool isDecl = t.Line == sym.Line && t.Column == sym.Column
                              && uri == sym.Uri;
                if (isDecl && !includeDeclaration) continue;
                locs.Add(new Location { Uri = uri, Range = TextUtility.TokenRange(t) });
            }
        }
        return locs;
    }

    // ── Semantic token support ───────────────────────────────────────────────

    /// <summary>Category of the declaration whose name token starts at the given 1-based position, if any.</summary>
    public Dictionary<(int Line, int Col), SymbolCategory> DeclarationCategories(string uri) { lock (_gate) return DeclarationCategoriesLocked(uri); }

    private Dictionary<(int Line, int Col), SymbolCategory> DeclarationCategoriesLocked(string uri)
    {
        var map = new Dictionary<(int, int), SymbolCategory>();
        if (_byUri.TryGetValue(uri, out var tops))
            foreach (var t in tops) CollectDecls(t, map);
        return map;
    }

    private static void CollectDecls(SymbolInfo s, Dictionary<(int, int), SymbolCategory> map)
    {
        map[(s.Line, s.Column)] = s.Category;
        foreach (var c in s.Children) CollectDecls(c, map);
        foreach (var l in s.Locals) CollectDecls(l, map);
    }

    /// <summary>User-defined type category by name (Contract/Struct/Enum), or null when not a user type.</summary>
    public SymbolCategory? TypeCategory(string name) { lock (_gate) return TypeCategoryLocked(name); }

    private SymbolCategory? TypeCategoryLocked(string name)
    {
        if (_contracts.Any(c => c.Name == name)) return SymbolCategory.Contract;
        if (_structs.Any(s => s.Name == name)) return SymbolCategory.Struct;
        if (_enums.Any(e => e.Name == name)) return SymbolCategory.Enum;
        return null;
    }

    // ── Workspace symbols ─────────────────────────────────────────────────

    /// <summary>Searches all indexed symbols by name substring (case-insensitive).</summary>
    public List<SymbolInformation> WorkspaceSymbols(string query, string? stdlibModuleFilter = null) { lock (_gate) return WorkspaceSymbolsLocked(query, stdlibModuleFilter); }

    private List<SymbolInformation> WorkspaceSymbolsLocked(string query, string? stdlibModuleFilter = null)
    {
        var results = new List<SymbolInformation>();
        foreach (var s in _all)
        {
            // External (compiled-module) declarations have no navigable source
            // position — offering them in workspace symbol search would just
            // open a binary file.
            if (s.IsExternal) continue;
            if (query.Length > 0
                && !s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(s.FullName != null && s.FullName.Contains(query, StringComparison.OrdinalIgnoreCase)))
                continue;

            results.Add(new SymbolInformation
            {
                Name = s.Name,
                Kind = s.Category switch
                {
                    SymbolCategory.Contract => SymbolKind.Class,
                    SymbolCategory.Struct => SymbolKind.Struct,
                    SymbolCategory.Enum => SymbolKind.Enum,
                    SymbolCategory.Function => s.Parent != null ? SymbolKind.Method : SymbolKind.Function,
                    SymbolCategory.Constructor => SymbolKind.Constructor,
                    SymbolCategory.Field => SymbolKind.Field,
                    SymbolCategory.Parameter => SymbolKind.Variable,
                    _ => SymbolKind.Variable,
                },
                Location = new Location { Uri = s.Uri, Range = s.SelectionRange },
                ContainerName = s.Parent?.Name,
            });
        }
        return results;
    }

    // ── Inlay hints ─────────────────────────────────────────────────────

    /// <summary>
    /// Returns inlay hints for local declarations whose types were inferred by
    /// the analyzer and that have no explicit <c>: T</c> annotation in source.
    /// </summary>
    public List<InlayHint> InlayHints(string uri, Range range) { lock (_gate) return InlayHintsLocked(uri, range); }

    private List<InlayHint> InlayHintsLocked(string uri, Range range)
    {
        var hints = new List<InlayHint>();
        if (!_byUri.TryGetValue(uri, out var tops)) return hints;

        foreach (var top in tops)
            CollectInlayHints(top, range, hints);
        return hints;
    }

    private void CollectInlayHints(SymbolInfo sym, Range range, List<InlayHint> hints)
    {
        if (sym.VarType != null && !sym.VarType.IsEmpty
            && !sym.HasExplicitTypeAnnotation
            && sym.Category == SymbolCategory.Local)
        {
            if (range.Contains(sym.SelectionRange.Start))
            {
                hints.Add(new InlayHint
                {
                    Position = new Position(sym.Line - 1, sym.Column - 1 + sym.Length),
                    Label = $": {sym.VarType}",
                    Kind = InlayHintKind.Type,
                });
            }
        }
        foreach (var child in sym.Children)
            CollectInlayHints(child, range, hints);
        foreach (var local in sym.Locals)
            CollectInlayHints(local, range, hints);
    }
}
