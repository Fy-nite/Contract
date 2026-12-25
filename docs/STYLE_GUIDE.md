# Contract Style Guide

Contract carries two programming styles in one language: a **procedural / OOP
style** close to C# and a **functional style** close to F#. Both compile to
the same Contracts, the same VM and the same project; you do not cross a
project, assembly or package boundary to switch styles. This guide explains
which constructs belong to which style, how to mix them without making a
codebase hard to read, and the handful of semantics worth knowing before you
write either.

This guide is a convention, not a compiler rule. Nothing here is enforced
unless noted.

## The two styles at a glance

| Job | Procedural / OOP style | Functional style |
|-----|------------------------|------------------|
| Bind a value | `var x = 5;` (mutable) | `let x = 5;` (immutable) |
| Repeat work | `while`, `for (i = 0; i < n; i++)`, `for (x in xs)` | `for (x in xs)` over a collection, recursion, `List_n.Map` / `Filter` / `Reduce`, pipes |
| Branch with a value | `if` / `else` statements, `switch` | `if (cond) { a } else { b }`, `match (x) { ... }` expressions |
| Model data | `Contract` with fields, constructors, inheritance, bodyless interface contracts | `struct`, `enum`, `type` sum types, `match` destructuring |
| Reuse behaviour | methods, instance state, polymorphism | functions, lambdas `fun x -> ...`, closures, `Delegate<T>`, higher-order functions |
| Chain transformations | local variables and calls | `x \|> f \|> g`, `List_n.Map`, `List_n.Filter` |
| Collections | `List<T>`, `Dict<K, V>`, arrays with index loops | the same types plus `Option<T>`, `Result<T, E>`, `Enumerable`, `List_n.Map/Filter/Reduce` |
| Optional / failure | `null`, `?.`, `??`, `try` / `catch` | `Option<T>`, `Result<T, E>`, `match` |

Neither column is "advanced" or "legacy". Both are first-class. The standard
library in `libs/ContractStdlib` is written in Contract itself and is the
reference for the functional style: read `Generics/Option.ct`,
`Generics/Result.ct`, `Generics/Enumerable.ct` and `Generics/List.ct`.
`examples/FunctionalShowcase.ct` and `examples/DataPipeline.ct` show the
functional style end to end; `examples/OOPShowcase.ct` and the tutorials show
the procedural style.

## Rule of thumb: functional core, procedural shell

The most readable mixed codebases keep the two styles on separate layers:

- **Core logic** (rules, transformations, state transitions, validation,
  pricing, spawn tables) is small pure functions over immutable values:
  `let`, `struct` / sum types, `match`, pipes. Easy to test, easy to reason
  about, no hidden state.
- **Shell** (engine setup, game loop, IO, component wiring, callbacks,
  performance-critical inner loops) is procedural: `var`, loops, mutable
  fields, `Contract` components, `for` loops with indices when hot.

A pure core function can be called from procedural code with no ceremony, and
a procedural helper can be called from inside a pipe or a `match` arm. Let
the boundary be at function level, not file level.

```ct
// Functional core: pure, immutable, easy to test.
type OrderState {
    Draft
  | Placed(total: int)
  | Cancelled(reason: string)
}

fn describe(s: OrderState) -> string {
    return match (s) {
        Draft => "not placed yet",
        Placed(total) => "placed: {total}",
        Cancelled(reason) => "cancelled: {reason}"
    };
}

// Procedural shell: mutable loop, IO, engine calls.
static fn Main() {
    var states: OrderState[] = [OrderState.Draft, OrderState.Placed(42)];
    for (s in states) {
        IO.Println(describe(s));
    }
}
```

## Mixing rules that keep a file readable

1. **Do not translate line by line.** If a function is written functionally,
   use expressions (`match`, `if` expressions, pipes, `List_n.Map`). If it is
   procedural, use statements (`for`, `switch`, `var`). A `match` used as a
   statement with no value is fine, but if the whole function is procedural,
   `switch` reads more naturally; if the whole function is a pipeline, keep
   it a pipeline to the end.
2. **Small lambdas.** A lambda passed to `List_n.Map` should be one expression.
   A lambda that needs several statements is a named `fn` with a call site;
   name it and call it.
3. **`let` by default, `var` when you actually reassign.** In mixed teams this
   makes the mutable surface visible at a glance. Procedural loops can still
   use `var` freely.
4. **Immutability is a convention, not a guarantee of purity.** `let` stops
   reassignment of the binding, not mutation through a reference. Objects and
   fields can still change. See "Closures capture by reference" below.
5. **Name with intent, not with a paradigm suffix.** Prefer `TotalPrice(order)`
   over `totalPriceFunctional(order)` or `calcTotalProc(order)`.
6. **Do not mix styles inside one expression.** A pipe stage that mutates a
   field, or a procedural loop whose body is one giant `match` expression, is
   harder to read than either style alone.

## Semantics worth knowing in both styles

### `var` vs `let`

- `var` declares a mutable binding. Reassignment (`x = 1`, `x += 1`) is
  allowed.
- `let` declares an immutable binding. Assigning to it is a compile error:
  `Cannot assign to 'let' variable 'x' — it is immutable. Use 'var' instead.`
- A contract-scope `let` whose initializer is not a lambda declares a
  **compile-time constant** (`const` is the explicit spelling). Its
  initializer must fold at compile time; assigning to it is an error.

### Closures capture by reference

This surprises functional programmers most often. A lambda that references a
local of the enclosing function shares that variable with the enclosing
function and with every other lambda created there (C#-style display class,
not F# copy-by-value). Writes are visible everywhere that captured it.

```ct
var n = 0;
let bump = fun -> { n += 1; };
let peek = fun -> { IO.Println(n); };
bump();
peek();          // 1
IO.Println(n);   // 1
```

If you want a snapshot value in functional code, copy it into an immutable
binding first:

```ct
let snapshot = n;
let read = fun -> IO.Println(snapshot);
```

### Pipes and higher-order functions

- `x |> f` passes `x` as the first argument to `f`. `x |> f(a)` becomes
  `f(x, a)`: the piped value is inserted first, the written arguments follow.
- `|>` is not `|`; a bare `|` is bitwise OR (and also the or-pattern separator
  inside `match`).
- Function values use the bare function type `(int) -> int` or
  `Delegate<(int) -> int>` interchangeably.

### Sum types and `match`

- `type Name { Variant(fields) | Other }` declares a sum type whose variants
  are checked exhaustively by `match`. If you add a variant, every match that
  lacks a wildcard `_` arm fails to compile at the missing case; that is the
  point, and it is safe because the type system checks it.
- `match (x) { pattern => expression, ... }` is an expression. A `match`
  used as a statement should probably be a `switch` unless you are matching
  on a sum type, which only `match` can destructure.

### Performance

- `xs |> List_n.Map(f) |> List_n.Filter(g)` allocates an intermediate list per
  stage. Fine for business logic and UI data; for per-frame work on large
  collections prefer a single procedural loop or, once generators land, a
  lazy sequence.
- A non-capturing lambda (`fun x -> x + 1`) needs no closure. Its delegate is
  cached in a static field per evaluation site, so repeated evaluation (for
  example inside a loop) reuses one delegate object. Capturing lambdas still
  allocate a delegate per creation; avoid capturing variables in lambdas
  called in hot loops.
- Tail calls are not guaranteed by the VM yet. Deep functional recursion can
  overflow the VM stack; use a loop when the input size is unbounded.

## Naming and formatting

- Contract / struct / enum / sum type names, and public members, use
  `PascalCase`: `Contract OrderState`, `List_n.Map`, `IO.Println`,
  `String.ToUpper`.
- Locals and parameters use `lowerCamelCase` or plain lowercase: `order`,
  `maxCount`, `s`.
- Builtin modules are imported explicitly: `import __builtin.std;` grants the
  short names `IO`, `Math`, `String`, `List`, `Dict`, `Option`, ... nothing is
  implicitly global.
- Run `ccl fmt` (and `ccl fmt --check` in CI) so both styles share one
  indentation and brace layout.

## Coming from another language

| If you think in... | Start with |
|--------------------|-----------|
| C# | `Contract` as class/namespace, `var`/`let`, `for`, `switch`, `try/catch`. Add `match` + sum types when a value has a closed set of cases. |
| F# / Haskell | `let`, `fun`, `|>`, `match`, `struct` / `type` sum types, `Option`/`Result`, `List_n.Map/Filter/Reduce`. Use `Contract` + `var` only at the shell. Note by-reference closure capture, and that there is no implicit currying: partially apply by writing a lambda or `x |> f(a)`. |
| Rust | `let` immutable / `var` mutable (instead of `mut`), `match` + sum types, `Result`. No borrow checker: objects are managed on the VM heap. |
| Python | `var`/`let` are explicit, everything is statically typed, `for (x in xs)` iterates ranges and collections. Strings interpolate with `{name}` (single identifier). |
