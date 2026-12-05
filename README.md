# NuModel

See the object-oriented model behind one or more NuGet packages, including the parts of that model that are spread across several packages, and navigate it interactively with inline XML documentation.

NuModel has two parts:

1. **`numodel` (a .NET 8 / .NET 10 command-line tool)** resolves the packages you name plus their dependencies, reads every public type and member straight from the assemblies' metadata (nothing is loaded or executed), joins the XML documentation, and writes a model.
2. **The explorer (a single self-contained HTML file)** renders that model as a navigable class diagram with an inspector, search and exploration-coverage tracking. It works offline and needs no server.

```powershell
dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.Extensions.Logging.Console Microsoft.Extensions.Options --open
```

## Requirements

- **.NET 10 SDK** to build and run from source. The project targets `net8.0` and `net10.0`, and restoring it needs an SDK that knows both. The `net10.0` build carries the newest Roslyn (5.12), which matters in solution mode for the newest C# features and source generators. The `net8.0` build uses Roslyn 5.6 and lets the packed tool run on machines that have only the .NET 8 runtime.
- **Solution mode** also needs the SDK the analyzed solution builds with (its `global.json`, if it has one), because Roslyn's `MSBuildWorkspace` asks the installed SDK to evaluate the projects.
- **Network access** only when packages have to be downloaded. Packages already in `~/.nuget/packages` or in NuModel's cache are used offline.
- **No AI model** is involved at any step: no service, no key, no network call for the analysis itself. Package analysis uses only `System.Reflection.Metadata` and the base class library. Solution mode adds Roslyn (`Microsoft.CodeAnalysis.Workspaces.MSBuild` with the C# and VB workspaces). Design pattern detection is plain code that reads the model.

## Running

Run NuModel from source with `dotnet run`. It uses the default **Debug** configuration, and `dotnet run` decides on its own whether the project has to be built first or the existing build is up to date. The project is multi-targeted, so `-f` picks which build runs. Everything after `--` is passed to NuModel itself.

From the repository root (PowerShell on Windows; any shell works with `/` paths):

```powershell
dotnet run --project src\NuModel -f net10.0 -- --help
```

```powershell
dotnet run --project src\NuModel -f net10.0 -- analyze Serilog Serilog.Sinks.Console --open
```

From any other folder, give the full path of the project. Relative input and output paths are resolved against the folder you run from, not against the project:

```powershell
dotnet run --project D:\path\to\NuModel\src\NuModel -f net10.0 -- analyze D:\code\MySolution.slnx --html D:\code\model.html
```

`-f net8.0` runs the .NET 8 build instead. It still needs the .NET 10 SDK to build, but only the .NET 8 runtime to run.

In the rest of this document `numodel …` is short for `dotnet run --project src\NuModel -f net10.0 -- …`.

Alternatively, install it as a .NET global tool so `numodel` becomes a real command:

```powershell
dotnet pack src\NuModel -o nupkg
dotnet tool install -g NuModel --add-source nupkg
numodel --help
```

### Output

- `--html <file>` writes **one self-contained HTML file**: the explorer with the model embedded. Open it by double-clicking it; it works offline from `file://` and needs no server.
- `-o <file.json>` writes the model as JSON (see [Model format](#model-format)). `numodel viewer -o viewer.html` writes an empty explorer that opens such files (button or drag and drop).
- With neither option, `numodel.html` is written to the current folder. With only `-o`, no HTML is written. Give both to get both.
- `--open` opens the generated HTML in the default browser when it is done.
- Progress goes to the console. Warnings (unresolved packages, version conflicts, projects that failed to load) are printed and also stored in the model, where the explorer shows them.
- Exit codes: `0` success, `1` no type could be analyzed, `2` invalid arguments or an input path that does not exist.

## Usage

```
numodel analyze <input>... [options]
numodel <input>... [options]             # same as analyze
numodel viewer [-o viewer.html]          # empty explorer that opens model .json files
```

**Inputs** (mix freely)

| Input | Meaning |
|---|---|
| `Package.Id` | latest stable version |
| `Package.Id@1.2.3` | exact version; ranges work too: `"Id@[1.0,2.0)"` |
| `file.nupkg` | a local package file |
| `MyApp.csproj` | every `<PackageReference>` of a project (Central Package Management and the project's TargetFramework are honored) |
| `MySolution.slnx` / `.sln` | **solution (source) mode**, see below |
| `folder/` | every `.nupkg` in it, or every `.dll` if there are no packages |
| `Assembly.dll` | one assembly, with the `.xml` docs next to it |

**Options**

| Option | |
|---|---|
| `--html <file>` | write the explorer with the model embedded (default `numodel.html` when `-o` is not given) |
| `-o, --output <file.json>` | write the model as JSON (open it later with `numodel viewer`) |
| `-f, --framework <tfm>` | target framework used to pick `lib/`/`ref/` folders and dependency groups (default `net8.0`) |
| `-s, --source <url\|folder>` | package source, repeatable (default nuget.org). Private v3 feeds and local folders work |
| `--no-deps` / `--depth <n>` | don't follow dependencies / follow them only `n` levels deep (`0` = the inputs only) |
| `--exclude "A.*;B"` | skip packages. By default framework packages (`System.*`, `Microsoft.NETCore.*`, `NETStandard.Library`, `Microsoft.Bcl.*`, `runtime.*`, …) are skipped; their types still appear as external references |
| `--include-system` | skip nothing |
| `--nonpublic` | include internal and private types and members (in solution mode the projects always include them; this adds them for packages too) |
| `--prerelease` | allow prerelease versions |
| `--cache <dir>` | download cache (default `~/.numodel/cache`); `~/.nuget/packages` is reused automatically |
| `--no-global-packages` | don't reuse `~/.nuget/packages` |
| `-c, --configuration <name>` | solution mode: configuration the projects are evaluated with (default `Debug`) |
| `--no-restore` | solution mode: skip the `dotnet restore` that runs before loading |
| `--all-package-types` | solution mode: keep every public type of the packages, not only the ones the solution uses directly |
| `--no-patterns` | don't detect design patterns |
| `--title <text>` | title shown in the explorer |
| `--open` | open the generated HTML in the default browser |
| `-q, --quiet` | less progress output |
| `-h, --help` | the full option list |

`-f` and `-c` here are NuModel's own options: with `dotnet run` they go after the `--`.

Examples (from the repository root):

```powershell
# two packages and their dependencies, opened in the browser when done
dotnet run --project src\NuModel -f net10.0 -- analyze MediatR@12.4.1 FluentValidation --open

# the packages of one project, one dependency level deep
dotnet run --project src\NuModel -f net10.0 -- analyze D:\code\Api\Api.csproj --depth 1 --html D:\code\api-model.html

# JSON only, for later or for other tools
dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.EntityFrameworkCore.SqlServer -o efcore.json

# one assembly, internals included
dotnet run --project src\NuModel -f net10.0 -- analyze D:\code\MyLib\bin\Debug\net8.0\MyLib.dll --nonpublic
```

## Solution mode (`.slnx` / `.sln`)

```powershell
dotnet run --project src\NuModel -f net10.0 -- analyze D:\code\MySolution.slnx --html D:\code\MySolution-model.html
```

Add `--no-restore` when the solution is already restored, `--open` to open the result right away, and `-o model.json` to keep the JSON as well.

For a solution whose source is on disk, NuModel analyzes **all of the source code** (every type and member, whatever its visibility) **plus every NuGet package it uses**:

1. `dotnet restore` runs on the solution (skip it with `--no-restore`).
2. Roslyn's `MSBuildWorkspace` opens the solution. The installed .NET SDK evaluates each project out of process, so `Directory.Build.props/.targets`, Central Package Management, `global.json`, multi-targeting, implicit/global usings, project references (including projects outside the solution) and source generators work as they do in a normal build. NuModel does not interpret any of these files itself.
3. Each project's compilation is emitted in memory as a *metadata-only* assembly that keeps private members, together with its XML documentation. Documentation comments are parsed for every project, even those that don't set `GenerateDocumentationFile`. Method bodies are not compiled, so an error inside a body does not stop the analysis. If a project still cannot be emitted, its existing build output is used if there is one. Nothing is written into the solution's `bin`/`obj` folders apart from what `dotnet restore` writes.
4. The NuGet packages are the assemblies the compilations actually reference, grouped by package folder (exact restored versions, transitive ones included). From them, only the **public types the solution's code uses directly** are kept. Roslyn's semantic model finds these uses in declarations (base types, member signatures, attributes, constraints) and in method bodies, including implicit uses such as extension methods, `var`-inferred types, user-defined conversions, `foreach`/`await` patterns and collection initializers. Package types a kept type merely mentions appear as external references, and packages the code doesn't use directly are left out. Pass `--all-package-types` to keep every public type of the packages instead. Framework targeting packs (`Microsoft.NETCore.App.Ref`, `Microsoft.AspNetCore.App.Ref`, …) and the default framework excludes are skipped. `--exclude` and `--include-system` apply as usual. Direct references come from `project.assets.json`.
5. A multi-targeted project is analyzed once: for `--framework` if given, otherwise for its most modern framework.

For the solution's own code the model also carries what the source has and compiled metadata doesn't: the **source location** of every type and member (`file:line`, clickable in the explorer to open in VS Code), plain `//` comments written above a declaration (or at the end of its line) when there's no XML documentation, and the `partial`/`async` modifiers.

In the explorer every project appears as its own "package" (marked *project*, with its project references and package references as dependencies), so the package layout, cross-package view and coverage work for the solution's own code. Libraries referenced by path from inside the solution folder are analyzed as loose assemblies.

## What the model captures

- Every public (and protected) type of a package or assembly; with `--nonpublic`, and always for a solution's own projects, every type whatever its visibility. Kinds: class, interface, struct, record, record struct, enum, delegate; modifiers, generic parameters with variance and constraints, attributes, `[Obsolete]` messages.
- Every member with a C#-style signature: constructors, properties (`get`/`init`/`set` with their own visibility), indexers, fields and constants (with values), events, methods, operators, conversion operators, `in`/`out`/`ref`/`params`, default values.
- Relationships, keyed by documentation id (``T:Namespace.Type`1``) so they connect across assemblies and packages automatically:
  - inheritance and interface implementation
  - **associations** (a property or field holds another type) and **dependencies** (a method takes or returns it)
  - **extension methods**, attached to the type they extend even when they live in another package (including `this T x where T : IFoo`)
  - nesting
- **Types split across packages.** When several packages contribute to the same type (common for extension classes such as `LoggingBuilderExtensions`), the parts are merged and every member is tagged with the package that contributes it.
- XML documentation: summary, remarks, parameters, type parameters, returns, value, exceptions, examples, see-also, `<see cref>` links (clickable), `<inheritdoc/>` resolved through base types and interfaces, and any other tag (`<permission>`, `<threadsafety>`, custom tags) kept under its own heading.
- Member attributes, plus `required`, `async` and `readonly` methods.
- **Design patterns**, detected from structure alone (see below).
- Package metadata: versions, chosen target framework, dependency graph (requested vs transitive, resolved versions, excluded packages), analyzer warnings.

## Design patterns

NuModel looks for well-known design patterns in the model it built. Detection is deterministic: it reads inheritance, constructor parameters, field and property types, method names and signatures. No AI model is involved. Every finding records its **role** (for example *Decorator* vs *Component*), the **facts that matched**, the **participating types**, and a **confidence**: *high* when the structure alone matches, *medium* when a naming convention was needed as well. Treat findings as leads, not proof.

| Family | Patterns |
|---|---|
| GoF creational | Singleton, Abstract Factory, Factory Method, Factory, Builder (fluent `With…`/`Add…` returning the builder + `Build()`), Prototype |
| GoF structural | Composite, Decorator, Proxy, Adapter, Bridge, Facade |
| GoF behavioral | Strategy, State, Template Method, Observer, Visitor, Command, Chain of Responsibility (incl. `DelegatingHandler`, ASP.NET Core middleware), Iterator, Mediator (incl. MediatR), Null Object |
| .NET / Microsoft | Dispose pattern, Options pattern (`IOptions<T>`, `IConfigureOptions<T>`, `IValidateOptions<T>`…), service registration (`IServiceCollection` extensions), builder extensions, hosted service, provider model, repository, unit of work, object pool |

Disable with `--no-patterns`.

## Using the explorer

**Canvas**
- Scroll to zoom, drag the background to pan, pinch on touch screens. Zoomed far out, nodes turn into an overview so you can see the whole shape of the model.
- Hover a node for its tools: show/hide members, **add related types** (base chain, interfaces, derived types, implementers, whole descendant tree, types it holds, types its methods use, types that reference it, extension classes, nested types), **focus** (keep only this type and its direct relations), pin, remove. Right-click for more, including *Show complete hierarchy* and *Remove everything else*.
- Inheritance (solid line, hollow triangle) and implementation (dashed) are drawn only to **direct** base types and interfaces; one inherited through another type is listed in the inspector as *via X* rather than drawn again. Interface-to-interface inheritance is solid. Nesting puts ⊕ at the containing type.
- Types that take part in a design pattern carry a badge with the pattern name.
- Member rows show visibility (`+` public, `#` protected), static (underlined), abstract (italic), obsolete (struck through). Hover for the signature and summary; the `→` button brings the member's type onto the canvas. Hovering a member highlights the relationship it creates.
- Layouts: **Hierarchy** (base types above derived types) or **By package**, which draws a labeled frame around each package so you can see how a model is split.
- **Cross-package** fades every relationship that stays inside one package.
- The legend toggles relationship kinds. Undo/redo (Ctrl+Z / Ctrl+Shift+Z), Fit (F), re-layout (L), Delete removes the selected node. **Mermaid** copies the current diagram as a Mermaid class diagram for your docs.

**Inspector** (right): declaration with linked base types, source location (solution mode), documentation or source comment, **design patterns** (role, matched facts, participants, and a button that puts them all on the canvas), inheritance chain, all implemented interfaces (direct and inherited), derived types or implementers, nested types, who references it (and how many from other packages), and the full member list with filter, *Inherited* and *Extensions* toggles. Expand a member for its signature, attributes, source location, what it overrides or implements, parameters, returns, exceptions, remarks, examples and the types in its signature. Back/forward buttons retrace your path.

**Explorer** (left)
- *Packages*: package → namespace → type, with `explored/total` counts; `+` adds a type, namespace or package to the canvas. Clicking a package shows its metadata and dependency graph.
- *Namespaces*: namespaces merged across packages; colored marks show which packages contribute to each.
- *Patterns*: every detected pattern grouped by family, with the types that take part; `+` adds them to the canvas.
- *Coverage*: how much of each package you have explored (a type counts once you open it), documentation coverage, undocumented members, unexplored types, and the most connected types you have not looked at yet. This is how you make sure you have covered the model in depth and breadth.
- *Views*: save and reopen canvases (types, positions, expanded members).

Progress and saved views are kept in the browser's local storage, per model.

## Model format

The JSON written with `-o` (and embedded in the HTML) is meant to be read by other tools too. Every type and member is keyed by its **documentation id**, the same id the C# compiler uses in XML documentation files (``T:Ns.Outer`1.Inner``, `M:Ns.Type.Method(System.String)`), so references connect across assemblies and packages.

| Key | Content |
|---|---|
| `schema`, `generator`, `created`, `title`, `framework` | file version, tool, time (UTC), title and target framework |
| `options` | how the model was made: `dependencies`, `excludes`, `nonpublic`, `configuration`, `sourceRoot` (solution folder, used for source links), `packageTypes`, `patterns` (number of findings, or `off`) |
| `packages[]` | `id`, `version`, `root` (requested), `depth`, `tfm`, metadata (`description`, `authors`, `projectUrl`, `repositoryUrl`, `license`), `source` (feed, cache, or `project:<path>` for a solution project), `deps[]` (`id`, `range`, `resolved`, `excluded`), `usedBy[]`, `assemblies[]` |
| `assemblies[]` | `name`, `version`, `pkg`, `hasDocs`, `refs[]` (referenced assembly names) |
| `types[]` | `id`, `name`, `full` (with containing types), `ns`, `asm`, `pkg`, `kind` (`class`, `interface`, `struct`, `enum`, `delegate`, `record`, `record struct`), `vis`, `mods[]`, `sig` (C# declaration), `base`, `ifaces[]` (every interface, inherited ones included, as .NET metadata lists them), `decl` (containing type), `gps[]`, `attrs[]`, `obsolete`, `doc`, `src[]` (`path:line`), `comment`, `patterns[]`, `parts[]` (assemblies of a split type), `members[]` |
| `types[].members[]` | `id`, `kind` (`ctor`, `method`, `property`, `indexer`, `field`, `const`, `event`, `operator`, `enumValue`), `name`, `sig`, `type`, `vis`, `mods[]`, `ext` (type an extension method extends), `refs[]` (types in the signature), `tref[]` (the member's own type), `value`, `obsolete`, `doc`, `attrs[]`, `src[]`, `comment` |
| `doc` | HTML fragments: `summary`, `remarks`, `returns`, `value`, `example`, `params{}`, `typeparams{}`, `exceptions[]`, `seealso[]`, `extra{}` (other tags), `inherited` (where `<inheritdoc/>` came from) |
| `types[].patterns[]` | `name`, `family`, `role`, `why` (facts that matched), `with[]` (participating type ids), `conf` (`high`/`medium`) |
| `externals[]` | types that are referenced but not analyzed (framework, excluded packages): `id`, `name`, `ns`, `asm` |
| `warnings[]` | everything that went wrong without stopping the analysis |

Generic interfaces are stored by their open id (``T:System.IEquatable`1``), so two levels of a hierarchy implementing it with different type arguments share the id; `sig` has the closed form.

## Troubleshooting

- **`NETSDK1045` / `The current .NET SDK does not support targeting .NET 10.0`**: building NuModel needs the .NET 10 SDK, even for `-f net8.0`. Install it, or use a NuModel tool package built elsewhere (it runs on the .NET 8 runtime).
- **`Specify which project file to use` / `Your project targets multiple frameworks`**: pass `--project src\NuModel` and `-f net10.0` (or `net8.0`) to `dotnet run`.
- **NuModel's own options are taken by `dotnet run`**: put them after `--`. Both tools have `-f` and `-c`: the ones before `--` choose NuModel's build, the ones after it choose what NuModel analyzes.
- **A solution project fails to load**: the warning names the project and MSBuild's reason. Usually the solution needs an SDK or workload that is not installed, or a restore that fails; run `dotnet build` on the solution to see the same error. The rest of the solution is still analyzed.
- **Restore is slow or needs credentials**: restore the solution once yourself, then pass `--no-restore`.
- **A package is missing from a solution model**: only packages whose public types the code uses directly are kept, and framework packages are never analyzed. Use `--all-package-types` to keep every public type of the referenced packages, or `--include-system` to analyze framework packages too.
- **Source links don't open**: they use `vscode://file/...` and need Visual Studio Code installed; the `file:line` text can always be copied.
- **The explorer looks empty or shows old progress**: progress and views are stored per model in the browser's local storage; *Clear* on the canvas or the browser's site data resets them.

## Development

- Debug is the normal configuration for running and changing NuModel. `dotnet run -f <tfm>` builds only that framework, and only when something changed; `dotnet build src\NuModel` builds both.
- `viewer/viewer.html` is embedded into the CLI as a resource; editing it makes the next `dotnet run` rebuild, and every HTML written afterwards uses the new explorer. To try viewer changes without the CLI, open the file in a browser and load a model `.json`.
- Regenerate the sample with:

```powershell
dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.Extensions.Logging -o samples\microsoft-extensions-logging.json --html samples\microsoft-extensions-logging.html
```

### Code formatting

The code style lives in `src/.editorconfig`. `src/format-code.ps1` applies it in two steps:

1. [Code Butler](https://www.nuget.org/packages/code-butler) reorganizes and sorts the members of every C# file.
2. `dotnet format` applies whitespace, code style and analyzer fixes.

Code Butler is a .NET global tool; install it once and keep it current:

```powershell
dotnet tool install -g code-butler
```

```powershell
dotnet tool update -g code-butler
```

Format everything before committing (also available in VS Code as the task *Format Codebase (Butler + dotnet format)*):

```powershell
.\src\format-code.ps1
```

Check without changing anything (task *Check Formatting*); it fails when whitespace or code style is off:

```powershell
.\src\format-code.ps1 -Check
```

The build enforces the same rules: the project sets `EnforceCodeStyleInBuild` and `AnalysisLevel=latest-recommended`, so code style and analyzer findings show up as build warnings.

## Project layout

```
src/.editorconfig     code style rules (see Code formatting)
src/format-code.ps1   code formatting: Code Butler + dotnet format
src/NuModel.slnx      solution containing the CLI project
src/NuModel/          the CLI
  Program.cs          command line, orchestration, HTML/JSON output
  Model.cs            the model (JSON contract shared with the explorer)
  PackageResolver.cs  NuGet v3 feeds, local feeds, ~/.nuget/packages, version ranges, TFM selection
  SolutionLoader.cs   solution mode: MSBuildWorkspace, in-memory metadata-only emit, package discovery
  UsageCollector.cs   solution mode: which package types the source code uses (declarations and bodies)
  SourceCollector.cs  solution mode: source locations, plain comments, partial/async
  PatternDetector.cs  structural design pattern detection
  Analyzer.cs         metadata reading, relationships, split types, <inheritdoc/>
  Signatures.cs       signature decoding → C# display text and documentation ids
  XmlDocs.cs          XML doc comments → safe HTML subset
  NuGetVersioning.cs  NuGet versions and version ranges
  TargetFramework.cs  target framework monikers, compatibility and nearest-match selection
viewer/viewer.html    the explorer (embedded into the CLI at build time)
samples/              a generated example model
```

## Limitations

- Version resolution follows NuGet's main rules (lowest applicable version, direct references win, highest version on conflict) but is not a full NuGet restore; for exact parity point NuModel at a project and compare with `project.assets.json`.
- Types from excluded or framework packages appear as external references without members. Add the package as an input (or use `--include-system`) to explore them.
- Signed/authenticated feeds that need credentials are not supported yet; restore once with `dotnet restore` and NuModel will pick the packages up from `~/.nuget/packages`.
- Solution mode: F# projects are not analyzed (Roslyn has no F# workspace); C# and Visual Basic are. Source locations, plain comments and usage detection cover C# fully; for Visual Basic they are best effort.
- Solution mode loads every project into memory; very large solutions take minutes and a few GB of RAM.
- Each multi-targeted project is analyzed for one framework only, and code inside `#if` blocks for other frameworks is not seen.
- Design pattern detection is heuristic. It finds structure, not intent: a type may match a pattern by accident, and a pattern implemented in an unusual way is missed.
