# Contract: experience, tooling and extensibility ideas

Status: discussion notes (not a committed plan). Collected from a review of
the language from a new-user perspective, plus the follow-up conversation.
Each section has the idea, the motivation, a rough sketch, and open questions
to talk through.

Corrections to earlier assumptions from that review:

- `var` is mutable and `let` is immutable. That part is fine; the docs just
  need to stop contradicting it (one line in `CONTRACT_LANGUAGE.md` says they
  are aliases and mutability is usage-decided).
- The duplicate constructs (procedural `for` vs functional iteration, `switch`
  vs `match`, etc.) are deliberate: Contract supports both a procedural/OOP
  style and a functional style. The goal is therefore not to delete forms but
  to make both styles easy to discover and explain where each one lives
  (`libs/ContractStdlib` is the reference for the functional style, the
  examples/tests for the rest).
- Design-by-contract is already implemented in the working tree
  (`requires` / `ensures` / `invariant` in the lexer, parser, semantic
  analyzer and IR codegen), it is just uncommitted and undocumented in the
  language reference. Section 8 below treats it as "document and polish",
  not "build".

---

## 1. First five minutes (onboarding)

**Problem.** The V12 project template's `scripts/Main.ct` imports `V12.Core`
and `V12.Basic`, but those facades only exist after running
`tools/pack-v12-contract-bindings.ps1` and `ccl install` for two generated
packages. A fresh project fails to compile before the user has written a line.

**Ideas.**

- One command path that creates and provisions a V12 project end to end
  (`vcsdk new` or `ccl new --v12`) so packages land automatically.
- Bundle the generated `.coi` files with the SDK or have the first build fetch
  or generate them, with a message that says exactly what is happening.
- `ccl doctor`: checks the CLI version, project settings, installed packages,
  renderer slot and reports what is missing with the command to fix it.
- `ccl new` should offer `console` (plain, no engine) and `v12` (engine game)
  templates, and the console template should compile and run with zero
  external packages.

**Open questions.** Where should the V12 packages live for distribution:
checked in under the SDK, generated on first build, or a local registry?

---

## 2. Two styles, one map

**Problem.** A new user sees `for x in xs` and `for x : xs`, `switch` and
`match`, pipes and plain calls, `var` and `let`, and cannot tell which form
belongs to which paradigm or which one the project prefers.

**Ideas.**

- Split the language reference clearly into "Procedural / OOP style" and
  "Functional style" sections, plus a short comparison table for the pairs
  (same job, two spellings).
- Link `libs/ContractStdlib` and `examples/FunctionalShowcase.ct` from the
  main README as the canonical functional examples. Link the tutorials too;
  they exist but are not surfaced.
- A one-page "Coming from C# / Python / Rust" page mapping expected idioms to
  Contract.
- Clarify `var`/`let` in one place and fix the contradicting line.
- Archive the stale docs (`LANGUAGE_SPEC_v1.md`, `LANGUAGE_PLAN.md`) which
  describe an old C compiler and a nearley parser plan; keep one canonical
  reference (`CONTRACT_LANGUAGE.md`).
- Update `FEATURE_PROPOSALS.md` status markers (for example null-safe
  operators are described as unshipped while the changelog shows `?.` and
  `as` work).

---

## 3. A test story for user code

**Problem.** `ccl --test` runs the compiler's own suite. There is no
first-class way for a user to write and run tests for their own `.ct` code.

**Idea.**

- `<Test>` attribute on functions (possibly `<Test("name")>`, optional
  `<Setup>`/`<Teardown>`).
- `ccl test [path]` discovers attributed functions, runs them in-process,
  reports pass/fail with file/line and the failed assertion, exit code
  non-zero on failure, `--filter` to run a subset.
- Simple assertion helpers in a prelude or stdlib module
  (`Assert.Equal(actual, expected)`, `Assert.True(cond)`), with good messages.
- Later: `<Property>` + random generation from parameter types, shrinking via
  choice points (already sketched as §28 in `FEATURE_PROPOSALS.md`).

**Open questions.** Where do test projects live (same project, separate
`tests/` glob in `contract.ctproj`)? Should `ccl build` exclude test sources?

---

## 4. Runtime errors that speak Contract

**Problem.** The most common runtime failure class is a VM-level message such
as `Native method ... not found` or `Unresolved field ...`. A newcomer cannot
tell which line of their `.ct` caused it.

**Ideas.**

- Source-mapped stack traces: on a runtime fault print the Contract method,
  file, line and column of each frame, then the VM detail underneath.
- Attach source spans to call sites and field/member accesses when emitting
  IR; the VM already owns frames and instruction pointers.
- A `--trace` / `--debug` CLI switch for verbose execution (calls, branches)
  and for keeping the faulty value readable.
- Friendlier wrappers for the common host-dispatch errors (say which facade
  type and member name were involved, and what the receiver actually held).

**Found while testing lambda caching (not yet fixed).** Locals declared in a
contract constructor are not registered in the method's local table:
`MethodBuilder.Local` only adds to `_method?.Locals`, and `ConstructorNode`
has no `Locals` list. So `let x = 5;` inside a constructor emits `stloc x`
with no `local x` declaration; at runtime the slot resolves to a stale or
out-of-range index (`local N out of range`, or reads back as nil). Fix:
give `ConstructorNode` a locals list, make `MethodBuilder.Local` populate it,
and serialize/resolve constructor locals like method locals.

---

## 5. REPL / scratchpad

**Problem.** Trying a `String.Split` or a `List.Map` requires a file with
`import __builtin.std;` and `Contract Program { static fn Main() { ... } }`
plus a compile cycle. High ceremony for exploratory use.

**Idea.** `ccl repl` (and/or `ccl scratch file.ct` that re-runs on save).

- Session keeps declarations (contracts, functions) across entries, evaluates
  expressions and prints values, `:load file.ct` imports a file,
  `:type expr` or `:doc Name`.
- Because the compiler and VM are already in-process, this is mostly a small
  driver around compile + execute, with a persistent module per session.
- The same watch-loop for a whole project (`ccl watch`) gives "save, see
  result" for console apps.

**Open questions.** How do top-level statements in a REPL map onto Contracts
(synthetic session contract)? Should the REPL be line-at-a-time or accept
multi-line blocks with a continuation prompt?

---

## 6. Generators / `yield`

**Idea.** `fn` bodies that can suspend and resume:

```ct
fn fib() yields int {
    var a = 0; var b = 1;
    while (true) {
        yield a;
        let next = a + b; a = b; b = next;
    }
}
for n in fib() { if (n > 100) break; IO.Println(n); }
```

- Compiles to a resumable frame: locals hoisted into a heap object, resume
  restores pc and spills. The delegate/closure machinery already models the
  object side; the VM needs a "park frame" operation (or the codegen does it
  manually with a step method).
- Useful for game scripting: sequences, cutscenes, AI state steps, lazy
  collections, coroutine-style timers.

**Open questions.** Does `yield` only apply to functions returning an
iterator contract, or should the yield type also feed `for-in` protocol
(`GetEnumerator`/`MoveNext`/`Current`) so it interops with existing
iteration? Cancellation and exceptions thrown into a suspended generator?

---

## 7. Comptime, quote/eval, and a compiler that extends itself

This is the part to dig into. Three layers, from small to large.

### 7a. Comptime (compile-time evaluation)

**First slice shipped:** compile-time attribute hooks (`<CompileTime>` on
attribute contracts, run in the compiler's embedded VM via the reserved
`__builtin.compile` module; `EmitMember`/`EmitStatement`/`EmitDeclaration`
inject source into a bounded fixpoint; `--generate-sources` emits the expanded
source). General `comptime fn`/`comptime` blocks remain future work.

Evaluate marked functions at compile time and use the results during
compilation.

- `comptime fn` (or `<Comptime>`) functions are ordinary Contract functions
  run by the compiler (in-process VM) and results are constants in IR.
- `const` declarations initialized by comptime calls (`const SIZE =
  comptime computeSize();`), then usable in array sizes, match, etc.
- Comptime blocks inside functions for generated setup code, and optionally
  comptime parameters for specialization.
- Builds on what is already there: generics materialization already
  specializes types at compile time, and the compiler can host a VM instance.

**Open questions.** Sandboxed VM context for comptime code (no IO, bounded
time and memory)? Errors inside comptime surfaced as compile errors with the
comptime stack? Which values can cross the boundary (primitives, strings,
structs, arrays)?

### 7b. Quote / eval (homoiconicity)

Expose the compiler's AST as a Contract type, so Contract code can build and
inspect syntax at compile time.

```ct
let ast = quote(x + 1);
let two = eval(ast, env);
```

- `quote` first (pure data), `eval` second (invokes the embedded compiler),
  macros third (comptime functions over quoted ASTs).
- Feeds 7a: a comptime function can return an AST fragment that is spliced
  into the caller.

### 7c. Extensible compiler: do the late stages in Contract

The bigger idea: the compiler stops at a well-defined boundary and the rest
runs as Contract code inside the compiler.

- Front end stays C#/.NET and stable: lexer, parser, name resolution, typing
  in the compiled binary.
- A plugin/macro phase boundary where compiler-provided types (AST nodes,
  symbol table, type system queries, IR builder) are handed to Contract code.
- Compiler extensions are `.ct` modules (packaged as `.coi`) loaded by `ccl`
  and the LSP. They can:
  - register a macro over existing syntax (for example an attribute that
    generates a contract's boilerplate, or a desugaring pass),
  - or define new syntax forms that parse to an AST the compiler then checks
    and lowers,
  - or transform the AST/IR before codegen (like Roslyn source generators or
    a metaLama-style build hook).
- Because the compiler already exposes an IR builder and AST types in
  `ObjektRT.std` / `ObjektRT.Core` Contract modules, the surfaces exist in
  spirit; the missing pieces are stable interfaces and a host boundary that
  invokes them.

**Design constraints to agree on.**

- Determinism and reproducibility: a build must be a pure function of sources
  and declared compiler-extension versions.
- Diagnostics from extensions carry source spans, so LSP red squiggles and
  `--diagnostics json` work unchanged.
- Versioning: extensions declare the compiler API version they target.
- Bootstrap/stability rule: the C# compiler can always compile without
  extensions; extensions are additive and opt-in per project
  (`contract.ctproj` lists enabled passes/plugins).
- Performance: extension passes run compiled (see section 10); no interpreter
  re-parsing of the whole program unless the pass needs it.
- Latency budget: extension passes should not make typing in the editor slow.
  The LSP currently debounces and serializes project compiles; a pass that
  re-runs on every keystroke must be incremental or cached by content hash.

**Open questions.** Which phase is the first hook: macro expansion right
after parsing (before semantic analysis) or lowering after analysis? Can an
extension add new tokens/keywords, or only desugar existing syntax? Do
extensions need to run in the LSP too (yes, ideally, from the same package)?

---

## 8. Design-by-contract: finish and document what exists

The working tree already implements `requires`, `ensures` and `invariant`
(lexer keywords, parser clauses, semantic analysis, IR checks at function,
constructor and field-write boundaries). Remaining work is mostly polish:

- Document them in `CONTRACT_LANGUAGE.md` and add tests under
  `tests/success` and `tests/failure` (violation paths).
- Stable violation format: contract type, method, clause text and source
  line, plus argument values. A structured code (for example `CT5001`) so
  tests can assert on it.
- Build-type switch: always on, off in release, or opt-in per project.
- `old(...)` expressions for postconditions and `result` (already present in
  codegen), documented with examples.
- Commit the work (it is currently only in the working tree).

This is the language living up to its name; once documented it is a
signature feature.

---

## 9. Hot reload that keeps state, and crash rewind

**Hot reload for console projects.** `ContractGamepack` already watches
source files, keeps the previous module on a failed compile and re-runs.
Bring the same loop to `ccl watch project.ctproj` / `ccl watch app.ct`:
rebuild and restart on save, preserve the last good module on failure.

**Crash rewind.** The interpreter owns the heap, value stack and frames, so
snapshots are nearly free to take.

- `GC.Checkpoint()` / `GC.Rewind(handle)` (already sketched as §20 in
  `FEATURE_PROPOSALS.md`) for manual checkpoints.
- A ring buffer of recent snapshots per frame in a debug/host mode, with a
  "rewind N frames before the fault" dump. Diffing two snapshots could show
  which field or binding changed before the failure.
- Pairs well with game development: catch the frame before a collision or
  physics blowup and inspect the state.

**Open questions.** Cost of copy-on-write or full heap snapshots at game
frame rates; snapshot cadence (every N ticks, or only on notable events).

---

## 10. Performance and the path to compiled extensions

Observation from use: execution speed is already close to .NET in practice.

Ideas around that:

- Cache non-capturing lambdas (implemented). `GenerateLambdaValue` now emits
  a lazily-initialized static field `__lambda_cache_N` on the hosting
  contract/Global class per non-capturing lambda site and reuses that delegate
  instead of emitting `newobj Delegate` at every evaluation (e.g.
  `List.Map(xs, fun x -> x * 2)` in a loop allocates once). Capturing lambdas
  and lambdas inside generic contracts (materialized per instantiation) keep
  the per-evaluation allocation. Next step: avoid per-creation delegate
  allocation for capturing lambdas too (intern by target + display identity,
  or let the VM cache method-bound delegate handles).
- Keep a small benchmark suite in-repo (call-heavy, allocation-heavy, object
  graph, collection iteration, native interop) so perf claims are measured
  and regressions are caught in CI.
- Document what is fast today (VM dispatch, specialization/materialized
  generics, delegate invocation) and what is not yet (threads, heap locking,
  reflection).
- Native path for extensions and hot code: keep the stable compiler core in
  C#/.NET, and provide a way to compile selected Contract modules ahead of
  time to .NET IL (or via the existing assembly-link/ClrImport bridge) so
  compiler extensions and hot library code run at JIT speed inside `ccl`.
  This is the "promote a pass from Contract to .NET without rewriting it"
  story: same source, two execution targets (VM for portability/dev, IL for
  host speed).
- A tiered model: interpreted first for fast startup, promote hot functions
  to compiled .NET IL when a threshold is reached.

**Open questions.** Is ahead-of-time Contract-to-IL generation in scope for
the VM itself, or only as a host/compiler optimization? What is the source
of truth for semantics when the two paths disagree (differential tests)?

---

## Suggested order for discussion

1. First five minutes (template + doctor) - unblocks every new user.
2. Docs map for the two styles + fix `var`/`let` and stale docs - cheap, high
   perceived quality.
3. Commit, document and test design-by-contract - already built, large
   signature value.
4. User-facing `ccl test` with `<Test>` - daily quality of life.
5. Source-mapped runtime errors - turns the worst moments into understandable
   ones.
6. REPL / watch mode - exploratory workflow.
7. Generators (`yield`).
8. Comptime, quote/eval, extensible compiler - largest, most novel; worth
   designing carefully with the bootstrap/stability constraints above.
9. Crash rewind and AOT/tiering - ambitious, fits the VM's ownership of state.
