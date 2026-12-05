# AGENTS.md

Guidance for coding agents (any tool) working in this repository. Read it before changing anything. `README.md` is the user-facing documentation; this file covers how to work on the code.

## What NuModel is

A .NET command-line tool (`numodel`) that builds an object-oriented model (types, members, relationships, documentation, design patterns) of:

- **NuGet packages** and assemblies: read with `System.Reflection.Metadata`. Nothing is loaded or executed.
- **Solutions** (`.slnx` / `.sln`): loaded with Roslyn's `MSBuildWorkspace`, compiled in memory as metadata-only assemblies, then read the same way.

It writes the model as JSON (`-o`) and/or as one self-contained HTML file (`--html`): `viewer/viewer.html` with the model embedded.

## Hard rules

1. **No AI model dependency.** NuModel must never call, embed or require an AI/LLM service or model for any step, including pattern detection. Everything is deterministic code.
2. **One viewer.** `viewer/viewer.html` is the only explorer. The HTML output and the "open a .json" path (`numodel viewer`) use the same file. Never fork it into two versions.
3. **The viewer is self-contained and offline.** No CDN, no external fonts or scripts, no fetch at runtime. It must work from `file://`.
4. **Don't analyze .NET platform/framework packages** (`System.*`, `Microsoft.NETCore.*`, targeting packs `*.Ref`, test/SDK tooling, …) unless the user passes `--include-system`. Their types show up as `externals` only. The list is `DefaultExcludes` in `Program.cs`; framework packs are filtered in `SolutionLoader.IsFrameworkPack`.
5. **Solution mode scope:**
   - All types of the solution's projects, whatever their visibility.
   - From NuGet packages, only the **public** types the solution's code **uses directly** (`UsageCollector` → `Analyzer.KeepOnlyUsed`), unless `--all-package-types` is given.
   - Package types that kept types merely mention become externals.
6. **Let the SDK do MSBuild.** Never parse `Directory.Build.props`, `Directory.Packages.props`, `global.json` or `.csproj` semantics by hand for solution mode: `MSBuildWorkspace` evaluates them. The one exception is reading `project.assets.json` and `.nuspec` files for package metadata.
7. **Keep the JSON contract stable.** `Model.cs` defines it (short JSON names). The viewer and possibly external tools read it. When you add a field, make it optional/nullable, update the viewer if it should be shown, and update the *Model format* table in `README.md`.

## Layout

```
src/.editorconfig       code style rules (shared with the owner's other repositories)
src/format-code.ps1     formatting: Code Butler + dotnet format (-Check to verify)
src/NuModel.slnx        solution containing the CLI project
src/NuModel/            the CLI (one project, multi-targeted net8.0 + net10.0)
  Program.cs            command line, orchestration, writes JSON/HTML (injects JSON into <script id="model-data">)
  Model.cs              JSON model DTOs (ModelRoot, PackageDto, TypeDto, MemberDto, DocDto, PatternDto, SourceInfo)
  PackageResolver.cs    NuGet v3 feeds, local feeds/folders, ~/.nuget/packages, version ranges, TFM selection
  NuGetVersioning.cs    NuGet versions and ranges
  TargetFramework.cs    TFM parsing, compatibility, nearest match
  Analyzer.cs           metadata → model: types, members, relationships, split types, <inheritdoc/>, usage pruning
  Signatures.cs         signature decoding → C# display text and documentation ids
  XmlDocs.cs            XML doc comments → safe HTML subset (unknown tags go to DocDto.Extra)
  SolutionLoader.cs     solution mode: restore, MSBuildWorkspace, metadata-only emit, package discovery
  UsageCollector.cs     solution mode: package types used by the source (declarations + bodies, semantic model)
  SourceCollector.cs    solution mode: file:line locations, plain // comments, partial/async
  PatternDetector.cs    structural design pattern detection over the finished model
viewer/viewer.html      the explorer: HTML + CSS + JS in one file, embedded into the CLI as a resource
samples/                a generated example model (JSON + HTML)
README.md               user documentation (keep it in sync with behavior and options)
```

## Build and run

Use `dotnet run` in the default **Debug** configuration. `dotnet run` decides on its own whether to build. Don't hard-code paths into `bin/Release/...` or `bin/Debug/...` DLLs in instructions or scripts. The project is multi-targeted, so `-f` is required. Everything after `--` goes to NuModel.

```powershell
dotnet run --project src\NuModel -f net10.0 -- --help
dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.Extensions.Logging.Console --html out.html
dotnet run --project src\NuModel -f net10.0 -- analyze D:\path\to\Some.slnx --no-restore --html out.html
```

Build both targets (do this before finishing any C# change; both must compile with 0 warnings):

```powershell
dotnet build src\NuModel
```

Facts that matter when changing the build:

- **SDK:** building needs the .NET 10 SDK (restore evaluates both targets). The net8.0 target exists so the packed tool runs on the .NET 8 runtime.
- **Roslyn versions:** net10.0 uses 5.12.0. net8.0 is pinned to 5.6.0, because Roslyn 5.9+ requires net10. Code that uses Roslyn APIs must compile against both versions.
- **Embedded viewer:** `viewer/viewer.html` is an `EmbeddedResource` (`NuModel.viewer.html`), so editing it triggers a rebuild on the next `dotnet run`. Generated HTML files are snapshots: regenerate them to see viewer changes.
- **No test project yet.** Verification is by running the tool (see below).

## Verifying a change

1. `.\src\format-code.ps1` to format, then `.\src\format-code.ps1 -Check` must pass (see *Formatting* below).
   `dotnet build src\NuModel` must build both targets with 0 errors and no new warnings.
2. Run on a package set, for example:
   ```powershell
   dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.Extensions.Logging.Console Microsoft.Extensions.Http -o mel.json --html mel.html
   ```
   Check the console summary (packages, types, members, pattern findings) and the warnings.
3. For solution-mode changes, run on a real local `.slnx` with project references and package references. Check that:
   - the projects appear as `project:` packages;
   - non-public types are present;
   - package types are limited to the used public ones.
4. For viewer changes:
   - Syntax-check the script: extract the main `<script>` block and run `node --check` on it.
   - Open a regenerated HTML in a browser. Serve it over `http://127.0.0.1` if your browser tool can't open `file://`.
   - Check the canvas, the inspector, the left tabs (Packages, Namespaces, Patterns, Coverage, Views) and that the console shows no errors.
5. If output or behavior changed, regenerate `samples/`:
   ```powershell
   dotnet run --project src\NuModel -f net10.0 -- analyze Microsoft.Extensions.Logging -o samples\microsoft-extensions-logging.json --html samples\microsoft-extensions-logging.html
   ```
6. Update `README.md` for any new option, output field or explorer feature. The option list must match `Usage` in `Program.cs`.

## Things that are easy to get wrong

- **Documentation ids are the key everywhere** (`T:Ns.Outer`1.Inner`, `M:...`). Types, members, relationships, usage seeds, source info and pattern participants are all joined by doc id. Generic ids are open (`IEquatable`1`); the closed form only exists in `sig`.
- **Interface lists contain the whole closure.** .NET metadata lists every interface a type implements, inherited ones included, and `TypeDto.ifaces` keeps that. The viewer computes the direct ones (`directInterfaces()` in `viewer.html`) for edges and "via X" labels. Don't "fix" this by trimming `ifaces` in the CLI: other consumers rely on the full list.
- **Solution emit is metadata-only:**
  - `EmitOptions(metadataOnly: true, includePrivateMembers: true)` plus an XML documentation stream.
  - `DocumentationMode.Parse` is forced on every project, so docs exist even without `GenerateDocumentationFile`.
  - If emit fails, fall back to the project's existing build output.
  - Never write into the analyzed solution's `bin`/`obj` (only `dotnet restore` may).
- **Multi-targeted projects** show up once per TFM in the workspace. `SolutionLoader` groups them by file path and picks one framework.
- **Packages in solution mode** come from the compilations' `PortableExecutableReference`s, grouped by the folder that holds the `.nuspec`/`.nupkg`. Direct vs transitive comes from `project.assets.json`.
- **Pattern detection is heuristic but must stay conservative.**
  - Every finding carries `role`, `why` (the facts that matched), `with` (participant ids) and `conf` (`high` = structure alone matched; `medium` = a naming convention was needed too).
  - Prefer missing a pattern to reporting a false one.
  - When you add a detector, run it on the MEL package set and on a real solution, and read the findings.
  - Strategy is the noisiest detector; keep its filters: no properties/indexers/events, a context that receives the abstraction, skipped when a GoF pattern already explains the type.
- **Viewer is plain DOM + SVG.**
  - Helpers: `h(tag, attrs, ...children)`, `$`/`$$`, global state in `M` (raw model), `IX` (indexes), `S` (canvas state).
  - Keep it dependency-free and keep its CSS variables/theme consistent.
  - Relationship kinds on the canvas: `inh`, `impl`, `assoc`, `dep`, `ext`, `nest`. The legend must match how each kind is drawn.
- **Windows paths.** The primary development machine is Windows. Source locations are stored relative to the solution folder with `/` separators, or absolute when outside it. The viewer builds `vscode://file/...` links from `options.sourceRoot`.

## Formatting

- Rules: `src/.editorconfig`. It is shared with the owner's other repositories; don't change it casually.
- Format with `.\src\format-code.ps1` before every commit. It runs Code Butler (global tool `code-butler`, which reorders and sorts members) on each `.cs` file, then `dotnet format` on `src/NuModel.slnx`. Code Butler only accepts single files, so don't pass it the solution.
- `.\src\format-code.ps1 -Check` verifies whitespace and code style without changing files. Analyzer (CA) findings are reported by the build instead, because some have no automatic fix.
- The project sets `EnforceCodeStyleInBuild` and `AnalysisLevel=latest-recommended`. The CA warnings present when formatting was introduced (CA1051, CA1861, CA1866, CA1822, CA1827, CA1720, CA1869, CA1806, CA1036) are known; don't add new ones.
- Keep formatting-only changes in their own commits, separate from behavior changes.

## Style

- C#: nullable enabled, implicit usings, file-scoped namespaces, early returns. Member order is whatever Code Butler produces. Comments say *why*, not what. Keep public surface minimal (`internal`/`private` by default).
- No new NuGet dependencies without a clear need. The package path must keep working with only `System.Reflection.Metadata` + BCL; Roslyn is for solution mode.
- User-facing text (README, CLI help, viewer labels): plain, short, concrete.
