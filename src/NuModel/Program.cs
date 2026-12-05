using System.Diagnostics;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace NuModel;

public static class Program
{
    private const string Usage = """
NuModel — visualize the object-oriented model behind NuGet packages.

USAGE
  numodel analyze <input>... [options]     Build a model and write an interactive viewer (.html) and/or JSON
  numodel viewer [-o viewer.html]          Write an empty viewer that can open model .json files

INPUTS (any mix)
  Package.Id                    latest stable version from the sources
  Package.Id@1.2.3              exact version  (ranges allowed: "Id@[1.0,2.0)")
  path/to/file.nupkg            a local package file
  path/to/Project.csproj        all <PackageReference>s of a project (Central Package Management supported)
  path/to/Solution.slnx         source mode: every project of the solution (and the projects they reference) is
                                loaded with Roslyn's MSBuildWorkspace (the installed .NET SDK evaluates it), compiled
                                in memory and analyzed with ALL its types and members (public and non-public), plus
                                every NuGet package the compilations reference (public API; framework packs skipped).
                                .sln files work the same way
  path/to/folder                every .nupkg in the folder (or every .dll if there are none)
  path/to/Assembly.dll          a single assembly (+ its .xml documentation next to it)

OPTIONS
  -o, --output <file.json>      write the model as JSON
      --html <file.html>        write a self-contained interactive viewer (default: numodel.html if no -o)
  -f, --framework <tfm>         target framework used to pick lib/ref folders and dependency groups (default net8.0)
  -s, --source <url|folder>     package source; repeatable (default https://api.nuget.org/v3/index.json)
      --no-deps                 analyze only the given packages, not their dependencies
      --depth <n>               max dependency depth to follow (0 = roots only)
      --exclude <p1;p2*>        package ids to skip (wildcard suffix *). Default excludes framework packages:
                                System.*;Microsoft.NETCore.*;NETStandard.Library;Microsoft.Bcl.*;runtime.* ...
      --include-system          do not exclude any package
      --nonpublic               include internal/private types and members (of packages too, in solution mode)
  -c, --configuration <name>    solution mode: build configuration (default Debug)
      --no-restore              solution mode: don't run 'dotnet restore' before loading the solution
      --all-package-types       solution mode: include every public type of the packages, not only the ones the
                                solution's code uses directly
      --no-patterns             don't detect design patterns
      --prerelease              allow prerelease versions when resolving
      --cache <dir>             download/extract cache (default ~/.numodel/cache)
      --no-global-packages      ignore ~/.nuget/packages
      --title <text>            title shown in the viewer
      --open                    open the generated viewer in the default browser
  -q, --quiet                   less output

EXAMPLES
  numodel analyze Microsoft.Extensions.Logging Microsoft.Extensions.Logging.Console --open
  numodel analyze MediatR@12.4.1 FluentValidation -o model.json --html model.html
  numodel analyze ./src/MyApp/MyApp.csproj --depth 1
  numodel analyze ./MySolution.slnx --open
""";

    /// <summary>Reads PackageReference items from a project file, honoring Directory.Packages.props.</summary>
    private static readonly string[] InputExtensions = [".nupkg", ".dll", ".exe", ".slnx", ".sln", ".csproj", ".fsproj", ".vbproj", ".props"];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.WriteLine(Usage); return 0; }

        try
        {
            switch (args[0])
            {
                case "viewer":
                    {
                        var outPath = "viewer.html";
                        for (int i = 1; i < args.Length; i++) if (args[i] is "-o" or "--output" && i + 1 < args.Length) outPath = args[++i];
                        File.WriteAllText(outPath, ViewerTemplate());
                        Console.WriteLine($"Viewer written to {Path.GetFullPath(outPath)}");
                        return 0;
                    }
                case "analyze":
                    return await Analyze(ParseOptions(args.Skip(1).ToArray()));
                default:
                    // allow "numodel <inputs>" as a shortcut for analyze
                    return await Analyze(ParseOptions(args));
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine("Run 'numodel --help' for usage.");
            return 2;
        }
    }

    private static async Task<int> Analyze(Options opt)
    {
        void Log(string s) { if (!opt.Quiet) Console.WriteLine(s); }
        var sw = Stopwatch.StartNew();

        var packageRefs = new List<(string id, string? version)>();
        var nupkgs = new List<string>();
        var assemblies = new List<string>();
        var solutions = new List<string>();

        foreach (var input in opt.Inputs)
        {
            if (File.Exists(input))
            {
                var ext = Path.GetExtension(input).ToLowerInvariant();
                switch (ext)
                {
                    case ".nupkg": nupkgs.Add(Path.GetFullPath(input)); break;
                    case ".dll": case ".exe": assemblies.Add(Path.GetFullPath(input)); break;
                    case ".slnx": case ".sln": solutions.Add(Path.GetFullPath(input)); break;
                    case ".csproj":
                    case ".fsproj":
                    case ".vbproj":
                    case ".props":
                        packageRefs.AddRange(ReadProject(input, opt, Log)); break;
                    default: throw new ArgumentException($"Unsupported input file type: {input}");
                }
            }
            else if (Directory.Exists(input))
            {
                var pk = Directory.GetFiles(input, "*.nupkg").Where(f => !f.EndsWith(".symbols.nupkg")).ToList();
                if (pk.Count > 0) nupkgs.AddRange(pk.Select(Path.GetFullPath));
                else assemblies.AddRange(Directory.GetFiles(input, "*.dll").Select(Path.GetFullPath));
            }
            else if (LooksLikePath(input))
            {
                // A mistyped path must not be looked up on the package feeds as a package id.
                throw new ArgumentException($"Input not found: {Path.GetFullPath(input)}");
            }
            else
            {
                var at = input.IndexOf('@');
                packageRefs.Add(at > 0 ? (input[..at], input[(at + 1)..]) : (input, null));
            }
        }

        var analyzer = new Analyzer(opt, Log);
        var model = analyzer.Model;
        List<ResolvedPackage> packages = new();
        var projects = new List<ProjectOutput>();
        var tempDirs = new List<string>();
        // solution mode: package/library assemblies whose types are kept only when the solution's code reaches them
        var usageFiltered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return await AnalyzeCore();
        }
        finally
        {
            foreach (var d in tempDirs) { try { Directory.Delete(d, true); } catch { /* temp folder; best effort */ } }
        }

        async Task<int> AnalyzeCore()
        {

            // Solution mode: on-disk projects (all visibilities) + the NuGet packages they use (from NuGet's restore result).
            foreach (var sln in solutions)
            {
                var sr = await SolutionLoader.LoadAsync(sln, opt, Log);
                if (sr.TempDir is not null) tempDirs.Add(sr.TempDir);
                model.Warnings.AddRange(sr.Warnings);
                foreach (var p in sr.Projects)
                    if (!projects.Any(x => x.ProjectPath.Equals(p.ProjectPath, StringComparison.OrdinalIgnoreCase))) projects.Add(p);
                foreach (var p in sr.Packages)
                {
                    var existing = packages.FindIndex(x => x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase));
                    if (existing < 0) packages.Add(p);
                    else if (NuVersion.Parse(p.Version).CompareTo(NuVersion.Parse(packages[existing].Version)) > 0) packages[existing] = p;
                }
                // libraries referenced by path from inside the solution folder (not projects, not packages)
                foreach (var dll in sr.LooseAssemblies)
                    if (!assemblies.Contains(dll, StringComparer.OrdinalIgnoreCase)) assemblies.Add(dll);
            }
            if (solutions.Count > 0)
            {
                // packages used by the solution's projects are the "requested" ones; the rest are dependencies
                var direct = projects.SelectMany(p => p.DirectPackages.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var p in packages) p.Root = direct.Contains(p.Id);
                if (!opt.AllPackageTypes)
                {
                    foreach (var p in packages) usageFiltered.Add(p.Id);
                    foreach (var dll in assemblies) usageFiltered.Add(Path.GetFileNameWithoutExtension(dll));
                    analyzer.KeepOnlyUsed(usageFiltered, projects.SelectMany(p => p.UsedTypes));
                }
                Log($"Solution: {projects.Count} projects, {packages.Count} NuGet packages with assemblies to analyze");
            }

            if (packageRefs.Count > 0 || nupkgs.Count > 0)
            {
                Log($"Resolving packages for {opt.Framework}...");
                var resolver = new PackageResolver(opt, Log);
                foreach (var p in await resolver.ResolveAsync(packageRefs, nupkgs))
                    if (!packages.Any(x => x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase))) packages.Add(p);
                model.Warnings.AddRange(resolver.Warnings);
            }

            Log("Reading assemblies...");
            // the solution's own code first, so its assemblies win if a package ships an assembly with the same name
            foreach (var p in projects.Where(p => p.Built))
            {
                foreach (var (k, v) in p.Source) analyzer.Source.TryAdd(k, v);
                try { analyzer.AddAssembly(p.TargetPath!, p.XmlDocPath, p.Name, includeNonPublic: true); }
                catch (Exception ex) { model.Warnings.Add($"{p.Name}: cannot read {Path.GetFileName(p.TargetPath)}: {ex.Message}"); }
            }
            foreach (var p in packages)
                foreach (var asm in p.Assemblies)
                {
                    try { analyzer.AddAssembly(asm.DllPath, asm.XmlPath, p.Id); }
                    catch (Exception ex) { model.Warnings.Add($"{p.Id}: cannot read {Path.GetFileName(asm.DllPath)}: {ex.Message}"); }
                }
            foreach (var dll in assemblies)
            {
                var xml = Path.ChangeExtension(dll, ".xml");
                // a loose assembly is presented as its own "package" so grouping and coloring still work
                try { analyzer.AddAssembly(dll, File.Exists(xml) ? xml : null, Path.GetFileNameWithoutExtension(dll)); }
                catch (Exception ex) { model.Warnings.Add($"Cannot read {dll}: {ex.Message}"); }
            }

            analyzer.Complete();

            if (usageFiltered.Count > 0)
            {
                // packages (and loose libraries) the solution's code doesn't use directly carry no types: leave them out
                var withTypes = model.Types.Select(t => t.Pkg).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unused = usageFiltered.Where(id => !withTypes.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                packages.RemoveAll(p => unused.Contains(p.Id));
                assemblies.RemoveAll(a => unused.Contains(Path.GetFileNameWithoutExtension(a)));
                model.Assemblies.RemoveAll(a => a.Package is not null && unused.Contains(a.Package));
                if (unused.Count > 0) Log($"{unused.Count} package(s)/libraries are not used directly by the solution's code and are left out");
            }

            var patterns = opt.NoPatterns ? 0 : PatternDetector.Detect(model);
            model.Options["patterns"] = opt.NoPatterns ? "off" : patterns.ToString();
            if (patterns > 0) Log($"Design patterns: {patterns} finding(s) on {model.Types.Count(t => t.Patterns is not null)} types");

            var projectTfms = projects.Select(p => p.TargetFramework).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            model.Framework = solutions.Count > 0 && projectTfms.Count > 0 ? string.Join(", ", projectTfms) : opt.Framework;
            model.Title = opt.Title ?? (solutions.Count > 0
                ? string.Join(", ", solutions.Select(Path.GetFileNameWithoutExtension))
                : string.Join(", ", packages.Where(p => p.Root).Select(p => p.Id).Concat(assemblies.Select(Path.GetFileNameWithoutExtension)).Take(4))
                  + (packages.Count(p => p.Root) + assemblies.Count > 4 ? ", …" : ""));
            model.Options["nonpublic"] = solutions.Count > 0 ? (opt.IncludeNonPublic ? "true" : "projects") : opt.IncludeNonPublic.ToString().ToLowerInvariant();
            if (solutions.Count > 0) model.Options["packageTypes"] = opt.AllPackageTypes ? "all public" : "public types used directly by the solution";
            if (solutions.Count > 0) model.Options["configuration"] = opt.Configuration;
            if (solutions.Count > 0) model.Options["sourceRoot"] = Path.GetDirectoryName(solutions[0])!;
            model.Options["dependencies"] = opt.NoDependencies ? "none" : opt.MaxDepth >= 0 ? $"depth {opt.MaxDepth}" : "all";
            model.Options["excludes"] = string.Join(";", opt.Excludes);
            model.Packages = packages.Select(p => new PackageDto
            {
                Id = p.Id,
                Version = p.Version,
                Root = p.Root,
                Depth = p.Depth,
                Tfm = p.ChosenFramework,
                Description = p.Description,
                Authors = p.Authors,
                ProjectUrl = p.ProjectUrl,
                RepositoryUrl = p.RepositoryUrl,
                License = p.License,
                Source = p.Source,
                Dependencies = p.Dependencies.Select(d => new DepDto { Id = d.Id, Range = d.Range, Resolved = d.Resolved, Excluded = d.Excluded }).ToList(),
                UsedBy = p.DependedOnBy.OrderBy(x => x).ToList(),
                Assemblies = p.Assemblies.Select(a => Path.GetFileNameWithoutExtension(a.DllPath)).ToList(),
            }).ToList();
            // on-disk projects are presented as packages too (grouping, colors, dependency graph), marked with source "project:"
            var projectByPath = projects.ToDictionary(p => p.ProjectPath, StringComparer.OrdinalIgnoreCase);
            var analyzedIds = model.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var projectDtos = new List<PackageDto>();
            foreach (var p in projects.Where(p => p.Built))
            {
                var asm = model.Assemblies.FirstOrDefault(a => a.Package == p.Name);
                var dto = new PackageDto
                {
                    Id = p.Name,
                    Version = asm?.Version ?? "",
                    Root = p.InSolution,
                    Depth = 0,
                    Tfm = p.TargetFramework,
                    Description = (p.IsTestProject ? "Test project" : p.OutputType is "Exe" or "WinExe" ? "Application project" : "Project")
                                  + (p.InSolution ? "" : " (referenced, not listed in the solution)")
                                  + (p.AllFrameworks.Count > 1 ? $"; targets {string.Join(", ", p.AllFrameworks)}" : ""),
                    Source = "project:" + Path.GetRelativePath(Path.GetDirectoryName(solutions[0])!, p.ProjectPath),
                    Assemblies = asm is null ? new() : new() { asm.Name },
                };
                foreach (var r in p.ProjectReferences)
                    dto.Dependencies.Add(new DepDto { Id = Path.GetFileNameWithoutExtension(r), Range = "project", Resolved = projectByPath.TryGetValue(r, out var rp) && rp.Built ? "project" : null });
                foreach (var (id, v) in p.DirectPackages.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                    dto.Dependencies.Add(new DepDto { Id = id, Range = v, Resolved = analyzedIds.Contains(id) ? v : null });
                dto.UsedBy = projects.Where(x => x.ProjectReferences.Contains(p.ProjectPath, StringComparer.OrdinalIgnoreCase)).Select(x => x.Name).OrderBy(x => x).ToList();
                projectDtos.Add(dto);
            }
            model.Packages.InsertRange(0, projectDtos);
            var packageIds = model.Packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var a in model.Assemblies.Where(a => a.Package is not null && !packageIds.Contains(a.Package)))
                model.Packages.Add(new PackageDto { Id = a.Package!, Version = a.Version, Root = true, Source = "assembly", Assemblies = new() { a.Name } });

            var json = JsonSerializer.Serialize(model, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                Encoder = JavaScriptEncoder.Default, // escapes <, >, & so the JSON is safe inside <script>
            });

            var members = model.Types.Sum(t => t.Members.Count);
            Log($"Model: {model.Packages.Count} packages, {model.Assemblies.Count} assemblies, {model.Types.Count} types, {members} members, {model.Externals.Count} external types ({sw.Elapsed.TotalSeconds:0.0}s)");
            if (model.Warnings.Count > 0) Log($"{model.Warnings.Count} warning(s) — see the viewer's Packages panel.");

            if (opt.Output is not null)
            {
                File.WriteAllText(opt.Output, json);
                Log($"JSON   → {Path.GetFullPath(opt.Output)}");
            }
            if (opt.Html is not null)
            {
                var html = ViewerTemplate().Replace("<script id=\"model-data\" type=\"application/json\"></script>",
                    "<script id=\"model-data\" type=\"application/json\">" + json + "</script>");
                File.WriteAllText(opt.Html, html);
                Log($"Viewer → {Path.GetFullPath(opt.Html)}");
                if (opt.Open)
                {
                    try { Process.Start(new ProcessStartInfo(Path.GetFullPath(opt.Html)) { UseShellExecute = true }); }
                    catch (Exception ex) { Log("Could not open browser: " + ex.Message); }
                }
            }
            return model.Types.Count > 0 ? 0 : 1;
        }
    }

    /// <summary>Package ids never contain path separators or end in one of the input file extensions.</summary>
    private static bool LooksLikePath(string input) =>
        input.IndexOfAny(['/', '\\']) >= 0 || InputExtensions.Any(e => input.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static Options ParseOptions(string[] a)
    {
        var o = new Options();
        string Next(ref int i) => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"Missing value for {a[i]}");
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "-o": case "--output": o.Output = Next(ref i); break;
                case "--html": o.Html = Next(ref i); break;
                case "-f": case "--framework": o.Framework = Next(ref i); o.FrameworkExplicit = true; break;
                case "-s": case "--source": o.Sources.Add(Next(ref i)); break;
                case "--no-deps": o.NoDependencies = true; break;
                case "--depth": o.MaxDepth = int.Parse(Next(ref i)); break;
                case "--exclude": o.Excludes = Next(ref i).Split(';', ',', StringSplitOptions.RemoveEmptyEntries).ToList(); break;
                case "--include-system": o.Excludes = new(); break;
                case "--nonpublic": o.IncludeNonPublic = true; break;
                case "--prerelease": o.Prerelease = true; break;
                case "--cache": o.CacheDir = Next(ref i); break;
                case "--no-global-packages": o.NoGlobalPackages = true; break;
                case "-c": case "--configuration": o.Configuration = Next(ref i); break;
                case "--no-restore": o.NoRestore = true; break;
                case "--all-package-types": o.AllPackageTypes = true; break;
                case "--no-patterns": o.NoPatterns = true; break;
                case "--title": o.Title = Next(ref i); break;
                case "--open": o.Open = true; break;
                case "-q": case "--quiet": o.Quiet = true; break;
                default:
                    if (a[i].StartsWith('-')) throw new ArgumentException($"Unknown option {a[i]}");
                    o.Inputs.Add(a[i]);
                    break;
            }
        }
        if (o.Inputs.Count == 0) throw new ArgumentException("No inputs given.");
        if (o.Output is null && o.Html is null) o.Html = "numodel.html";
        return o;
    }

    private static IEnumerable<(string id, string? version)> ReadProject(string path, Options opt, Action<string> log)
    {
        var doc = XDocument.Load(path);
        var all = doc.Descendants().ToList();
        if (!opt.FrameworkExplicit)
        {
            var tf = all.FirstOrDefault(e => e.Name.LocalName == "TargetFramework")?.Value
                     ?? all.FirstOrDefault(e => e.Name.LocalName == "TargetFrameworks")?.Value.Split(';')[0];
            if (!string.IsNullOrWhiteSpace(tf) && !tf.Contains("$(")) { opt.Framework = tf.Trim(); log($"Using target framework {opt.Framework} from {Path.GetFileName(path)}"); }
        }

        var central = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        while (dir is not null)
        {
            var props = Path.Combine(dir, "Directory.Packages.props");
            if (File.Exists(props))
            {
                foreach (var pv in XDocument.Load(props).Descendants().Where(e => e.Name.LocalName == "PackageVersion"))
                {
                    var id = pv.Attribute("Include")?.Value; var v = pv.Attribute("Version")?.Value;
                    if (id is not null && v is not null) central.TryAdd(id, v);
                }
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }

        foreach (var pr in all.Where(e => e.Name.LocalName == "PackageReference"))
        {
            var id = pr.Attribute("Include")?.Value ?? pr.Attribute("Update")?.Value;
            if (string.IsNullOrEmpty(id)) continue;
            var v = pr.Attribute("VersionOverride")?.Value ?? pr.Attribute("Version")?.Value
                    ?? pr.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value
                    ?? (central.TryGetValue(id, out var cv) ? cv : null);
            if (v is not null && v.Contains("$(")) v = null;
            // a plain version in a PackageReference means ">= v"; NuGet picks the lowest match, i.e. v itself
            yield return (id, v is null ? null : (v.StartsWith('[') || v.StartsWith('(') || v.Contains('*') ? v : $"[{v}]"));
        }
    }

    private static string ViewerTemplate()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("NuModel.viewer.html")
                      ?? throw new InvalidOperationException("Viewer template resource missing.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}

public sealed class Options
{

    /// <summary>Framework/runtime packages that would otherwise swamp the model; their types still appear as external references.</summary>
    public static readonly string[] DefaultExcludes =
    {
        "System.*", "Microsoft.NETCore.*", "NETStandard.Library", "Microsoft.CSharp", "Microsoft.VisualBasic",
        "Microsoft.Win32.*", "runtime.*", "Microsoft.Bcl.*", "Microsoft.SourceLink.*", "Microsoft.Build.Tasks.Git",
        // SDK / test-host tooling that solutions pull in through the build rather than through their code
        "Microsoft.NET.Test.Sdk", "Microsoft.TestPlatform.*", "Microsoft.CodeCoverage", "Microsoft.NET.ILLink.Tasks",
        "Microsoft.DotNet.ILCompiler", "Microsoft.NET.Sdk.*", "Microsoft.Net.Compilers.*", "Microsoft.Testing.*",
        "MSTest.TestAdapter", "xunit.runner.*", "NUnit3TestAdapter", "coverlet.*",
    };
    /// <summary>Solution mode: analyze every public type of the packages instead of only the ones the solution uses directly.</summary>
    public bool AllPackageTypes { get; set; }
    public string CacheDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".numodel", "cache");
    /// <summary>Solution mode: build configuration used for the projects (default Debug).</summary>
    public string Configuration { get; set; } = "Debug";
    public List<string> Excludes { get; set; } = DefaultExcludes.ToList();
    public string Framework { get; set; } = "net8.0";
    public bool FrameworkExplicit { get; set; }
    public string? Html { get; set; }
    public bool IncludeNonPublic { get; set; }
    public List<string> Inputs { get; } = new();
    public int MaxDepth { get; set; } = -1;
    public bool NoDependencies { get; set; }
    public bool NoGlobalPackages { get; set; }
    public bool NoPatterns { get; set; }
    /// <summary>Solution mode: skip 'dotnet restore' before loading the solution.</summary>
    public bool NoRestore { get; set; }
    public bool Open { get; set; }
    public string? Output { get; set; }
    public bool Prerelease { get; set; }
    public bool Quiet { get; set; }
    public List<string> Sources { get; } = new();
    public string? Title { get; set; }
}