using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.VisualBasic;

namespace NuModel;

/// <summary>One project of the solution, and the assembly that NuModel compiled from its source code.</summary>
public sealed class ProjectOutput
{
    public List<string> AllFrameworks { get; } = new();
    public bool Built => TargetPath is not null && File.Exists(TargetPath);
    /// <summary>NuGet packages referenced directly by the project (id → version).</summary>
    public Dictionary<string, string> DirectPackages { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool InSolution { get; set; }
    public bool IsTestProject { get; set; }
    public string Name => Path.GetFileNameWithoutExtension(ProjectPath);
    public string? OutputType { get; set; }
    public required string ProjectPath { get; init; }
    public List<string> ProjectReferences { get; } = new();
    /// <summary>Source locations, plain comments and source-only modifiers by documentation id.</summary>
    public Dictionary<string, SourceInfo> Source { get; } = new(StringComparer.Ordinal);
    public string? TargetFramework { get; set; }
    /// <summary>Metadata-only assembly emitted from the project's compilation (all members, private included).</summary>
    public string? TargetPath { get; set; }
    /// <summary>Documentation ids of the types from referenced assemblies that the project's source code uses.</summary>
    public HashSet<string> UsedTypes { get; } = new(StringComparer.Ordinal);
    public string? XmlDocPath { get; set; }
}

/// <summary>
/// Analyzes a solution (.slnx or .sln) whose projects are on disk, using Roslyn's <see cref="MSBuildWorkspace"/>.
/// The workspace asks the installed .NET SDK to evaluate every project (Directory.Build.props/targets, Central Package
/// Management, multi-targeting, implicit usings, analyzers/source generators — exactly as a build would), then each
/// project's compilation is emitted as a metadata-only assembly that keeps private members, together with its XML
/// documentation. Those assemblies go through the same <see cref="Analyzer"/> as packages, with all visibilities.
/// The NuGet packages are the ones the compilations actually reference; framework reference packs are left out.
/// Nothing is executed except the SDK's own project evaluation and the compilers' source generators.
/// </summary>
public sealed class SolutionLoader
{
    private readonly Action<string> _log;
    private readonly Options _opt;
    private readonly SolutionResult _result;

    private SolutionLoader(Options opt, Action<string> log, string solutionPath)
    {
        _opt = opt;
        _log = log;
        _result = new SolutionResult { SolutionPath = solutionPath };
    }

    public static async Task<SolutionResult> LoadAsync(string solutionPath, Options opt, Action<string> log)
    {
        var loader = new SolutionLoader(opt, log, Path.GetFullPath(solutionPath));
        await loader.RunAsync();
        return loader._result;
    }

    // ------------------------------------------------------------------------------------------------ solution files

    /// <summary>Returns the full paths of the projects listed in a .slnx or .sln file.</summary>
    public static List<string> ReadSolutionProjects(string solutionPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        var paths = new List<string>();
        if (solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            // <Solution> <Folder Name="/x/"> <Project Path="a/A.csproj" /> </Folder> <Project Path="..."/> </Solution>
            foreach (var p in XDocument.Load(solutionPath).Descendants().Where(e => e.Name.LocalName == "Project"))
                if (p.Attribute("Path")?.Value is { Length: > 0 } rel) paths.Add(rel);
        }
        else
        {
            // Project("{type-guid}") = "Name", "relative\path.csproj", "{project-guid}"
            var rx = new Regex("^Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"[^\"]*\"\\s*,\\s*\"([^\"]+)\"", RegexOptions.Multiline);
            foreach (Match m in rx.Matches(File.ReadAllText(solutionPath))) paths.Add(m.Groups[1].Value);
        }
        return paths
            .Select(p => Path.GetFullPath(Path.Combine(dir, p.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Direct PackageReferences from obj/project.assets.json (or the artifacts layout), if present.</summary>
    private static Dictionary<string, string>? DirectPackagesFromAssets(ProjectOutput proj)
    {
        var dir = Path.GetDirectoryName(proj.ProjectPath)!;
        var candidates = new List<string> { Path.Combine(dir, "obj", "project.assets.json") };
        for (var d = dir; d is not null; d = Path.GetDirectoryName(d))
            candidates.Add(Path.Combine(d, "artifacts", "obj", proj.Name, "project.assets.json"));
        var file = candidates.FirstOrDefault(File.Exists);
        if (file is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("project", out var pr) || !pr.TryGetProperty("frameworks", out var fws)) return null;
            var list = fws.EnumerateObject().ToList();
            var fw = list.FirstOrDefault(f => string.Equals(f.Name, proj.TargetFramework, StringComparison.OrdinalIgnoreCase)
                || (f.Value.TryGetProperty("targetAlias", out var ta) && string.Equals(ta.GetString(), proj.TargetFramework, StringComparison.OrdinalIgnoreCase)));
            if (fw.Value.ValueKind == JsonValueKind.Undefined) { if (list.Count != 1) return null; fw = list[0]; }
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (fw.Value.TryGetProperty("dependencies", out var deps))
                foreach (var d in deps.EnumerateObject())
                    if (!d.Value.TryGetProperty("target", out var tt) || string.Equals(tt.GetString(), "Package", StringComparison.OrdinalIgnoreCase))
                        result[d.Name] = d.Value.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            return result;
        }
        catch { return null; }
    }

    private static string? FrameworkOf(Project p)
    {
        // "Name(net8.0)" for multi-targeted projects
        var m = Regex.Match(p.Name, @"\(([^()]+)\)$");
        if (m.Success) return m.Groups[1].Value;
        // otherwise derive it from the preprocessor symbols the SDK defines (NET8_0, NETSTANDARD2_0, NET472, ...)
        var symbols = p.ParseOptions?.PreprocessorSymbolNames ?? Enumerable.Empty<string>();
        foreach (var s in symbols)
        {
            var x = Regex.Match(s, @"^NET(\d+)_(\d+)$"); if (x.Success && int.Parse(x.Groups[1].Value) >= 5) return $"net{x.Groups[1].Value}.{x.Groups[2].Value}";
        }
        foreach (var s in symbols)
        {
            var x = Regex.Match(s, @"^NETCOREAPP(\d+)_(\d+)$"); if (x.Success) return $"netcoreapp{x.Groups[1].Value}.{x.Groups[2].Value}";
            x = Regex.Match(s, @"^NETSTANDARD(\d+)_(\d+)$"); if (x.Success) return $"netstandard{x.Groups[1].Value}.{x.Groups[2].Value}";
            x = Regex.Match(s, @"^NET(\d{2,3})$"); if (x.Success) return "net" + x.Groups[1].Value;
        }
        return null;
    }

    /// <summary>Targeting packs (Microsoft.NETCore.App.Ref, Microsoft.AspNetCore.App.Ref, ...) are the platform itself.</summary>
    private static bool IsFrameworkPack(string folder, string id)
    {
        if (id.EndsWith(".Ref", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = folder.Split(Path.DirectorySeparatorChar);
        return parts.Contains("packs", StringComparer.OrdinalIgnoreCase) && parts.Contains("dotnet", StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsUnder(string path, string dir) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest ancestor folder that contains a .nuspec (an extracted NuGet package), or null.</summary>
    private static string? PackageFolderOf(string dir, Dictionary<string, string?> cache)
    {
        var chain = new List<string>();
        string? found = null;
        for (var d = dir; d is not null; d = Path.GetDirectoryName(d))
        {
            if (cache.TryGetValue(d, out var c)) { found = c; break; }
            chain.Add(d);
            // an extracted package: global-packages layout has the .nuspec, packages.config layout (packages/Id.Version) the .nupkg
            if (Directory.EnumerateFiles(d, "*.nuspec").Any() || Directory.EnumerateFiles(d, "*.nupkg").Any()) { found = d; break; }
        }
        foreach (var d in chain) cache[d] = found;
        return found;
    }

    private (Project project, string? tf) PickFramework(List<(Project project, string? tf)> variants)
    {
        if (variants.Count == 1) return variants[0];
        // the framework matching --framework when given, otherwise the most modern one
        if (_opt.FrameworkExplicit && Tfm.Parse(_opt.Framework).TryPickBest(variants, v => Tfm.Parse(v.tf), out var best, out var exact) && exact)
            return best;
        static int Rank(Tfm t) => t.Family switch { "net" => 4, "netcoreapp" => 3, "netstandard" => 2, "netfx" => 1, _ => 0 };
        return variants.OrderByDescending(v => Rank(Tfm.Parse(v.tf))).ThenByDescending(v => Tfm.Parse(v.tf).Version)
                       .ThenBy(v => Tfm.Parse(v.tf).Platform.Length).First();
    }

    /// <summary>
    /// Groups the compilations' metadata references by NuGet package: a reference belongs to the package whose folder
    /// (the one holding the .nuspec) contains it. Framework reference packs (dotnet/packs/*.Ref) are platform, not packages.
    /// </summary>
    private void ReadPackages(List<(ProjectOutput proj, string tf, string dll)> refs, string solutionDir)
    {
        var folderCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var hits = new Dictionary<string, Dictionary<string, PackageHit>>(StringComparer.OrdinalIgnoreCase); // id → version → hit
        var projectDlls = _result.Projects.Where(p => p.TargetPath is not null).Select(p => Path.GetFileNameWithoutExtension(p.TargetPath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (proj, tf, dll) in refs)
        {
            var pkgDir = PackageFolderOf(Path.GetDirectoryName(dll)!, folderCache);
            if (pkgDir is null)
            {
                // not a package: a framework assembly, another project's output, or a local library
                if (IsUnder(dll, solutionDir) && !projectDlls.Contains(Path.GetFileNameWithoutExtension(dll)) && !_result.LooseAssemblies.Contains(dll, StringComparer.OrdinalIgnoreCase)
                    && !dll.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    && !dll.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    _result.LooseAssemblies.Add(dll);
                continue;
            }
            var md = PackageResolver.ReadNuspecMetadata(pkgDir);
            string id, version;
            if (md is not null) { id = NupkgReader.Val(md, "id")!; version = NupkgReader.Val(md, "version")!; }
            else
            {
                try { (id, version) = NupkgReader.ReadIdentity(Directory.EnumerateFiles(pkgDir, "*.nupkg").First()); }
                catch { (id, version) = (Path.GetFileName(Path.GetDirectoryName(pkgDir)!), Path.GetFileName(pkgDir)); }
            }
            if (IsFrameworkPack(pkgDir, id)) continue;
            if (NuVersion.TryParse(version, out var nv)) version = nv.Normalized;

            if (!hits.TryGetValue(id, out var byVersion)) hits[id] = byVersion = new(StringComparer.OrdinalIgnoreCase);
            if (!byVersion.TryGetValue(version, out var hit)) byVersion[version] = hit = new PackageHit { Id = id, Version = version, Folder = pkgDir };
            hit.Dlls.Add(dll);
            hit.Projects.Add(proj.Name);
            if (tf.Length > 0) hit.ProjectTfms.Add(tf);
            var rel = Path.GetRelativePath(pkgDir, dll).Split(Path.DirectorySeparatorChar, '/');
            if (rel.Length >= 3 && rel[0] is "lib" or "ref") hit.Tfm ??= rel[1];
        }

        // keep the highest version when projects disagree (that's what an application loads)
        var picked = new Dictionary<string, PackageHit>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, byVersion) in hits)
        {
            var versions = byVersion.Values.OrderByDescending(h => NuVersion.TryParse(h.Version, out var v) ? v : null).ToList();
            if (versions.Count > 1)
                Warn($"{id}: projects use different versions ({string.Join(", ", versions.Select(v => v.Version))}); analyzing {versions[0].Version}.");
            foreach (var other in versions.Skip(1)) foreach (var p in other.Projects) versions[0].Projects.Add(p);
            picked[id] = versions[0];
        }

        // dependency edges from the nuspec dependency groups (for the framework the projects compile for)
        var deps = new Dictionary<string, List<PackageDependency>>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in picked.Values)
        {
            var list = new List<PackageDependency>();
            var md = PackageResolver.ReadNuspecMetadata(h.Folder);
            var depsEl = md?.Elements().FirstOrDefault(e => e.Name.LocalName == "dependencies");
            if (depsEl is not null)
            {
                var groups = depsEl.Elements().Where(e => e.Name.LocalName == "group").ToList();
                IEnumerable<XElement> els = depsEl.Elements().Where(e => e.Name.LocalName == "dependency");
                if (groups.Count > 0)
                {
                    var target = Tfm.Parse(h.ProjectTfms.FirstOrDefault() ?? _opt.Framework);
                    els = target.TryPickBest(groups, x => Tfm.Parse(x.Attribute("targetFramework")?.Value), out var g, out _)
                        ? g.Elements().Where(e => e.Name.LocalName == "dependency") : Enumerable.Empty<XElement>();
                }
                foreach (var d in els)
                    if (d.Attribute("id")?.Value is { Length: > 0 } did && list.All(x => !x.Id.Equals(did, StringComparison.OrdinalIgnoreCase)))
                        list.Add(new PackageDependency(did, d.Attribute("version")?.Value ?? "")
                        {
                            Excluded = PackageResolver.IsExcluded(did, _opt.Excludes),
                            Resolved = picked.TryGetValue(did, out var r) ? r.Version : null,
                        });
            }
            deps[h.Id] = list;
        }

        // direct references: from NuGet's restore result when available, otherwise the packages no other package depends on
        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proj in _result.Projects)
        {
            var d = DirectPackagesFromAssets(proj);
            if (d is null) continue;
            foreach (var (id, v) in d) { proj.DirectPackages[id] = picked.TryGetValue(id, out var h) ? h.Version : v; direct.Add(id); }
        }
        var dependedOn = deps.Values.SelectMany(l => l).Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var h in picked.Values.Where(h => !dependedOn.Contains(h.Id)))
        {
            direct.Add(h.Id);
            foreach (var pn in h.Projects)
                if (_result.Projects.FirstOrDefault(p => p.Name == pn) is { } proj && !proj.DirectPackages.ContainsKey(h.Id)) proj.DirectPackages[h.Id] = h.Version;
        }

        // depth = distance from a direct reference
        var depth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (var id in direct.Where(picked.ContainsKey)) { depth[id] = 0; queue.Enqueue(id); }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var d in deps.TryGetValue(id, out var l) ? l : new())
                if (picked.ContainsKey(d.Id) && !depth.ContainsKey(d.Id)) { depth[d.Id] = depth[id] + 1; queue.Enqueue(d.Id); }
        }

        foreach (var h in picked.Values.OrderBy(h => depth.GetValueOrDefault(h.Id)).ThenBy(h => h.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (PackageResolver.IsExcluded(h.Id, _opt.Excludes)) continue;
            var dpt = depth.GetValueOrDefault(h.Id);
            if ((_opt.NoDependencies && dpt > 0) || (_opt.MaxDepth >= 0 && dpt > _opt.MaxDepth)) continue;
            var pkg = new ResolvedPackage
            {
                Id = h.Id,
                Version = h.Version,
                Depth = dpt,
                Root = direct.Contains(h.Id),
                Source = "restore:" + h.Folder,
                ChosenFramework = h.Tfm,
            };
            var md = PackageResolver.ReadNuspecMetadata(h.Folder);
            if (md is not null) PackageResolver.ApplyMetadata(pkg, md);
            pkg.Dependencies.AddRange(deps[h.Id]);
            foreach (var p in h.Projects.Where(p => _result.Projects.Any(x => x.Name == p && x.DirectPackages.ContainsKey(h.Id)))) pkg.DependedOnBy.Add(p);
            foreach (var (other, l) in deps) if (l.Any(d => d.Id.Equals(h.Id, StringComparison.OrdinalIgnoreCase))) pkg.DependedOnBy.Add(other);
            // the compile-time assemblies (ref/ when the package has one) are exactly the public surface the code sees
            foreach (var dll in h.Dlls) pkg.Assemblies.Add(new AssemblyFile(dll, PackageResolver.FindXmlDoc(dll, h.Folder), Path.GetDirectoryName(dll)!));
            _result.Packages.Add(pkg);
        }
    }

    // ------------------------------------------------------------------------------------------------ main flow

    private async Task RunAsync()
    {
        var slnPath = _result.SolutionPath;
        var listed = ReadSolutionProjects(slnPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!_opt.NoRestore)
        {
            // MSBuildWorkspace evaluates projects but does not restore them; without a restore the package references are unknown.
            _log($"Restoring {Path.GetFileName(slnPath)} (dotnet restore)...");
            var (code, errors) = await RunDotnetAsync(new() { "restore", slnPath, "-nologo", "-v:quiet", $"-p:Configuration={_opt.Configuration}" });
            if (code != 0) { foreach (var e in errors.Take(20)) Warn("restore: " + e); Warn("Restore did not fully succeed; some package references may be missing."); }
        }

        _log($"Loading {Path.GetFileName(slnPath)} with Roslyn's MSBuildWorkspace ({_opt.Configuration})...");
        var props = new Dictionary<string, string> { ["Configuration"] = _opt.Configuration };
        using var ws = MSBuildWorkspace.Create(props);
        var loaded = 0;
        var solution = await ws.OpenSolutionAsync(slnPath, progress: new Progress<ProjectLoadProgress>(p =>
        {
            if (p.Operation == ProjectLoadOperation.Resolve) { loaded++; if (!_opt.Quiet && loaded % 10 == 0) _log($"  {loaded} project(s) loaded..."); }
        }));
        foreach (var d in ws.Diagnostics.Where(d => d.Kind == WorkspaceDiagnosticKind.Failure).Select(d => d.Message).Distinct().Take(30))
            Warn("workspace: " + d);

        // Documentation comments are parsed only when a project generates docs; turn parsing on for every project so that
        // the emitted XML documentation is complete. This changes nothing else in the compilation.
        foreach (var pid in solution.ProjectIds.ToList())
        {
            var po = solution.GetProject(pid)!.ParseOptions;
            if (po is not null && po.DocumentationMode < DocumentationMode.Parse)
                solution = solution.WithProjectParseOptions(pid, po.WithDocumentationMode(DocumentationMode.Parse));
        }

        // A multi-targeted project appears once per framework ("Name(net8.0)"); analyze one of them.
        var byFile = solution.Projects.Where(p => p.FilePath is not null)
            .GroupBy(p => Path.GetFullPath(p.FilePath!), StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var file in listed.Where(f => File.Exists(f) && byFile.All(g => !g.Key.Equals(f, StringComparison.OrdinalIgnoreCase))))
            Warn($"{Path.GetFileName(file)} could not be loaded (unsupported project type, e.g. F#/C++, or evaluation failed).");

        var work = Path.Combine(Path.GetTempPath(), "numodel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        _result.TempDir = work;

        var chosen = new Dictionary<ProjectId, ProjectOutput>();
        foreach (var g in byFile)
        {
            var variants = g.Select(p => (project: p, tf: FrameworkOf(p))).ToList();
            var pick = PickFramework(variants);
            var po = new ProjectOutput
            {
                ProjectPath = g.Key,
                InSolution = listed.Contains(g.Key),
                TargetFramework = pick.tf,
            };
            po.AllFrameworks.AddRange(variants.Select(v => v.tf).OfType<string>().Distinct().OrderBy(x => x));
            if (variants.Count > 1) _log($"  - {po.Name}: {string.Join(", ", po.AllFrameworks)} → analyzing {po.TargetFramework}");
            chosen[pick.project.Id] = po;
        }

        _log($"Compiling {chosen.Count} project(s) from source...");
        var packageRefs = new List<(ProjectOutput proj, string tf, string dll)>();
        var solutionDir = Path.GetDirectoryName(slnPath)!;
        foreach (var (pid, po) in chosen.OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            var project = solution.GetProject(pid)!;
            foreach (var r in project.ProjectReferences)
                if (solution.GetProject(r.ProjectId)?.FilePath is { } rf && !po.ProjectReferences.Contains(Path.GetFullPath(rf), StringComparer.OrdinalIgnoreCase))
                    po.ProjectReferences.Add(Path.GetFullPath(rf));

            Compilation? comp;
            try { comp = await project.GetCompilationAsync(); }
            catch (Exception ex) { Warn($"{po.Name}: cannot compile: {ex.Message}"); continue; }
            if (comp is null) { Warn($"{po.Name}: no compilation (unsupported language)"); continue; }

            try { SourceCollector.Collect(comp, solutionDir, po.Source); }
            catch (Exception ex) { Warn($"{po.Name}: cannot read source locations/comments: {ex.Message}"); }

            if (!_opt.AllPackageTypes)
            {
                try { po.UsedTypes.UnionWith(UsageCollector.Collect(comp)); }
                catch (Exception ex) { Warn($"{po.Name}: cannot collect the types it uses: {ex.Message}"); }
            }

            po.OutputType = comp.Options.OutputKind switch
            {
                OutputKind.ConsoleApplication => "Exe",
                OutputKind.WindowsApplication or OutputKind.WindowsRuntimeApplication => "WinExe",
                _ => "Library",
            };

            foreach (var mr in comp.References.OfType<PortableExecutableReference>())
            {
                if (mr.FilePath is null) continue;
                var name = Path.GetFileNameWithoutExtension(mr.FilePath);
                if (name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) || name.StartsWith("nunit", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Microsoft.VisualStudio.TestPlatform.TestFramework", StringComparison.OrdinalIgnoreCase) || name.StartsWith("TUnit", StringComparison.OrdinalIgnoreCase))
                    po.IsTestProject = true;
                packageRefs.Add((po, po.TargetFramework ?? "", mr.FilePath));
            }

            // Metadata-only emit: every type and member signature (private included) without compiling method bodies,
            // so errors inside bodies (e.g. code the IDE could not fully generate) do not prevent the analysis.
            var dir = Path.Combine(work, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dll = Path.Combine(dir, (comp.AssemblyName ?? po.Name) + ".dll");
            var xml = Path.ChangeExtension(dll, ".xml");
            EmitResult emit;
            await using (var pe = File.Create(dll))
            await using (var doc = File.Create(xml))
                emit = comp.Emit(pe, xmlDocumentationStream: doc, options: new EmitOptions(metadataOnly: true, includePrivateMembers: true));
            if (emit.Success)
            {
                po.TargetPath = dll;
                po.XmlDocPath = xml;
                _log($"  - {po.Name} ({po.TargetFramework})");
            }
            else
            {
                var errs = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                foreach (var e in errs.Take(5)) Warn($"{po.Name}: {e}");
                // fall back to the project's own build output, if it was built before
                if (project.OutputFilePath is { } built && File.Exists(built))
                {
                    po.TargetPath = built;
                    var bxml = Path.ChangeExtension(built, ".xml");
                    po.XmlDocPath = File.Exists(bxml) ? bxml : null;
                    Warn($"{po.Name}: {errs.Count} compile error(s); analyzing its existing build output {built} instead.");
                }
                else Warn($"{po.Name}: {errs.Count} compile error(s) and no build output; not analyzed.");
            }
            _result.Projects.Add(po);
        }

        ReadPackages(packageRefs, solutionDir);
    }

    // ------------------------------------------------------------------------------------------------ dotnet restore

    private async Task<(int code, List<string> errors)> RunDotnetAsync(List<string> args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_result.SolutionPath)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        var errors = new List<string>();
        using var proc = new Process { StartInfo = psi };
        void OnLine(string? line)
        {
            if (line is null || !line.Contains("error", StringComparison.OrdinalIgnoreCase)) return;
            lock (errors) if (!errors.Contains(line.Trim())) errors.Add(line.Trim());
        }
        proc.OutputDataReceived += (_, e) => OnLine(e.Data);
        proc.ErrorDataReceived += (_, e) => OnLine(e.Data);
        try { proc.Start(); }
        catch (Exception ex) { throw new ArgumentException($"Cannot run 'dotnet' (is the .NET SDK installed and on PATH?): {ex.Message}"); }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, errors);
    }

    private void Warn(string w) { _result.Warnings.Add(w); _log("  ! " + w); }

    // ------------------------------------------------------------------------------------------------ NuGet packages

    private sealed class PackageHit
    {
        public readonly SortedSet<string> Dlls = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ProjectTfms = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Projects = new(StringComparer.OrdinalIgnoreCase);
        public required string Folder;
        public required string Id;
        public string? Tfm;
        public required string Version;
    }
}

public sealed class SolutionResult
{
    /// <summary>Assemblies referenced from inside the solution's folder that are neither projects nor packages (e.g. lib/*.dll).</summary>
    public List<string> LooseAssemblies { get; } = new();
    public List<ResolvedPackage> Packages { get; } = new();
    public List<ProjectOutput> Projects { get; } = new();
    public required string SolutionPath { get; init; }
    /// <summary>Temporary folder with the emitted assemblies; delete it once the analysis is done.</summary>
    public string? TempDir { get; set; }
    public List<string> Warnings { get; } = new();
}