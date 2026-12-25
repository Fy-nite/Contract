# Contract Overlay/Intermediate packages (`.coi`)

A `.coi` file is a ZIP archive that packages a compiled Contract library
(precompiled `.orbt` modules) together with everything needed to consume it: the
binding assemblies it requires, their transitive managed and native dependencies,
and metadata. It is Contract's equivalent of Java's `.jar` or .NET's `.nupkg`.

A `.coi` is a *binary* deliverable. It carries compiled module bytes, not a source
tree — a producer builds it from a `lib` Contract project, and a consumer installs
it with `ccl install` and imports it by namespace, with no `--bind` needed.

Two distribution modes are supported:

- **Install into a project.** `ccl install <name>` (or a local `.coi` path) links
  the package into `.purr/packages/<name>/` for one project.
- **Ship beside the compiler.** Installing into the global cache
  (`~/.purr/cache/<name>/<version>/`) makes a package available to every project
  on the machine, the way the stdlib ships with the runtime.

---

## Layout

```
OwnAudioSharp.coi
├── manifest.json                    # package metadata (required, at archive root)
├── lib/
│   ├── OwnAudioSharp.orbt           # compiled module (one or more)
│   └── OwnAudioSharp.Extra.orbt
└── bindings/                        # optional: .NET assemblies
    ├── OwnAudioSharp.Contract.dll   # the [ClassBinding] bridge
    ├── OwnAudioSharp.dll            # transitive managed dep
    ├── SomeDep.dll
    └── runtimes/
        ├── win-x64/native/ownaudio_ffi.dll
        └── linux-x64/native/libownaudio_ffi.so
```

- `manifest.json` must sit at the archive root. Everything else is placed relative
  to it.
- `lib/*` holds the precompiled modules that back the package's namespaces.
- `bindings/*` holds the managed assemblies (and nested `runtimes/<rid>/native`
  trees for native assets) that host-side bindings need. These are what make
  `--bind` unnecessary: consuming a `.coi` auto-registers every binding assembly
  it ships.

---

## Manifest (`manifest.json`)

```jsonc
{
  "name": "OwnAudioSharp",
  "version": "1.0.0",
  "type": "lib",

  // Modules to register as compiled references (import roots). Each is a
  // Compile to the namespace(s) they expose. Each path is a compiled module
  // (.orbt/.oil) inside the archive.
  "modules": [
    "lib/OwnAudioSharp.orbt",
    "lib/OwnAudioSharp.Extra.orbt"
  ],

  // Name-to-module mapping of the namespaces this package exposes, so `import
  // OwnAudioSharp;` resolves to the right compiled modules without guessing.
  // One namespace can span several modules (e.g. every ObjektRT.std sub-module),
  // so each value is an ARRAY; reading one imports the whole namespace tree
  // (Java `import pkg.*` style). A single string is still accepted for packages
  // written by older tooling.
  "namespaces": {
    "OwnAudioSharp": ["lib/OwnAudioSharp.orbt", "lib/OwnAudioSharp.Extra.orbt"]
  },

  // Managed assemblies to auto-register as binding assemblies. Every
  // [ClassBinding] type is registered on the runtime and made visible to the
  // compiler's analyzer. Paths are archive-relative.
  "bindings": [
    "bindings/OwnAudioSharp.Contract.dll"
  ],

  // Transitive .coi dependencies (name -> version range).
  "dependencies": {
    "ContractStdlib": "^1.0.0"
  }
}
```

### Field reference

| Field | Type | Required | Description |
|---|---|---|---|
| `name` | string | yes | Package name. Matches the archive stem by convention. |
| `version` | string | yes | Semver version of the package. |
| `type` | string | no | `"lib"` (default). Reserved for future `"exe"`. |
| `modules` | string[] | yes | Archive-relative compiled modules to link in. |
| `namespaces` | object | no | Maps an imported namespace to one or more module paths (string or string[]) inside the archive; each value's modules all load on one `import`. |
| `bindings` | string[] | no | Archive-relative managed assemblies to auto-register. |
| `dependencies` | object | no | Transitive `.coi` dependencies (name → version range). |

---

## Producing a `.coi`

### `ccl pack <project> [-o out.coi]`

Given a `lib` `contract.ctproj` (or a source `.ct` file), `ccl pack`:

1. Compiles the project's sources to `.orbt` bytes (existing
   `CompileFileToBinary` path).
2. Writes `manifest.json` with `modules`, `namespaces` (derived from the project's
   `Namespace` field), and `bindings`.
3. Collects the binding assemblies to ship:
   - the project's explicitly declared binding DLLs (a `BindAssemblies`-style field
     or CLI `--bind` inputs),
   - every DLL in those assemblies' directories (their transitive managed deps),
   - native assets from `runtimes/<rid>/native` trees — the same flattening the
     bundler already does in `BundleDriver`.
4. Zips `manifest.json` + `lib/*` + `bindings/*` into `out.coi`.

When `<project>` is a **solution** ctproj (one with a `Projects` array), `ccl pack`
builds every sub-project in dependency order and packs each produced `.orbt` into a
single archive. The `namespaces` map is then derived per sub-project from its
`Namespace` field (falling back to the project name), so all the solution's
namespaces resolve from one installed package. Each module is also mapped to every
dotted ancestor prefix of its namespace, so `import ObjektRT.std;` aggregates the
whole compiled package tree (every module under `ObjektRT.std.*` loads on that one
import). The import resolver likewise aggregates registered compiled sub-namespaces
when resolving an import, so older/hand-built manifests that list each namespace
explicitly behave the same.

The result is a self-contained artifact: a consumer needs only the one file.

### Bindings-only packages

`ccl pack` also accepts a package with **no modules** when `--bind`
assemblies are given — for distributing binding assemblies alone (a host's
`[ClassBinding]` bridges, with no compiled module to import):

```bash
ccl pack MyBindings --bind path/to/MyBindings.dll -o mybindings.coi
```

The manifest then has an empty `modules` list and only `bindings`.

### Facade packages via `ccl bindgen`

`ccl bindgen <assembly.dll> --coi out.coi [--bind dll]...` produces a
`.coi` whose `lib/` holds one compiled *facade module per namespace*
(Contract `<ClrImport>` declarations generated from the assembly's public
surface) and whose `bindings/` holds the assembly itself — so installing it
registers the bindings **and** exposes the assembly's types under their real
namespaces (`import V12.Core;` loads the `V12.Core.*` subtree; the manifest
maps every declared namespace plus its ancestor prefixes). See
[BINDGEN.md](BINDGEN.md).

---

## Consuming a `.coi`

### `ccl install <name>` / `ccl install path/to/pkg.coi`

Installs (extracts) the archive into `.purr/packages/<name>/`, preserving the
`lib/` and `bindings/` trees, and records the dependency. A package installed from
the registry is also cached in the global `~/.purr/cache/<name>/<version>/`.

### In a project: `contract.ctproj`



The manifest namespace map is advisory: at install time the resolver also reads
each compiled module's declared type namespaces and registers them, so older
packages and project-level broad namespaces still resolve sub-namespace imports
such as `ObjektRT.std.Generics` / `ObjektRT.std.Memory`.

### At compile / run / bundle time

When a package is installed, the compiler and runtime auto-wire it:

1. **Import resolution.** The archive's `lib/` directory is added to the compiler's
   import search roots (alongside the existing `.purr/packages/*` roots), and the
   `namespaces` map is indexed so `import OwnAudioSharp;` resolves to the correct
   module.
2. **Binding registration.** Every assembly listed in the package's `bindings` is
   loaded via `Assembly.LoadFrom` and registered through
   `Runtime.RegisterBindingAssembly` — the same path `--bind` uses, but automatic.
   This happens at compile time (so `[ClassBinding]` validation succeeds) and at
   run/bundle time (so calls resolve).
3. **Native assets.** `bindings/runtimes/<rid>/native/*` are flattened next to the
   output so P/Invoke finds them without a `deps.json`, exactly as the bundler
   does.
4. **Transitive deps.** The manifest's `dependencies` are recursively resolved and
   installed, mirroring how `NuGetResolver` walks `.nuspec`.

Because registration is fully automatic, a consumer never passes `--bind`
explicitly — the package carries everything it needs.

---

## Language server

The LSP opens the workspace's `contract.ctproj` (from `InitializeParams.RootUri`/
`RootPath`), reads its package `Dependencies`, and:

- registers each installed package's binding assemblies (`RegisterBindingAssembly`),
- adds each package's `lib/` to its `ProgramLoader.ExtraSearchRoots` so namespace
  imports resolve,
- preloads NuGet assemblies the project declares.

This mirrors the CLI's `CompilerDriver` behavior, which the LSP's `ProgramLoader`
does not currently share.

---

## Notes

- A `.coi` is a normal ZIP archive and can be inspected with any zip tool.
- Modules inside a `.coi` are *precompiled*: they resolve as DLL-style includes via
  `CompiledReferenceLoader` (`.orbt`/`.oil`), so no source is shipped. This keeps
  the artifact a library, not a source tree, and lets shadow/native binding
  modules carry their host-side contracts in compiled form.
- The `bindings/` tree may embed a NuGet-restored layout; the consumer does not
  need NuGet to use the package because the assemblies ship inside the archive.
