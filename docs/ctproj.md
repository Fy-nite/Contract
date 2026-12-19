# The `contract.ctproj` File Format

The `contract.ctproj` file is the project settings file for the Contract programming language. It lives at the root of a Contract project directory and describes how to build the sources in that folder. A project can be an **executable** (requires a `Main` entry point) or a **library** (no entry point; the compiled module is included by other projects). A project with a `Projects` array acts as a **solution**, coordinating the build of multiple sub-projects.

## Format

- **Filename**: Always `contract.ctproj`
- **Format**: JSON (loosened)
- **Comments**: `//` comments are allowed and ignored
- **Trailing commas**: Allowed
- **Property names**: Case-insensitive

## Fields

All fields are optional. Fields without a default are `null` when omitted.

### `Name`

| | |
|---|---|
| **Type** | `string` |
| **Default** | `"app"` |
| **Description** | Project name. Set to the folder name by default during `ccl new`. |

### `Type`

| | |
|---|---|
| **Type** | `string` |
| **Default** | `"exe"` |
| **Allowed values** | `"exe"` or `"lib"` (case-insensitive) |
| **Description** | Determines build behavior. `"exe"` produces an executable binary (`.orbt`); `"lib"` produces a library module (`.oil`). |

### `Main`

| | |
|---|---|
| **Type** | `string` |
| **Default** | `"src/main.ct"` |
| **Description** | Main source file, relative to the project root. This is the entry point compiled by the compiler. Required for `"exe"` projects. Optional for `"lib"` projects that have a `Sources` array. |

### `Namespace`

| | |
|---|---|
| **Type** | `string \| null` |
| **Default** | `null` |
| **Description** | Namespace applied to new files created by `ccl new`. When `null`, `ccl new` falls back to the lowercased project name. Not used during compilation. |

### `Output`

| | |
|---|---|
| **Type** | `string` |
| **Default** | `"bin"` |
| **Description** | Output directory for compiled modules, relative to the project root. |

### `Version`

| | |
|---|---|
| **Type** | `string \| null` |
| **Default** | `null` (`ccl new` sets it to `"0.1.0"`) |
| **Description** | Semver version string (e.g. `"1.0.0"`). Package metadata for the Purr registry. |

### `Author`

| | |
|---|---|
| **Type** | `string \| null` |
| **Default** | `null` |
| **Description** | Package author name. Metadata for the Purr registry. |

### `Description`

| | |
|---|---|
| **Type** | `string \| null` |
| **Default** | `null` (`ccl new` sets it to `"A Contract application"` or `"A Contract library"`) |
| **Description** | Short description of the project. Metadata for the Purr registry. |

### `License`

| | |
|---|---|
| **Type** | `string \| null` |
| **Default** | `null` |
| **Description** | License identifier (e.g. `"MIT"`, `"GPL-3.0"`). Should be a SPDX identifier. Metadata for the Purr registry. |

### `Tags`

| | |
|---|---|
| **Type** | `string[] \| null` |
| **Default** | `null` (`ccl new` sets it to `["application"]` or `["library"]`) |
| **Description** | Tags for Purr registry search (e.g. `["library", "gui"]`). |

### `Dependencies`

| | |
|---|---|
| **Type** | `PackageDependency[] \| null` |
| **Default** | `null` |
| **Description** | Package dependencies from the Purr registry. Add with `ccl install <pkg>`, remove with `ccl remove <pkg>`. |

Each entry is a `PackageDependency` object:

#### `PackageDependency`

| Field | Type | Default | Description |
|---|---|---|---|
| `Name` | `string` | `""` | Package name on the Purr registry (e.g. `"ObjektRT"`). |
| `Version` | `string` | `"*"` | Semver version range. `"*"` or empty string means latest. |

### `NuGetDependencies`

| | |
|---|---|
| **Type** | `NuGetDependency[] \| null` |
| **Default** | `null` |
| **Description** | NuGet package dependencies. Each entry is restored during `ccl restore` (and automatically before `ccl build`/`ccl check` when anything is missing) into the global cache `$(PURR_HOME)/nuget/` and the project-local `.purr/nuget/` directory. Transitive dependencies are resolved from each package's `.nuspec`, including dependency-only metapackages such as `Finite.V12.All`. |

Package lookup order:

1. **Local feeds**: `$(PURR_HOME)/packages` (where `vcsdk sync` and `tools/pack-purr.ps1` publish `Finite.V12.*`), plus local directory sources from any `nuget.config` above the project or user-level NuGet config.
2. **Local caches**: `$(PURR_HOME)/nuget` and the NuGet global packages folder (`NUGET_PACKAGES`, else `~/.nuget/packages`).
3. **nuget.org** v3 flat-container as the online fallback.

Restored managed assemblies are part of the project's reference set automatically:

- `[ClassBinding]` modules (e.g. `V12.World`, `V12.Log` from `Finite.V12.Bindings`) are registered without `--bind`.
- `<ClrImport>` resolves types from restored assemblies without `Path:`, and a `Path:` naming a restored assembly resolves by simple file name even when it is not next to the script.
- `LinkAssemblies` simple names (e.g. `"V12"`, `"V12.Basic"`, `"V12.Paper"`) and `<AssemblyRef("Name")>` resolve from restored assemblies, so the NuGet metapackage can supply every CLR type used by a project.
- No hand-copied DLLs in `bin/` or `obj/` are needed for compilation.

Each entry is a `NuGetDependency` object:

#### `NuGetDependency`

| Field | Type | Default | Description |
|---|---|---|---|
| `Name` | `string` | `""` | NuGet package ID (e.g. `"Newtonsoft.Json"`, `"Finite.V12.All"`, `"Serilog"`). |
| `Version` | `string` | `"*"` | Semver version or range. `"*"` means the newest stable from local sources (falling back to newest prerelease); `"1.0.0-*"` selects the newest prerelease of 1.0.0. Supports exact (`"13.0.3"`), bracket ranges (`"[1.0.0, 2.0.0)"`), floating (`"1.0.0-*"`), and minimum (`"1.0.0"`). Transitive dependencies are resolved automatically. |

Run `ccl restore` to restore all listed packages explicitly, or `ccl build` / `ccl check` will auto-restore when the restore lock (`.purr/nuget/restore.lock.json`) is missing/stale or any restored package/assembly has disappeared. Restore failures are reported as errors and fail the build instead of cascading into later compile errors.

```ct
// Example: use Newtonsoft.Json from NuGet
<ClrImport("Newtonsoft.Json.JsonConvert")>
Contract Json {
    static fn SerializeObject(obj: object) -> string { }
    static fn DeserializeObject(json: string) -> object { }
}
```

```json
{
  "NuGetDependencies": [
    { "Name": "Newtonsoft.Json", "Version": "13.0.3" },
    { "Name": "Serilog", "Version": "*" }
  ]
}
```

### Executable referencing the V12 engine from NuGet

`Finite.V12.All` is a dependency-only metapackage (it ships no assembly of its own) covering every V12 runtime module and `Finite.V12.Bindings`. Declare it under `NuGetDependencies` and name the assemblies to surface to Contract under `LinkAssemblies` (or use `<ClrImport>`/`<AssemblyRef>`):

```json
{
  "Name": "MyGame",
  "Type": "exe",
  "Main": "scripts/Main.ct",
  "Output": "bin",
  "LinkAssemblies": ["V12", "V12.Basic"],
  "NuGetDependencies": [
    { "Name": "Finite.V12.All", "Version": "1.0.0" }
  ]
}
```

```ct
import V12.Core;

Contract MyGame {
    static fn Main() {
        var cube = new Element("cube");
        cube.AddComponent(new BoxMesh());
        GameRoot.SelectedWorld.AddElement(cube);
        V12.Log.Info("cube spawned");
    }
}
```

`vcsdk build` invokes `ccl build`, which restores `Finite.V12.All` from the local Purr feed and compiles without looking for `V12*.dll` in `bin/` or `obj/`.

### `Projects`

| | |
|---|---|
| **Type** | `string[] \| null` |
| **Default** | `null` |
| **Description** | Sub-project paths, relative to this project's root. When present, this project acts as a **solution**: each sub-project is built in dependency order (topologically sorted by analyzing import statements). Mutually exclusive with `Sources`. |

Each entry can be either a directory path (e.g. `"LibA"`, in which case `contract.ctproj` is looked for inside) or a direct path to a `.ctproj` file (e.g. `"LibB/contract.ctproj"`).

Circular dependencies throw an error during build.

### `Sources`

| | |
|---|---|
| **Type** | `string[] \| null` |
| **Default** | `null` |
| **Description** | Source file globs for single-project multi-file builds (e.g. `["*.ct"]` or `["src/**/*.ct"]`). All matching `.ct` files are compiled together into one output module. Mutually exclusive with `Projects`. For `"lib"` projects, `Sources` can be used without a `Main` file; the output filename is derived from `Name`. For `"exe"` projects, `Main` is still required. |

## Examples

### Minimal library

```json
{
  "Name": "LibA",
  "Type": "lib",
  "Main": "src/main.ct",
  "Output": "bin"
}
```

### Library with only `Sources` (no main file)

```json
{
  "Name": "MyLib",
  "Type": "lib",
  "Sources": ["*.ct"],
  "Output": "bin"
}
```

The compiler compiles every `.ct` file in the project root and emits `bin/MyLib.oil`. `Main` is not required.

### Full solution with sub-projects

```json
{
  "Name": "MultiProjectSolution",
  "Type": "lib",
  "Main": "src/main.ct",
  "Namespace": null,
  "Output": "bin",
  "Version": null,
  "Author": null,
  "Description": null,
  "License": null,
  "Tags": null,
  "Dependencies": null,
  "Projects": [
    "LibB/contract.ctproj",
    "App/contract.ctproj",
    "LibA"
  ],
  "Sources": null
}
```

### Executable with dependencies

```json
{
  "Name": "MyApp",
  "Type": "exe",
  "Main": "src/main.ct",
  "Output": "bin",
  "Version": "1.2.0",
  "Author": "Charlie",
  "Description": "My Contract application",
  "License": "MIT",
  "Tags": ["application", "cli"],
  "Dependencies": [
    { "Name": "ObjektRT", "Version": "1.0.0" },
    { "Name": "SomeLib", "Version": "*" }
  ]
}
```

### Executable with NuGet dependencies

```json
{
  "Name": "MyApp",
  "Type": "exe",
  "Main": "src/main.ct",
  "Output": "bin",
  "Version": "1.0.0",
  "Description": "A Contract app using NuGet packages",
  "NuGetDependencies": [
    { "Name": "Newtonsoft.Json", "Version": "13.0.3" },
    { "Name": "Serilog.Sinks.Console", "Version": "6.0.0" }
  ]
}
```

After running `ccl restore` (or letting `ccl build` auto-restore), the NuGet assemblies are available for `<ClrImport>` binding, `LinkAssemblies`/`<AssemblyRef>` resolution, and `[ClassBinding]` modules automatically — no `Path:` argument needed.
