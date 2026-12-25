# Contract 1.0 - Language Additions

A digest of what the 1.0 release (tag `V1.0`) added to the Contract language
itself, drawn from `CHANGELOG.md` and the reference docs. Each section points at
the full documentation and at a test program that exercises it.

Quick index:

| Addition | Kind | Try it in |
| --- | --- | --- |
| `for x in xs` over any enumerator, `Range` values | iteration | `tests/success/ForIn.ct`, `Enumerable.ct` |
| `TypeName(args)` constructor shorthand | syntax | `tests/success/ImplicitConstruction.ct` |
| Typed attribute arguments, field/parameter/indexer targets, `<AttributeUsage>` | attributes | `tests/success/Attributes.ct` |
| Compile-time attribute hooks (`<CompileTime>`) | metaprogramming | `tests/success/CompileTimeAttributes.ct` |
| Target introspection API (`Compile.Target*`) | metaprogramming | `tests/success/Derive.ct` |
| Contract-written derive generators (`<Derive(...)>`) | stdlib | `tests/success/Derive.ct` |
| Convention-driven testing (`<TestSuite>`, `Assert`) | stdlib | `tests/success/TestingSuite.ct` |
| Assembly-link (`<AssemblyRef>`, `--link`) | interop | `tests/success/AssemblyLink.ct`, `AssemblyLinkInstance.ct` |
| Assembly-linked (external) base types | interop | engine components |
| `__builtin` namespace tree | stdlib | `tests/success/BuiltinQualified.ct` |
| `ObjektRT.std.Security`, UTF-8 conversion | stdlib | `tests/success/Security.ct` |

---

## Iteration and ranges

`for x in xs` and `for x : xs` are now the same loop and iterate by protocol
instead of a desugared C-style counter.

### The enumerator pattern

Any contract with `GetEnumerator()`, a returned type with `MoveNext() -> bool`
and `Current()` can be iterated - no interface declaration required. The element
type is inferred from `Current()`, and generic parameters are substituted
through the chain (`Bag<T>.GetEnumerator() -> BagEnum<T>` yields `T`).

```ct
Contract CountEnum {
    private current: int;
    private remaining: int;

    constructor(start: int, count: int) {
        this.current = start;
        this.remaining = count;
    }

    fn MoveNext() -> bool {
        if (this.remaining <= 0) { return false; }
        this.remaining = this.remaining - 1;
        return true;
    }

    fn Current() -> int {
        var v: int = this.current;
        this.current = this.current + 1;
        return v;
    }
}

Contract Count {
    private start: int;
    private count: int;

    constructor(start: int, count: int) {
        this.start = start;
        this.count = count;
    }

    fn GetEnumerator() -> CountEnum { return new CountEnum(this.start, this.count); }
}

// for (n in new Count(10, 3)) prints 10, 11, 12
```

Strings iterate their characters as 1-character strings. `Dict<K, V>`
enumerates `KeyValuePair<K, V>` values: the single-variable form binds the pair
(`p.Key`, `p.Value`), and `(k, v)` unpacks it.

`break` and `continue` work through the loop as before.

### Ranges are values

`Range` is a prelude contract, so ranges are ordinary expressions:

```ct
let span: Range = 2..5;      // 2, 3, 4      (end-exclusive)
for (i in span) { ... }

for (i in 0..=10 by 2) { ... }   // 0, 2, 4, 6, 8, 10  (inclusive)
for (i in 10..=0 by -2) { ... }  // 10, 8, 6, 4, 2, 0  (counts down)
```

`Range` carries `Start`, `End`, `Inclusive` and `Step` fields, an int indexer,
`Count()` and `ToArray()`. A user contract named `Range` (or `KeyValuePair`)
shadows the prelude type.

**Breaking change:** `a..b` used to materialize an inclusive `int[]`. It is now
an exclusive `Range` value. Code that did `nums.Length` should use
`nums.Count()`, and `nums.ToArray()` when a real array is needed. `7..7` is now
empty.

Reference: `docs/CONTRACT_LANGUAGE.md` (Iteration, Ranges are values).

---

## Constructor-call shorthand

`TypeName(args)` is shorthand for `new TypeName(args)` for user contracts and
structs. Resolution happens after functions and lambdas, so an existing
callable with that name still wins.

```ct
<Derive(ToString)>
Contract Point {
    x: int;
    y: int;

    constructor(x: int, y: int) {
        this.x = x;
        this.y = y;
    }
}

let p = Point(3, 4);      // same as new Point(3, 4)
```

Derive generators emit both casing aliases so this composes nicely with
`<Derive(ToString)>`: `ToString`/`to_string`, `Equals`/`equals`,
`Duplicate`/`duplicate` (aliases only when absent).

Reference: `docs/ATTRIBUTES.md`, `docs/CONTRACT_LANGUAGE.md`.

---

## Attributes grow up

### Typed arguments

Attribute arguments are parsed into typed values - `string`, `int`, `long`,
`double`, `float`, `bool`, `null`, identifier - and checked against the matching
constructor parameter types, positionally and by name:

```ct
Contract Author : Attribute {
    constructor(name: string) { }
}

<Author("bob")>              // ok
<Author(42)>                 // error: expects 'string', got int
```

Named arguments use `Key: value` and may match constructor parameter names.
Generic C# attribute names with type args are looked up by their base name.

### More targets

Attributes can now be applied to contract and struct **fields**, **parameters**
and **indexers**, in addition to contracts, structs, enums, constructors and
functions:

```ct
<Serializable>
struct Point {
    <Range(0, 100)>
    x: int;
}

fn scale(<Positive> factor: int) -> int { return factor; }
```

Field and parameter attributes are carried through IR as synthetic
`__FieldAttribute` / `__ParameterAttribute` annotations and surfaced at runtime
by `Reflect.FieldAttributes(type, field)` and
`Reflect.ParameterAttributes(type, method, index)`. The parameter index is the
IR index, so instance methods include `this` at 0. They are hidden from
`Reflect.Attributes` / `MethodAttributes`.

### `<AttributeUsage>`

An attribute contract can constrain where and how often it is applied:

```ct
<AttributeUsage(Targets: "contract,function,field,parameter", AllowMultiple: true)>
Contract Marker : Attribute { ... }
```

`Targets` is a comma/space/pipe-separated list of `contract`, `struct`, `enum`,
`constructor`, `function`, `field`, `parameter`, `indexer`. `AllowMultiple`
defaults to `true`. Applying to a disallowed target, or applying a
non-repeatable attribute twice, is a compile error.

### Attributes survive compiled modules

Attributes declared in a compiled `.orbt`/`.oil` module are reconstructed in
consumers - type, constructor and method metadata, named args, field/parameter
attributes, generic parameters and `<CompileTime>` hooks - so validation,
runtime reflection and hook execution behave the same from source or a package.

Reference: `docs/ATTRIBUTES.md`.

---

## Compile-time attribute hooks

An attribute contract can run Contract code **inside the compiler** when it is
applied. Declare a zero-argument `static void` function with `<CompileTime>`:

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
        IO.Println(e.get_answer());   // 42
    }
}
```

Hooks run in the compiler's embedded ObjektRT VM after parse/link and before the
final analysis/codegen. Emitted source is spliced in, reparsed and re-analyzed
in a bounded fixpoint (up to 8 passes, 5,000,000 VM steps). Hook failures are
`CT5000`; hook diagnostics are `CT5001`-`CT5003`. At runtime `Compile.*` is a
no-op, so modules containing hook bodies still load.

The hook API lives in the reserved `__builtin.compile` module (used as
`Compile`): target identity and location, typed positional/named argument
getters, `Compile.Error/Warning/Info`, and
`Compile.EmitMember/EmitStatement/EmitDeclaration`.

Expanded source is available as `ProjectCompileResult.ExpandedSources` /
`OriginalSources` and can be written with `--generate-sources[=<dir>]` on
`ccl`, `ccl build` and `ccl check`. Diagnostics from generated code map back to
the original declaration line, and the LSP runs the same pipeline.

Reference: `docs/ATTRIBUTES.md` (Compile-Time Attribute Hooks).

---

## Target introspection

Hooks can inspect the declaration they run on: generic parameters, methods and
constructors.

- `Compile.TargetTypeParameterCount()`, `TargetTypeParameterName(i)`
- `Compile.TargetMethodCount()`, `TargetMethodName(i)`, `TargetMethodIsStatic(i)`,
  `TargetMethodReturnType(i)`, `TargetMethodParameterCount(i)`,
  `TargetMethodParameterName(i, p)`, `TargetMethodParameterType(i, p)`,
  `TargetMethodHasAttribute(i, name)`
- `Compile.TargetConstructorCount()`, `TargetConstructorParameterCount(i)`,
  `TargetConstructorParameterName(i, p)`, `TargetConstructorParameterType(i, p)`
- `Compile.TargetFieldCount()`, `TargetFieldName(i)`, `TargetFieldType(i)`,
  `TargetFieldIsStatic(i)`, `TargetFieldHasAttribute(i, name)`,
  `TargetFieldAttribute(i, name)`

Derive generators preserve generic type parameters in generated signatures, so
`Cell<T>` derives `equals(other: Cell<T>) -> bool`.

---

## Derive generators, written in Contract

`libs/ContractStdlib/src/Derive/Derive.ct` (namespace `ObjektRT.Derive`, project
`ObjektRT.Derive.ctproj`) ships derives implemented in Contract itself:

```ct
<Derive(ToString, Equatable, Duplicate)>
Contract Point {
    x: int;
    y: int;
    name: string;

    <Skip>
    internalId: int;

    constructor() { ... }
}
```

- `<Derive(ToString, Equatable, Duplicate, MathOps)>` composes generators. The
  single attributes `<ToString>`, `<Equatable>`, `<Duplicate>`, `<MathOps>` are
  equivalent.
- `ToString` generates `ToString()` plus a `to_string()` alias; `Equatable`
  generates `equals(other: T)` plus `Equals`; `Duplicate` generates
  `duplicate()` plus `Duplicate` (requires a parameterless constructor).
- `MathOps` generates field-wise `Add`/`Sub`/`Mul`/`Div`/`Neg`.
- `<Skip>` on a field excludes it from every derive.
- Trait contracts `HasToString`, `HasEquality`, `HasDuplicate` let a contract
  satisfy an interface with derived methods.
- `DeriveSupport` exposes the string-building helpers for writing your own
  derives with the `Compile.TargetField*` API.

`Vector2`/`Vector3` in ContractStdlib now use
`<Derive(ToString, Equatable, MathOps)>` instead of handwritten arithmetic.

---

## Convention-driven testing

`libs/ContractStdlib/src/Testing/Testing.ct` (project `ObjektRT.Testing.ctproj`)
gives a `[Fact]`-free test style:

```ct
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

`<TestSuite>` goes on the contract once; every `static`, zero-argument
`test_*` method is discovered automatically. The hook emits
`static fn run_tests() -> int` (passing-test count) and a generated `Main` when
the suite has none, so `ccl file.ct` runs the suite. `Assert` provides `True`,
`False`, `EqualI`, `EqualText`, `EqualB` and `Fail`, plus `Reset()` and
`FailureCount()` for custom runners.

---

## Assembly-link

Reference a real .NET assembly and call its public types directly by CLR name -
no hand-written `<ClrImport>` facade and no `[ClassBinding]` wrapper:

```ct
<AssemblyRef("System.Private.CoreLib")>
Contract CoreLib { }

Contract Program {
    static fn Main() {
        IO.Println(System.Math.Abs(-3.5));
        var sb = new System.Text.StringBuilder();
        sb.Append("hello");
        IO.Println(sb.Length);
    }
}
```

Enable it with any of:

- `--link <assembly|path>` (repeatable) on the CLI,
- `LinkAssemblies` in `contract.ctproj`,
- the `linkedAssemblies` parameter on `ContractCompiler.*` compile methods,
- `<AssemblyRef("Name")>` or `<AssemblyRef(Path: "foo.dll")>` in source.

Every public type, public static/instance method, field and property becomes
callable; constructors map to the CLR constructor, instance chaining works via
exported return types, and overload resolution prefers the call's arity.
Optional/default parameters and integer-to-enum coercion work too.

At runtime the assembly is registered with the CLR reflection resolver
(auto-registered from `@AssemblyRef` metadata on `ccl run`). A linked CLR type
never shadows a registered binding: when a real type's full name collides with
a `[ClassBinding]`/host module name, the binding keeps the name at both compile
time and runtime.

Reference: `docs/ASSEMBLY_LINK.md`.

---

## Inheriting assembly-linked bases

Contract component types can inherit an external base resolved through
assembly-link:

```ct
Contract Spin : ComponentBase {
    // ...
}
```

The facade's bodyless methods are not treated as pending abstract
requirements - they are ClrImport dispatch stubs, not obligations (same for
external interface parents). The base's public instance fields (`Name`,
`Active`, `Owner`, `Id`, `Description`, ...) are materialized as real fields on
the derived contract, so VM instances carry the state and the host can sync it.
Engine-style member chains such as
`this.Owner.GetOrAddTransform().RY = ...` work from Contract code.

---

## The `__builtin` namespace tree

The stdlib's reserved root is now a real namespace tree. Nothing is registered
outside `__builtin`:

- `__builtin.std.*` groups every module by its binding name -
  `__builtin.std.IO`, `__builtin.std.Math`, ...
- `__builtin.ObjektRT.Stdlib.*` mirrors the real CLR namespaces -
  `__builtin.ObjektRT.Stdlib.System.IO`,
  `__builtin.ObjektRT.Stdlib.Math.Numbers`, ...
- `import __builtin.std;` grants the short binding-name modules (`IO`, `Math`,
  ...).
- `import __builtin.ObjektRT.Stdlib.System;` grants the short names of one real
  namespace.
- `import __builtin;` makes both `std` and `ObjektRT` addressable, so dotted
  spines (`std.IO.Println(...)`, `ObjektRT.Stdlib.System.IO.Println(...)`)
  resolve.

**Breaking change:** the standalone `ObjektRT.Stdlib.*` registration is gone.
`import ObjektRT.Stdlib.System;` must be spelled
`import __builtin.ObjektRT.Stdlib.System;`. Fully-qualified spellings now
require the full path (`__builtin.std.IO.Println(...)`).

The compiled stdlib modules were also restructured into named sub-namespaces
served as accessors: `ObjektRT.std.Debugging` (`Logger`), `ObjektRT.std.Generics`
(`List`, `HashMap`, `option`, `Result`), `ObjektRT.std.Math` (`Math`),
`ObjektRT.std.VectorMath` (`Vector2`, `Vector3`), `ObjektRT.std.Memory`
(`ManagedPtr`), `ObjektRT.std.Security` (`Hash`, `Hmac`, `Random`, `Rng`, ...).
`import ObjektRT.std;` still brings in the whole tree.

---

## New stdlib surface

- `ObjektRT.std.Security`: SHA-256/SHA-512 hashing, HMAC-SHA256/SHA-512,
  CSPRNG bytes/salt/nonce and URL-safe base64 tokens, constant-time compare -
  pure `CLRImport` facades over `System.Security.Cryptography`.
- `Convert.ToUTF8Bytes` / `Convert.ToUTF8String` for string/`byte[]` UTF-8
  conversion.

---

## Tooling shipped alongside

These are not language features, but they land in the same release and are
worth knowing about:

- `ccl check [path] [--diagnostics text|json]` typechecks a project, solution
  or single file without emitting output.
- `ccl fmt [files...] [--check] [--tabs] [--tab-size N]` formats files or a
  project's `Sources` using the LSP formatter.
- `--diagnostics json` emits machine-readable diagnostics with stable category
  codes (`CT1001`/`CT1002` lexer, `CT2000` parser, `CT3000` semantic error,
  `CT4000` semantic warning) and end positions.
- `--generate-sources` writes post-hook expanded source.
- `ccl bindgen <assembly.dll> [asm2.dll ...]` generates binding facades from a
  .NET assembly (see `docs/BINDGEN.md`).
- `.coi` packages: `ccl pack`, `ccl install` auto-register a package's compiled
  namespaces and binding assemblies, so consumers just `import <pkg>;` (see
  `docs/COI_FORMAT.md`).
- `ccl pack <name.ctproj|dir>` builds and packs a project (or its solution)
  into one `.coi`; `ccl pack MyBindings --bind MyBindings.dll` packs
  bindings-only.
- Language server: compiles the project scope like `ccl build` (sources glob,
  `Main`, `LinkAssemblies`, `<AssemblyRef>`, packages, lib/exe), reuses
  unchanged ASTs across edits, and debounces keystrokes (completion latency from
  seconds to sub-second).
- Debugger: file-aware source maps, breakpoint snapping, paged stack/variables,
  member-chain `evaluate`, `variables` expansion of heap objects and arrays,
  and a DAP lifecycle that runs the guest only after `configurationDone`.
