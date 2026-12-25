using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Contract.Compiler.AST;
using ObjektRT.Core.Attributes;

namespace Contract.Compiler;

/// <summary>Severity of a diagnostic emitted by a compile-time hook.</summary>
public enum HookDiagnosticSeverity { Info, Warning, Error }

/// <summary>Snapshot of one field on the compile-time target declaration.</summary>
public sealed class HookFieldInfo
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required bool IsStatic { get; init; }
    public List<AttributeUsage> Attributes { get; init; } = new();
}

/// <summary>Snapshot of one parameter of a compile-time target method/constructor.</summary>
public sealed class HookParameterInfo
{
    public required string Name { get; init; }
    public required string Type { get; init; }
}

/// <summary>Snapshot of one method on the compile-time target declaration.</summary>
public sealed class HookMethodInfo
{
    public required string Name { get; init; }
    public required bool IsStatic { get; init; }
    public required string ReturnType { get; init; }
    public List<HookParameterInfo> Parameters { get; init; } = new();
    public List<AttributeUsage> Attributes { get; init; } = new();
}

/// <summary>Snapshot of one constructor on the compile-time target declaration.</summary>
public sealed class HookConstructorInfo
{
    public List<HookParameterInfo> Parameters { get; init; } = new();
    public List<AttributeUsage> Attributes { get; init; } = new();
}

/// <summary>A diagnostic produced while running a compile-time attribute hook.</summary>
public sealed class HookDiagnostic
{
    public required HookDiagnosticSeverity Severity { get; init; }
    public required string Message { get; init; }
}

/// <summary>Kind of source edit requested by a compile-time hook.</summary>
public enum HookEditKind
{
    /// <summary>Insert members before the closing brace of the enclosing contract/struct.</summary>
    Member,
    /// <summary>Append top-level declarations to the end of the file.</summary>
    Declaration,
    /// <summary>Insert statements before the closing brace of the target function/constructor body.</summary>
    Statement,
}

/// <summary>One source edit requested by a compile-time hook.</summary>
public sealed class HookEdit
{
    public required HookEditKind Kind { get; init; }
    public required string Source { get; init; }
    public required string AttributeName { get; init; }
    public required string TargetKind { get; init; }
    public required string TargetFile { get; init; }
    public required int TargetLine { get; init; }
    public required int TargetColumn { get; init; }
    public string? AnchorFile { get; init; }
    public int AnchorLine { get; init; }
    public int AnchorColumn { get; init; }
    /// <summary>Original 1-based location of the attribute application that requested this edit.</summary>
    public int AttributeLine { get; init; }
    public int AttributeColumn { get; init; }
}

/// <summary>Ambient state for one compile-time hook invocation.</summary>
internal sealed class CompileHookContext
{
    public string TargetKind { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string TargetFullName { get; init; } = "";
    public string TargetFile { get; init; } = "";
    public int TargetLine { get; init; }
    public int TargetColumn { get; init; }
    /// <summary>Line/column in the current expanded source (used to find function
    /// bodies for EmitStatement); may differ from TargetLine after expansion.</summary>
    public int TargetExpandedLine { get; init; }
    public int TargetExpandedColumn { get; init; }
    public string AttributeName { get; init; } = "";
    /// <summary>Original 1-based line/column of the attribute application.</summary>
    public int AttributeLine { get; init; }
    public int AttributeColumn { get; init; }
    public AttributeUsage? Attribute { get; init; }
    public string? AnchorFile { get; init; }
    public int AnchorLine { get; init; }
    public int AnchorColumn { get; init; }
    public List<HookDiagnostic> Diagnostics { get; } = new();
    public List<HookEdit> Edits { get; } = new();
    public IReadOnlyList<HookFieldInfo> Fields { get; init; } = Array.Empty<HookFieldInfo>();
    public IReadOnlyList<string> TypeParameters { get; init; } = Array.Empty<string>();
    public IReadOnlyList<HookMethodInfo> Methods { get; init; } = Array.Empty<HookMethodInfo>();
    public IReadOnlyList<HookConstructorInfo> Constructors { get; init; } = Array.Empty<HookConstructorInfo>();

    public AttributeArgument? GetArg(int index)
    {
        if (Attribute == null || index < 0) return null;
        // TypedArguments parallels Arguments; fall back to raw arguments if a
        // hand-built AST only populated Arguments.
        if (index < Attribute.TypedArguments.Count) return Attribute.TypedArguments[index];
        return null;
    }

    public AttributeArgument? GetNamedArg(string name)
    {
        if (Attribute == null) return null;
        if (Attribute.TypedNamedArguments.TryGetValue(name, out var arg)) return arg;
        return null;
    }
}

/// <summary>
/// The stable compile-time API exposed to Contract attribute hooks as the
/// <c>Compile</c> binding, imported from the reserved <c>__builtin.compile</c>
/// module. At runtime there is no active compile context, so every getter
/// returns an empty/default value and every effect is a no-op.
/// </summary>
[ClassBinding("Compile")]
public static class CompileBinding
{
    private static readonly AsyncLocal<CompileHookContext?> _current = new();

    internal static CompileHookContext? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    private static string FormatValue(AttributeArgument? arg)
    {
        if (arg == null) return "";
        return arg.Value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            double d => d.ToString(CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => arg.Value.ToString() ?? "",
        };
    }

    [MethodBinding] public static string TargetKind() => Current?.TargetKind ?? "";
    [MethodBinding] public static string TargetName() => Current?.TargetName ?? "";
    [MethodBinding] public static string TargetFullName() => Current?.TargetFullName ?? "";
    [MethodBinding] public static string TargetFile() => Current?.TargetFile ?? "";
    [MethodBinding] public static int TargetLine() => Current?.TargetLine ?? 0;
    [MethodBinding] public static int TargetColumn() => Current?.TargetColumn ?? 0;
    [MethodBinding] public static string AttributeName() => Current?.AttributeName ?? "";

    [MethodBinding] public static int TargetTypeParameterCount() => Current?.TypeParameters.Count ?? 0;
    [MethodBinding] public static string TargetTypeParameterName(int index)
        => Current != null && index >= 0 && index < Current.TypeParameters.Count ? Current.TypeParameters[index] : "";

    [MethodBinding] public static int TargetMethodCount() => Current?.Methods.Count ?? 0;
    [MethodBinding] public static string TargetMethodName(int index)
        => Current != null && index >= 0 && index < Current.Methods.Count ? Current.Methods[index].Name : "";
    [MethodBinding] public static bool TargetMethodIsStatic(int index)
        => Current != null && index >= 0 && index < Current.Methods.Count && Current.Methods[index].IsStatic;
    [MethodBinding] public static string TargetMethodReturnType(int index)
        => Current != null && index >= 0 && index < Current.Methods.Count ? Current.Methods[index].ReturnType : "";
    [MethodBinding] public static int TargetMethodParameterCount(int index)
        => Current != null && index >= 0 && index < Current.Methods.Count ? Current.Methods[index].Parameters.Count : 0;
    [MethodBinding] public static string TargetMethodParameterType(int index, int parameterIndex)
    {
        var methods = Current?.Methods;
        if (methods == null || index < 0 || index >= methods.Count) return "";
        var ps = methods[index].Parameters;
        return parameterIndex >= 0 && parameterIndex < ps.Count ? ps[parameterIndex].Type : "";
    }
    [MethodBinding] public static string TargetMethodParameterName(int index, int parameterIndex)
    {
        var methods = Current?.Methods;
        if (methods == null || index < 0 || index >= methods.Count) return "";
        var ps = methods[index].Parameters;
        return parameterIndex >= 0 && parameterIndex < ps.Count ? ps[parameterIndex].Name : "";
    }
    [MethodBinding] public static bool TargetMethodHasAttribute(int index, string attributeName)
    {
        var methods = Current?.Methods;
        if (methods == null || index < 0 || index >= methods.Count) return false;
        foreach (var attr in methods[index].Attributes)
            if (attr.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    [MethodBinding] public static int TargetConstructorCount() => Current?.Constructors.Count ?? 0;
    [MethodBinding] public static int TargetConstructorParameterCount(int index)
        => Current != null && index >= 0 && index < Current.Constructors.Count ? Current.Constructors[index].Parameters.Count : 0;
    [MethodBinding] public static string TargetConstructorParameterType(int index, int parameterIndex)
    {
        var ctors = Current?.Constructors;
        if (ctors == null || index < 0 || index >= ctors.Count) return "";
        var ps = ctors[index].Parameters;
        return parameterIndex >= 0 && parameterIndex < ps.Count ? ps[parameterIndex].Type : "";
    }
    [MethodBinding] public static string TargetConstructorParameterName(int index, int parameterIndex)
    {
        var ctors = Current?.Constructors;
        if (ctors == null || index < 0 || index >= ctors.Count) return "";
        var ps = ctors[index].Parameters;
        return parameterIndex >= 0 && parameterIndex < ps.Count ? ps[parameterIndex].Name : "";
    }

    [MethodBinding] public static int TargetFieldCount() => Current?.Fields.Count ?? 0;
    [MethodBinding] public static string TargetFieldName(int index)
        => Current != null && index >= 0 && index < Current.Fields.Count ? Current.Fields[index].Name : "";
    [MethodBinding] public static string TargetFieldType(int index)
        => Current != null && index >= 0 && index < Current.Fields.Count ? Current.Fields[index].Type : "";
    [MethodBinding] public static bool TargetFieldIsStatic(int index)
        => Current != null && index >= 0 && index < Current.Fields.Count && Current.Fields[index].IsStatic;
    [MethodBinding] public static bool TargetFieldHasAttribute(int index, string attributeName)
    {
        var fields = Current?.Fields;
        if (fields == null || index < 0 || index >= fields.Count) return false;
        foreach (var attr in fields[index].Attributes)
            if (attr.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
    [MethodBinding] public static string TargetFieldAttribute(int index, string attributeName)
    {
        var fields = Current?.Fields;
        if (fields == null || index < 0 || index >= fields.Count) return "";
        foreach (var attr in fields[index].Attributes)
        {
            if (!attr.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = new List<string>(attr.Arguments);
            foreach (var kv in attr.NamedArguments) parts.Add($"@{kv.Key}={kv.Value}");
            return parts.Count > 0 ? $"{attr.Name}({string.Join(", ", parts)})" : attr.Name;
        }
        return "";
    }

    [MethodBinding] public static int ArgCount() => Current?.Attribute?.Arguments.Count ?? 0;
    [MethodBinding] public static string ArgKind(int index) => Current?.GetArg(index)?.Kind ?? "";
    [MethodBinding] public static string ArgString(int index) => FormatValue(Current?.GetArg(index));
    [MethodBinding] public static string ArgRaw(int index)
        => Current?.GetArg(index)?.RawText
           ?? (Current?.Attribute != null && index >= 0 && index < Current.Attribute.Arguments.Count
               ? Current.Attribute.Arguments[index] : "");

    [MethodBinding] public static int ArgInt(int index)
    {
        var arg = Current?.GetArg(index);
        if (arg == null) return 0;
        return arg.Value switch
        {
            int i => i,
            long l => unchecked((int)l),
            double d => (int)d,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0,
        };
    }

    [MethodBinding] public static double ArgFloat(int index)
    {
        var arg = Current?.GetArg(index);
        if (arg == null) return 0;
        return arg.Value switch
        {
            double d => d,
            int i => i,
            long l => l,
            bool b => b ? 1 : 0,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };
    }

    [MethodBinding] public static bool ArgBool(int index)
    {
        var arg = Current?.GetArg(index);
        if (arg == null) return false;
        return arg.Value switch
        {
            bool b => b,
            int i => i != 0,
            long l => l != 0,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false,
        };
    }

    [MethodBinding] public static bool HasNamedArg(string name) => Current?.GetNamedArg(name) != null;
    [MethodBinding] public static int NamedArgCount() => Current?.Attribute?.NamedArguments.Count ?? 0;
    [MethodBinding] public static string NamedArgName(int index)
    {
        var attr = Current?.Attribute;
        if (attr == null || index < 0 || index >= attr.NamedArguments.Count) return "";
        return attr.NamedArguments.Keys.ElementAt(index);
    }
    [MethodBinding] public static string NamedArgString(string name) => FormatValue(Current?.GetNamedArg(name));
    [MethodBinding] public static int NamedArgInt(string name)
    {
        var arg = Current?.GetNamedArg(name);
        if (arg == null) return 0;
        return arg.Value switch
        {
            int i => i,
            long l => unchecked((int)l),
            double d => (int)d,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0,
        };
    }
    [MethodBinding] public static bool NamedArgBool(string name)
    {
        var arg = Current?.GetNamedArg(name);
        if (arg == null) return false;
        return arg.Value switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            int i => i != 0,
            _ => false,
        };
    }

    [MethodBinding] public static void Error(string message)
        => Current?.Diagnostics.Add(new HookDiagnostic { Severity = HookDiagnosticSeverity.Error, Message = message });
    [MethodBinding] public static void Warning(string message)
        => Current?.Diagnostics.Add(new HookDiagnostic { Severity = HookDiagnosticSeverity.Warning, Message = message });
    [MethodBinding] public static void Info(string message)
        => Current?.Diagnostics.Add(new HookDiagnostic { Severity = HookDiagnosticSeverity.Info, Message = message });

    [MethodBinding] public static void EmitMember(string source) => AddEdit(HookEditKind.Member, source);
    [MethodBinding] public static void EmitDeclaration(string source) => AddEdit(HookEditKind.Declaration, source);
    [MethodBinding] public static void EmitStatement(string source) => AddEdit(HookEditKind.Statement, source);

    private static void AddEdit(HookEditKind kind, string source)
    {
        var ctx = Current;
        if (ctx == null || string.IsNullOrEmpty(source)) return;
        bool statement = kind == HookEditKind.Statement;
        bool useTargetAnchor = statement || string.IsNullOrEmpty(ctx.AnchorFile);
        ctx.Edits.Add(new HookEdit
        {
            Kind = kind,
            Source = source,
            AttributeName = ctx.AttributeName,
            TargetKind = ctx.TargetKind,
            TargetFile = ctx.TargetFile,
            TargetLine = ctx.TargetLine,
            TargetColumn = ctx.TargetColumn,
            AnchorFile = useTargetAnchor ? ctx.TargetFile : ctx.AnchorFile,
            AnchorLine = statement || useTargetAnchor ? ctx.TargetExpandedLine : ctx.AnchorLine,
            AnchorColumn = statement || useTargetAnchor ? ctx.TargetExpandedColumn : ctx.AnchorColumn,
            AttributeLine = ctx.AttributeLine,
            AttributeColumn = ctx.AttributeColumn,
        });
    }
}
