# Language & Compiler Feature Requests

These are features that the language itself (not just the stdlib) is missing.

Already shipped (kept here as a record, do not re-file): `<<` and `|` shifts/bitwise,
`is`, `as`, `??`, `try`/`catch`/`finally`, `for` over `List`/`Dict`/any enumerator,
string `switch`, and `for (k, v in dict)` unpacking.

---

## [Compiler] Add `&` (bitwise AND) operator

The lexer/parser rejects `&` in expressions (`Expected ')' after arguments`).

```
var mask: int = flags & 0b0011;
```

---

## [Compiler] Add `^` (bitwise XOR) operator

The lexer rejects `^` (`Unexpected character: ^`).

```
var flipped: int = flags ^ 0b0101;
```

---

## [Compiler] Add `~` (bitwise NOT) operator

The lexer rejects `~` (`Unexpected character: ~`).

```
var y: int = ~x;   // -1 when x == 0
```

---

## [Compiler] `>>` parses but emits nothing

`x >> 1` compiles and then produces a garbage value (`obj(1)` for `6 >> 1`
instead of `3`): the parser accepts it, but `IRCodeGenerator` has no `Shr`
case and `AstToModelConverter` has no text-IR mapping for the opcode
(`Shr` is in the known-unmapped set of `ObjektRT.Core`). Wire it through
codegen → `.oil` → model, or reject it in the parser until then.

```
var h: int = x >> 1;
```
