# Contract Language — Attributes Reference

A complete reference for every attribute in the Contract language: built-in
compiler-recognized attributes, user-defined custom attributes, host-side C#
binding attributes, and synthetic compiler-emitted annotations.

---

## Built-in Compiler Attributes

These are recognized by the compiler without needing a user-defined type. They
are applied with the standard `<Name(args)>` syntax.

### `<NativeBinding("ModuleName")>`

Links a pure-facade contract to a registered host binding module. When a
method on the contract is called, the runtime dispatches to
`Module.Method(...)` on the host side.

**Scope:** Contracts only.
**Arguments:** Exactly 1 string — the binding module name.
**Constraints:** The contract must have no fields, no constructors, and all
methods must have empty bodies (pure declarations).

```ct
<NativeBinding("FakeUi")>
Contract Window {
    fn SetTitle(title: string) { }
    fn Show() { }
}
```

The host-side C# module registers with `[ClassBinding("FakeUi")]` and
`[MethodBinding]` attributes (see Host Binding Attributes below).

### `<ClrImport("System.TypeName")>`

Links a facade contract to a CLR type's public static methods via
reflection. No host-side wrapper is needed — the runtime resolves methods
through .NET reflection at load time.

**Scope:** Contracts only.
**Arguments:** Exactly 1 string — the fully-qualified CLR type name, or `Type: "X", Path: "Foo.dll"` for a project-local assembly. Generic facades may omit the tick: `System.Collections.Generic.List` on `Contract MyList<T>` synthesizes `` `1`` automatically.
**Constraints:** Same as NativeBinding (no fields, no constructors, empty
method bodies) except an *instance* facade (a `ClrImport` contract that declares an instance field) may have instance members and a constructor.

```ct
<ClrImport("System.Math")>
Contract ClrMath {
    static fn Abs(x: double) -> double { }
    static fn Sqrt(x: double) -> double { }
    static fn Max(a: double, b: double) -> double { }
}

// generic — tick synthesized from Contract type params
<ClrImport("System.Collections.Generic.List")>
Contract MyList<T> {
    items: int;
    fn Add(item: T) { }
    fn get_Count() -> int { }
}
```

### `<DllImport("native_library.dll")>`

Links a facade contract to a native library's P/Invoke exports. The runtime
generates a C# marshalling bridge at load time using
`System.Runtime.InteropServices.DllImport`.

**Scope:** Contracts only.
**Arguments:** Exactly 1 string — the native library filename.
**Constraints:** Same as NativeBinding. Methods ARE emitted as empty stubs
in the IR (unlike NativeBinding/ClrImport which skip emission), because the
runtime needs the signatures to build the bridge.

```ct
<DllImport("kernel32.dll")>
Contract Kernel32 {
    static fn GetTickCount() -> int { }
    static fn GetCurrentProcessId() -> int { }
}
```

### `<ShadowBinding("Target")>`

Makes a normal Contract shadow a host binding. The contract is a real IL type — its members are emitted — and any member not found in IL falls back to the host. IL wins.

**Scope:** Contracts only.
**Arguments:** Exactly 1 string — the host wire name (`"IO"`, `"Greeter"`, or a qualified `ObjektRT.Stdlib.System.IO`).
**Constraints:** No facade restrictions. Fields, constructors, and bodies are allowed. The attribute is compile-time only and is erased before IR emission. A contract whose name matches a host wire name is auto-shadowed even without the attribute; explicit `<ShadowBinding>` is needed when the IL name differs.

Within a shadow contract, an empty body routes the method to the host: the method is emitted as a native stub (single `ret`) and every call to it forwards to the host binding with the same name (`static fn Print(msg: string) { }` → host `Print`). The `host` keyword forces host resolution explicitly, bypassing the IL-wins union:

```ct
<ShadowBinding("IO")>
Contract IO {
    static fn Println(msg: string) { }        // bodyless → forwards to host IO.Println
    static fn PrintTwice(msg: string) -> int {
        host.Println("once:" + msg);           // host IO.Println directly
        IO.Println("twice:" + msg);            // via the forwarding stub → host
        return 0;
    }
}
```

```ct
import __builtin.std;

<ShadowBinding("IO")>
Contract IO {
    // IL-only
    static fn Extra(msg: string) { IO.Println("extra:" + msg); }
}
Contract Program {
    static fn Main() { IO.Extra("hi"); IO.Println("still host"); }
}
```

See `docs/SHADOWING.md` for the full union model, LSP behavior, and limits.

### `Attribute` (built-in base type)

The base type that all custom attribute types must inherit from (directly or
transitively). A contract that inherits from `Attribute` is recognized as an
attribute type by the compiler.

**Usage:** Declare an attribute by inheriting from `Attribute`:

```ct
Contract Author : Attribute {
    constructor(name: string) { }
}

Contract Serializable : Attribute { }

// Inherited — Version is also an attribute type
Contract Version : Author {
    constructor(major: int) { }
}
```

Apply with angle brackets:

```ct
<Author("bob")>
<Serializable>
Contract Circle { ... }

<Version(2)>
fn compute() -> int { ... }
```

**Validation rules:**
- The attribute name must resolve to a known contract **or** a C# attribute type loaded via `--bind` (any arity, generic or not).
- That contract (or an ancestor) must inherit from `Attribute`.
- Arguments are typed (`string`, `int`, `long`, `double`, `float`, `bool`, `null`, or identifier) and checked against the matching constructor parameter types (`Attribute 'Sized' argument 1 expects 'int', got string`). Named arguments use `Key: value` and may match constructor parameter names.
- The argument count (positional + named `@Key=Value`) must match one of the attribute type's constructors. C# attributes accept any of their host constructors. A parameterless attribute accepts any arity.
- Generic C# attribute names may include type args in the source name; the base name is used for lookup.

**Targets:** attributes may be applied to contracts, structs, enums, constructors, functions, fields (contract and struct fields), indexers, and parameters:

```ct
<Serializable>
struct Point {
    <Range(0, 100)>
    x: int;
}

fn scale(<Positive> factor: int) -> int { return factor; }
```

**Target/usage metadata:** an attribute contract may declare `<AttributeUsage(...)>`:

```ct
<AttributeUsage(Targets: "contract,function,field,parameter", AllowMultiple: true)>
Contract Marker : Attribute { ... }
```

`Targets` is a comma/space/pipe-separated list of `contract`, `struct`, `enum`,
`constructor`, `function`, `field`, `parameter`, or `indexer`; `AllowMultiple`
defaults to `true`. Applying an attribute to a disallowed target, or applying a
non-repeatable attribute twice, is a compile error.

**Custom attributes are reflected at runtime:**

```ct
IO.Println(Reflect.Attributes("Circle")[0]);              // Author(bob)
IO.Println(Reflect.MethodAttributes("Circle", "Area")[0]); // Deprecated(...)
IO.Println(Reflect.FieldAttributes("Circle", "radius")[0]); // <field attributes>
IO.Println(Reflect.ParameterAttributes("Circle", "Area", 1)[0]); // <param attributes>
```

Field and parameter attributes are carried through IR as synthetic
`@__FieldAttribute(field, attr, ...)` / `@__ParameterAttribute(index, name, attr, ...)`
annotations (hidden from `Reflect.Attributes`/`MethodAttributes`) so they survive
compiled modules and work with runtime reflection without a new wire record.

### Compile-Time Attribute Hooks (`<CompileTime>`)

An attribute contract can define compile-time hooks that execute Contract code
inside the compiler's embedded ObjektRT VM. A hook is a zero-argument `static`
`void` function marked `<CompileTime>`:

```ct
import __builtin.std;
import __builtin.compile;

<AttributeUsage(Targets: "contract,field,parameter", AllowMultiple: true)>
Contract AutoGetter : Attribute {
    constructor(name: string, value: int) { }

    <CompileTime>
    static fn OnApply() -> void {
        var suffix = Compile.ArgString(0);
        var value = Compile.ArgString(1);
        if (Compile.TargetKind() == "contract") {
            Compile.EmitMember("fn get_" + suffix + "() -> int { return " + value + "; }");
        }
    }
}

<AutoGetter("answer", 42)>
Contract Example {
    static fn Main() {
        var e: Example = new Example();
        IO.Println(e.get_answer()); // 42
    }
}
```

The hook reads the current application through the reserved `__builtin.compile`
module (exposed as `Compile`):

| API | Purpose |
| --- | --- |
| `Compile.TargetKind()` / `TargetName()` / `TargetFullName()` | target declaration identity |
| `Compile.TargetFile()` / `TargetLine()` / `TargetColumn()` | original source location |
| `Compile.TargetFieldCount()`, `TargetFieldName(i)`, `TargetFieldType(i)`, `TargetFieldIsStatic(i)` | field shape of a contract/struct target |
| `Compile.TargetFieldHasAttribute(i, name)`, `TargetFieldAttribute(i, name)` | field attribute querying (e.g. `<Skip>`) |
| `Compile.TargetTypeParameterCount()`, `TargetTypeParameterName(i)` | generic type parameters of the target contract |
| `Compile.TargetMethodCount()`, `TargetMethodName(i)`, `TargetMethodIsStatic(i)`, `TargetMethodReturnType(i)`, `TargetMethodParameterCount(i)`, `TargetMethodParameterName(i, p)`, `TargetMethodParameterType(i, p)`, `TargetMethodHasAttribute(i, name)` | method shape and attributes (used by test/suite and registry generators) |
| `Compile.TargetConstructorCount()`, `TargetConstructorParameterCount(i)`, `TargetConstructorParameterName(i, p)`, `TargetConstructorParameterType(i, p)` | constructor shape |
| `Compile.AttributeName()` | applied attribute name |
| `Compile.ArgCount()`, `ArgKind(i)`, `ArgRaw(i)` | positional argument introspection |
| `Compile.ArgString(i)`, `ArgInt(i)`, `ArgFloat(i)`, `ArgBool(i)` | typed positional values |
| `Compile.HasNamedArg(k)`, `NamedArgCount()`, `NamedArgName(i)`, `NamedArgString(k)`, `NamedArgInt(k)`, `NamedArgBool(k)` | named arguments |
| `Compile.Error(msg)`, `Warning(msg)`, `Info(msg)` | diagnostics (`CT5001`/`CT5002`/`CT5003`) |
| `Compile.EmitMember(source)` | inject members into the enclosing contract/struct |
| `Compile.EmitStatement(source)` | inject statements into a function/constructor body |
| `Compile.EmitDeclaration(source)` | append top-level declarations to the file |

Hooks run after parse/link and before the final analysis/codegen. Emitted source
is spliced into the file, reparsed, and re-analyzed in a bounded fixpoint (up to
8 passes); each attribute application's hook runs once, while attributes on
newly generated declarations run in the next pass. Hook execution is bounded
(5,000,000 VM steps) and hook errors are reported as compile diagnostics at the
attribute target (`CT5000` for hook failures). At runtime `Compile.*` is a no-op
so modules containing hook bodies still load.

**Attributes survive compiled modules:** when a module `.orbt` is imported,
`CompiledReferenceLoader` reconstructs attribute contracts (including
`@Attribute` marker, `@AttributeUsage`/named args, constructors, `<CompileTime>`
hook methods, field/parameter attributes and `@Generic` parameters) from the
compiled metadata. Attribute targets, typed argument validation, compile-time
hooks, and runtime `Reflect.*` work identically whether the attribute contract
comes from source or from a compiled module.

### Compile-time Derives in `ContractStdlib`

`libs/ContractStdlib/src/Derive/Derive.ct` ships Contract-written derive
generators that use only `Compile.*` and ordinary Contract code:

```ct
import "path/to/ObjektRT.Derive.orbt"; // or import the .ct source

<Derive(ToString, Equatable, Duplicate)>
Contract Point {
    x: int;
    y: int;
    name: string;

    <Skip>
    internalId: int;

    constructor() { ... }

    static fn Main() {
        var a: Point = new Point();
        var b: Point = a.duplicate();
        IO.Println(a.to_string());
        IO.Println(a.equals(b));
    }
}
```

- `Derive(ToString, Equatable, Duplicate, MathOps)` composes generators; the
  single attributes `<ToString>`, `<Equatable>`, `<Duplicate>`, `<MathOps>` are
  equivalent.
- `ToString` generates `fn ToString() -> string` plus a `fn to_string() -> string` alias (when absent), `Equatable` generates
  `fn equals(other: T) -> bool` plus `fn Equals(other: T) -> bool`, and `Duplicate` generates
  `fn duplicate() -> T` plus `fn Duplicate() -> T` (requires a parameterless constructor).
- `MathOps` generates field-wise `static fn Add/Sub/Mul/Div(a: T, b: T) -> T`
  and `static fn Neg(a: T) -> T`; `Add`/`Sub`/`Mul`/`Div` mutate their first
  argument field-by-field (matching `Vector2`/`Vector3`'s existing API).
- `<Skip>` on a field excludes it from all derives.
- Trait-style interface contracts `HasToString`, `HasEquality`, and
  `HasDuplicate` are provided; a contract may inherit them and satisfy their
  abstract methods with the derived methods.
- Generic contracts keep their type parameters in generated signatures
  (`fn equals(other: Cell<T>) -> bool`).
- `DeriveSupport` exposes the string-building helpers; custom user attributes
  can write their own `<CompileTime>` hooks with `Compile.TargetField*` to
  build arbitrary derives in Contract.

### Convention-Driven Testing (`ObjektRT.Testing`)

`libs/ContractStdlib/src/Testing/Testing.ct` (project `ObjektRT.Testing.ctproj`)
provides a `[Fact]`-free test style:

```ct
import "path/to/ObjektRT.Testing.orbt"; // or the .ct source

<TestSuite>
Contract MathTests {
    static fn test_addition() {
        Assert.EqualI(2 + 2, 4, "2 + 2");
    }

    static fn test_strings() {
        Assert.EqualText("a" + "b", "ab", "concat");
    }
}
```

- `<TestSuite>` goes on the **contract**, once. Every static, zero-parameter
  method whose name begins with `test_` is discovered automatically — no
  per-test attribute.
- The hook emits `static fn run_tests() -> int` returning the number of passing
  tests, plus a `static fn Main()` when the suite has none, so `ccl file.ct`
  runs the suite and fails if any test fails.
- `Assert` provides `True`, `False`, `EqualI`, `EqualText`, `EqualB`, and
  `Fail`. Failures record a counter and print a message; the runner continues
  through all tests and reports `PASS test_*` / `FAIL test_*`.
- `Assert.Reset()`, `Assert.FailureCount()` are available for custom runners.

**Source maps for generated members:** compile-time expansion records which
lines were generated, the original attribute application line/column, and the
attribute name. The LSP symbol index maps generated declarations back to that
attribute application, so generated members appear in completion and document
symbols, hover notes `(generated by @Attribute)`, and go-to-definition lands on
the matching attribute argument (e.g. `ToString` in `<Derive(ToString)>`).

**Inspecting expanded source:** pass `--generate-sources[=<dir>]` to `ccl`,
`ccl build`, or `ccl check` to write the post-hook source per file (default
directory: `generated-sources` beside the source/project). Diagnostics from
generated code are mapped back to the original declaration line, and the LSP
runs the same hook pipeline with the same mapped diagnostics.

---

## Synthetic Compiler-Generated Annotations

These appear in the IR (`.oil`/`.orbt`) but are not written by the user.

### `@Generic(T, U, ...)`

Emitted on every generic contract to tell the VM which type parameters the
definition carries. The VM reads this during materialization to clone and
substitute per concrete instantiation.

```text
// Source:
Contract Box<T> { ... }

// IR output:
@Generic(T)
class Box { ... }
```

### `@Attribute`

Emitted on every type that is an attribute type (inherits from `Attribute`).
This allows the runtime to identify attribute types through reflection without
walking the inheritance chain.

```text
// Source:
Contract Author : Attribute { ... }

// IR output:
@Attribute
class Author { ... }
```

### `@__FieldAttribute` / `@__ParameterAttribute`

Synthetic annotations that carry field-level and parameter-level attributes
through the IR wire format for runtime reflection. `Reflect.Attributes` and
`Reflect.MethodAttributes` filter them out; `Reflect.FieldAttributes` and
`Reflect.ParameterAttributes` unpack them into `"Name(arg, ...)"` strings.

---

## Host-Side C# Binding Attributes

These are C# attributes used on the host side (in .NET assemblies) to register
native bindings that Contract code can call. They live in
`ObjektRT.Core.Attributes`.

### `[ClassBinding("ModuleName")]`

**Defined in:** `libs/ObjektRT.Core/Attributes/ClassBindingAttribute.cs`
**Scope:** C# classes
**Purpose:** Registers a C# class as a binding module. The Contract compiler's
symbol table discovers it via assembly scanning and makes its methods available
as `ModuleName.Method(...)` in Contract source.

```csharp
[ClassBinding("IO")]
public static class IO
{
    [MethodBinding]
    public static void Println(object value) { ... }

    [MethodBinding]
    public static void Print(object value) { ... }
}
```

### `[MethodBinding("wireName")]`

**Defined in:** `libs/ObjektRT.Core/Attributes/ClassBindingAttribute.cs`
**Scope:** C# methods (inside a `[ClassBinding]` class)
**Purpose:** Marks a method as callable from Contract. The optional `Name`
parameter overrides the wire name; when omitted, the C# method name is used.

```csharp
[ClassBinding("Greeter")]
public static class Greeter
{
    [MethodBinding]
    public static void SayHi() => Console.WriteLine("hi!");

    [MethodBinding("Add")]
    public static int AddValues(int a, int b) => a + b;
}
```

### `[FieldBinding("wireName")]`

**Defined in:** `libs/ObjektRT.Core/Attributes/ClassBindingAttribute.cs`
**Scope:** C# fields and properties (inside a `[ClassBinding]` class)
**Purpose:** Controls the wire name of an exposed field/property. When omitted every public field and property is exposed under its C# name. The attribute is optional — all public instance/static fields and properties are registered automatically.

```csharp
[ClassBinding("HostBox")]
public class HostBox {
    public int value;
    public string Name { get; set; }

    [FieldBinding("renamed")]
    public int internalValue;
}
```

---

## Module Metadata Attributes (C# Infrastructure)

Abstract base classes in `ObjektRT.Core.Attributes` used for ORBT module
metadata. These are not part of the Contract language itself.

| Attribute | File | Purpose |
|-----------|------|---------|
| `ModuleNameAttribute` | `ModuleAttribute.cs` | Module name metadata |
| `ModuleVersionAttribute` | `ModuleVersionAttribute.cs` | Module version metadata |
| `ModuleDescriptionAttribute` | `ModuleDescriptionAttribute.cs` | Module description metadata |
| `ModuleCompilerAttribute` | `ModuleCompilerAttribute.cs` | Compiler info + arguments |

All are `abstract`, `internal`, and decorated with `[AttributeUsage(AllowMultiple = true)]`.

---

## Where Attributes Can Be Applied

In Contract source, `<Name(args)>` syntax is supported on:

| Declaration | Supported | Example |
|-------------|-----------|---------|
| Contracts | Yes | `<Author("bob")> Contract Circle { ... }` |
| Functions | Yes | `<Deprecated("use v2")> fn old() { ... }` |
| Constructors | Yes | `<Internal> constructor() { ... }` |
| Structs (inside contracts) | Yes | `<Serializable> struct Point { ... }` |
| Enums | Yes | `<Flags> enum Color { ... }` |
| Fields | Yes | `<Range(0, 100)> x: int;` (carried as `__FieldAttribute`, read via `Reflect.FieldAttributes`) |

---

## Attribute Validation (Compiler)

The semantic analyzer validates attributes in `ValidateInheritanceAndAttributes`:

1. **Inheritance walk:** For each contract, walks the base chain. If it reaches
   `Attribute`, marks `IsAttributeType = true` on the contract and all ancestors.

2. **Built-in check:** `NativeBinding`, `ClrImport`, `DllImport`, `ShadowBinding` are recognized
   as built-in. They are valid only on contracts, require exactly 1 argument,
   and skip further validation (`ShadowBinding` is erased, not emitted).

3. **Unknown attribute:** If the attribute name doesn't match any known contract,
   the analyzer also probes C# host attribute types registered via `--bind`
   (short name, `Attribute`-suffixed, and full CLR name). If found, any-arity host constructors are checked.

4. **Not an attribute type:** If the referenced contract exists but doesn't
   inherit from `Attribute`, error: `"'X' is not an attribute type"`.

5. **Arity check:** Argument count (positional + named) must match one of the attribute type's
   constructors. Generic attribute type args (`Attr<T>`) are checked separately.

---

## Attribute Reflection at Runtime

The `Reflect` stdlib module exposes attributes through two functions:

```ct
Reflect.Attributes(typeName) -> string[]
// Returns all attributes on the type as "Name(arg, ...)" strings

Reflect.MethodAttributes(typeName, methodName) -> string[]
// Returns all attributes on the method

Reflect.FieldAttributes(typeName, fieldName) -> string[]
// Returns all attributes on the field

Reflect.ParameterAttributes(typeName, methodName, parameterIndex) -> string[]
// Returns all attributes on the method parameter (IR parameter index; instance methods include 'this' at 0)
```

Example:

```ct
<Author("alice")>
Contract Greeter { ... }

static fn Main() {
    var attrs = Reflect.Attributes("Greeter");
    IO.Println(attrs[0]);  // Author(alice)
}
```

---

## Key Files

| Area | File |
|------|------|
| AST node | `Contract.Compiler.Abstractions/AST/Ast.cs` (lines 19-33) |
| Parsing | `Contract.Compiler/Parsing/Parser.Declarations.cs` (lines 11-59) |
| Type registry | `Contract.Compiler/Semantics/TypeRegistry.cs` (line 17-18) |
| Validation | `Contract.Compiler/Semantics/SemanticAnalyzer.cs` (lines 508-898) |
| IR codegen | `Contract.Compiler/CodeGen/IRCodeGenerator.cs` (lines 186-254, 424-427) |
| Wire model | `libs/ObjektRT.Core/Model/ORBTModule.cs` (line 26) |
| Host bindings | `libs/ObjektRT.Core/Attributes/ClassBindingAttribute.cs` |
| Runtime scanning | `Contract.Runtime/ContractRuntime.cs` (lines 53-215) |
| Stdlib catalog | `Contract.Compiler/StandardLibrary/StdlibCatalog.cs` (lines 22-45) |
| Reflection | `libs/ObjektRT.Stdlib/System/Reflect.cs` (lines 107-113) |
| DllImport bridge | `libs/Objekt-RT/src/ObjectRT.Runtime/DllImportResolver.cs` |
