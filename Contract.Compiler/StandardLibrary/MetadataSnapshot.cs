using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Contract.Compiler.StandardLibrary;

/// <summary>
/// Plain, retained compile-time description of a CLR type reference. Built while
/// a <see cref="MetadataAssemblySession"/> (or runtime assembly) is alive; keeps
/// no <see cref="Type"/> reference so the metadata context can be disposed and
/// no host assembly file stays locked by the compiler/LSP.
/// </summary>
public sealed class MetadataTypeRef
{
    public string FullName { get; }
    public string Name { get; }
    public bool IsArray { get; }
    public bool IsByRef { get; }
    public bool IsPointer { get; }
    public bool IsGenericParameter { get; }
    public bool IsEnum { get; }
    public bool IsValueType { get; }
    public bool IsGenericType { get; }
    public MetadataTypeRef? ElementType { get; }

    public MetadataTypeRef(string fullName, string name,
        bool isArray = false, bool isByRef = false, bool isPointer = false,
        bool isGenericParameter = false, bool isEnum = false, bool isValueType = false,
        bool isGenericType = false, MetadataTypeRef? elementType = null)
    {
        FullName = fullName;
        Name = name;
        IsArray = isArray;
        IsByRef = isByRef;
        IsPointer = isPointer;
        IsGenericParameter = isGenericParameter;
        IsEnum = isEnum;
        IsValueType = isValueType;
        IsGenericType = isGenericType;
        ElementType = elementType;
    }

    public bool Is(string fullName) => !IsArray && !IsByRef && string.Equals(FullName, fullName, StringComparison.Ordinal);

    /// <summary>.NET XML documentation ID fragment for this type.</summary>
    public string DocId
    {
        get
        {
            if (IsArray) return (ElementType?.DocId ?? "") + "[]";
            if (IsByRef || IsPointer) return ElementType?.DocId ?? FullName;
            return string.IsNullOrEmpty(FullName) ? Name : FullName;
        }
    }

    public override string ToString() => DocId;
}

/// <summary>Snapshot of a method/constructor parameter.</summary>
public sealed class MetadataParameter
{
    public string? Name { get; init; }
    public required MetadataTypeRef Type { get; init; }
}

/// <summary>Snapshot of an external constructor (used for attribute arity checks).</summary>
public sealed class ExternalConstructorInfo
{
    public IReadOnlyList<MetadataParameter> Parameters { get; }
    public ExternalConstructorInfo(IReadOnlyList<MetadataParameter> parameters) => Parameters = parameters;
    public int ParameterCount => Parameters.Count;
}

/// <summary>Snapshot of an external method exposed through a host binding.</summary>
public sealed class ExternalMethod
{
    public string ClassName { get; }
    public string MethodName { get; }
    public string DeclaringTypeFullName { get; }
    public bool IsStatic { get; }
    public bool IsPublic { get; }
    public bool IsGenericMethod { get; }
    public MetadataTypeRef ReturnType { get; }
    public IReadOnlyList<MetadataParameter> Parameters { get; }
    public int ParameterCount => Parameters.Count;

    /// <summary>
    /// True when the method was reached through an instance-style member
    /// chain (<c>this.Module.Classes.Add(node)</c>) on an external helper
    /// module that is really a static call carrying the receiver as its
    /// first argument (<c>List.Add(this.Module.Classes, node)</c>). The
    /// codegen must push the receiver expression first, then the arguments.
    /// </summary>
    public bool ReceiverAsFirstArg { get; set; }

    public ExternalMethod(string className, string methodName, string declaringTypeFullName,
        bool isStatic, bool isPublic, MetadataTypeRef returnType,
        IReadOnlyList<MetadataParameter> parameters, bool isGenericMethod = false)
    {
        ClassName = className;
        MethodName = methodName;
        DeclaringTypeFullName = declaringTypeFullName;
        IsStatic = isStatic;
        IsPublic = isPublic;
        ReturnType = returnType;
        Parameters = parameters;
        IsGenericMethod = isGenericMethod;
    }
}

/// <summary>Snapshot of an external field/property exposed through a host binding.</summary>
public sealed class ExternalField
{
    public string ClassName { get; }
    public string FieldName { get; }
    public MetadataTypeRef FieldType { get; }
    public bool IsProperty { get; }
    public bool IsStatic { get; }
    public bool IsPublic { get; }

    public ExternalField(string className, string fieldName, MetadataTypeRef fieldType,
        bool isProperty, bool isStatic = true, bool isPublic = true)
    {
        ClassName = className;
        FieldName = fieldName;
        FieldType = fieldType;
        IsProperty = isProperty;
        IsStatic = isStatic;
        IsPublic = isPublic;
    }
}

/// <summary>
/// Reflection helpers that read attributes by metadata name (works identically
/// for runtime types and MetadataLoadContext types — attribute identity never
/// relies on runtime typeof comparisons) and convert CLR types into retained
/// <see cref="MetadataTypeRef"/> snapshots.
/// </summary>
public static class MetadataReflection
{
    public static MetadataTypeRef ToTypeRef(Type? t)
    {
        if (t == null) return new MetadataTypeRef("System.Object", "Object", isValueType: false);
        try
        {
            if (t.IsByRef || t.IsPointer)
            {
                var element = Safe(() => t.GetElementType());
                return new MetadataTypeRef(t.FullName ?? t.Name, t.Name,
                    isByRef: t.IsByRef, isPointer: t.IsPointer,
                    elementType: ToTypeRef(element));
            }
            if (t.IsArray)
            {
                var element = Safe(() => t.GetElementType());
                return new MetadataTypeRef(t.FullName ?? (t.Name), t.Name,
                    isArray: true, elementType: ToTypeRef(element));
            }
            return new MetadataTypeRef(
                Safe(() => t.FullName) ?? t.Name,
                t.Name,
                isGenericParameter: Safe(() => t.IsGenericParameter),
                isEnum: Safe(() => t.IsEnum),
                isValueType: Safe(() => t.IsValueType),
                isGenericType: Safe(() => t.IsGenericType));
        }
        catch
        {
            return new MetadataTypeRef("System.Object", "Object");
        }
    }

    public static List<MetadataParameter> Parameters(IEnumerable<ParameterInfo> parameters)
    {
        var list = new List<MetadataParameter>();
        foreach (var p in parameters)
        {
            list.Add(new MetadataParameter
            {
                Name = p.Name,
                Type = ToTypeRef(p.ParameterType),
            });
        }
        return list;
    }

    private static T Safe<T>(Func<T> get)
    {
        try { return get(); } catch { return default!; }
    }

    /// <summary>True when the member carries an attribute whose simple or full
    /// name matches <paramref name="attributeName"/>.</summary>
    public static bool HasAttribute(MemberInfo member, string attributeName)
    {
        try
        {
            foreach (var a in member.GetCustomAttributesData())
            {
                if (AttributeMatches(a, attributeName)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Returns the first positional string argument of the named
    /// attribute, or null when the attribute is absent or has no string arg.
    /// <paramref name="found"/> distinguishes absent from present-with-null.</summary>
    public static string? GetAttributeStringArg(MemberInfo member, string attributeName, out bool found)
    {
        found = false;
        try
        {
            foreach (var a in member.GetCustomAttributesData())
            {
                if (!AttributeMatches(a, attributeName)) continue;
                found = true;
                if (a.ConstructorArguments.Count > 0)
                {
                    var value = a.ConstructorArguments[0].Value;
                    return value as string;
                }
                return null;
            }
        }
        catch { }
        return null;
    }

    private static bool AttributeMatches(CustomAttributeData a, string attributeName)
    {
        try
        {
            string? simple = a.AttributeType.Name;
            string? full = a.AttributeType.FullName;
            return string.Equals(simple, attributeName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(full, attributeName, StringComparison.OrdinalIgnoreCase)
                || (full != null && full.EndsWith("." + attributeName, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>True when the type derives from System.Delegate/MulticastDelegate.</summary>
    public static bool IsDelegateType(Type type)
    {
        try
        {
            for (var t = type; t != null; t = Safe(() => t.BaseType))
            {
                string? full = Safe(() => t.FullName);
                if (full is "System.Delegate" or "System.MulticastDelegate") return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>True when the type is System.Attribute or derives from it.</summary>
    public static bool IsAttributeType(Type type)
    {
        try
        {
            for (var t = type; t != null; t = Safe(() => t.BaseType))
            {
                string? full = Safe(() => t.FullName);
                if (full == "System.Attribute") return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Nullable&lt;T&gt; unwrap without runtime identity checks.</summary>
    public static Type? GetNullableUnderlying(Type type)
    {
        try
        {
            if (!type.IsGenericType) return null;
            var def = type.GetGenericTypeDefinition();
            if (def.FullName == "System.Nullable`1")
            {
                var args = type.GetGenericArguments();
                return args.Length == 1 ? args[0] : null;
            }
        }
        catch { }
        return null;
    }

    public static List<string> GetEnumNames(Type type)
    {
        var names = new List<string>();
        try
        {
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (Safe(() => f.IsLiteral)) names.Add(f.Name);
            }
        }
        catch { }
        return names;
    }
}
