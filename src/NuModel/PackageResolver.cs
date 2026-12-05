using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;

namespace NuModel;

public sealed record PackageDependency(string Id, string Range)
{
    public string? Resolved { get; set; }
    public bool Excluded { get; set; }
}

public sealed record AssemblyFile(string DllPath, string? XmlPath, string Folder);

public sealed class ResolvedPackage
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public bool Root { get; set; }
    public int Depth { get; set; }
    public string? Description { get; set; }
    public string? Authors { get; set; }
    public string? ProjectUrl { get; set; }
    public string? RepositoryUrl { get; set; }
    public string? License { get; set; }
    public string? Tags { get; set; }
    public string? Source { get; set; }
    public string? ChosenFramework { get; set; }
    public bool FrameworkExact { get; set; } = true;
    public List<PackageDependency> Dependencies { get; } = new();
    public List<AssemblyFile> Assemblies { get; } = new();
    public HashSet<string> DependedOnBy { get; } = new(StringComparer.OrdinalIgnoreCase);
}

interface IPackageSource
{
    string Name { get; }
    Task<IReadOnlyList<NuVersion>> GetVersionsAsync(string id);
    /// <summary>Returns a folder with the extracted package content (.nuspec, lib/, ref/), or null.</summary>
    Task<string?> GetPackageFolderAsync(string id, NuVersion version);
}

/// <summary>The local NuGet global-packages folder (~/.nuget/packages), already extracted.</summary>
sealed class GlobalPackagesSource(string root) : IPackageSource
{
    public string Name => "global-packages:" + root;

    public Task<IReadOnlyList<NuVersion>> GetVersionsAsync(string id)
    {
        var dir = Path.Combine(root, id.ToLowerInvariant());
        IReadOnlyList<NuVersion> list = !Directory.Exists(dir) ? Array.Empty<NuVersion>() :
            Directory.GetDirectories(dir)
                .Where(d => Directory.EnumerateFiles(d, "*.nuspec").Any())
                .Select(d => NuVersion.TryParse(Path.GetFileName(d), out var v) ? v : null)
                .Where(v => v is not null).Cast<NuVersion>().ToList();
        return Task.FromResult(list);
    }

    public Task<string?> GetPackageFolderAsync(string id, NuVersion version)
    {
        var dir = Path.Combine(root, id.ToLowerInvariant(), version.Normalized.ToLowerInvariant());
        return Task.FromResult(Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.nuspec").Any() ? dir : null);
    }
}

/// <summary>A local folder feed containing .nupkg files (flat or nested).</summary>
sealed class LocalFeedSource(string folder, PackageCache cache) : IPackageSource
{
    private Dictionary<string, List<(NuVersion v, string path)>>? _index;
    public string Name => "folder:" + folder;

    private Dictionary<string, List<(NuVersion, string)>> Index()
    {
        if (_index is not null) return _index;
        _index = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*.nupkg", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var (id, ver) = NupkgReader.ReadIdentity(file);
                if (!NuVersion.TryParse(ver, out var v)) continue;
                if (!_index.TryGetValue(id, out var l)) _index[id] = l = new();
                l.Add((v, file));
            }
            catch { /* ignore unreadable package */ }
        }
        return _index;
    }

    public Task<IReadOnlyList<NuVersion>> GetVersionsAsync(string id) =>
        Task.FromResult<IReadOnlyList<NuVersion>>(Index().TryGetValue(id, out var l) ? l.Select(x => x.Item1).ToList() : Array.Empty<NuVersion>());

    public Task<string?> GetPackageFolderAsync(string id, NuVersion version)
    {
        if (!Index().TryGetValue(id, out var l)) return Task.FromResult<string?>(null);
        var hit = l.FirstOrDefault(x => x.Item1.Equals(version));
        return Task.FromResult(hit.Item2 is null ? null : cache.Extract(hit.Item2, id, version.Normalized));
    }
}

/// <summary>A NuGet v3 HTTP feed (nuget.org by default) using the flat-container (PackageBaseAddress) API.</summary>
sealed class HttpV3Source(string indexUrl, HttpClient http, PackageCache cache) : IPackageSource
{
    private string? _base;
    private readonly Dictionary<string, IReadOnlyList<NuVersion>> _versions = new(StringComparer.OrdinalIgnoreCase);
    public string Name => indexUrl;

    private async Task<string> BaseAsync()
    {
        if (_base is not null) return _base;
        using var doc = JsonDocument.Parse(await http.GetStringAsync(indexUrl));
        foreach (var r in doc.RootElement.GetProperty("resources").EnumerateArray())
        {
            var type = r.GetProperty("@type").GetString() ?? "";
            if (type.StartsWith("PackageBaseAddress/3.0.0"))
            {
                _base = r.GetProperty("@id").GetString()!.TrimEnd('/') + "/";
                return _base;
            }
        }
        throw new InvalidOperationException($"Feed {indexUrl} has no PackageBaseAddress resource.");
    }

    public async Task<IReadOnlyList<NuVersion>> GetVersionsAsync(string id)
    {
        if (_versions.TryGetValue(id, out var cached)) return cached;
        var b = await BaseAsync();
        using var resp = await http.GetAsync($"{b}{id.ToLowerInvariant()}/index.json");
        if (!resp.IsSuccessStatusCode) return _versions[id] = Array.Empty<NuVersion>();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var list = json.GetProperty("versions").EnumerateArray()
            .Select(e => NuVersion.TryParse(e.GetString(), out var v) ? v : null)
            .Where(v => v is not null).Cast<NuVersion>().ToList();
        return _versions[id] = list;
    }

    public async Task<string?> GetPackageFolderAsync(string id, NuVersion version)
    {
        var existing = cache.TryGetExtracted(id, version.Normalized);
        if (existing is not null) return existing;
        var b = await BaseAsync();
        var lid = id.ToLowerInvariant();
        var lver = version.Normalized.ToLowerInvariant();
        using var resp = await http.GetAsync($"{b}{lid}/{lver}/{lid}.{lver}.nupkg");
        if (!resp.IsSuccessStatusCode) return null;
        var file = cache.DownloadPath(id, version.Normalized);
        await using (var fs = File.Create(file)) await resp.Content.CopyToAsync(fs);
        return cache.Extract(file, id, version.Normalized);
    }
}

public sealed class PackageCache(string root)
{
    public string Root { get; } = root;

    public string DownloadPath(string id, string ver)
    {
        var dir = Path.Combine(Root, "downloads");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{id.ToLowerInvariant()}.{ver.ToLowerInvariant()}.nupkg");
    }

    public string? TryGetExtracted(string id, string ver)
    {
        var dir = Path.Combine(Root, "extracted", id.ToLowerInvariant(), ver.ToLowerInvariant());
        return File.Exists(Path.Combine(dir, ".complete")) ? dir : null;
    }

    public string Extract(string nupkg, string id, string ver)
    {
        var existing = TryGetExtracted(id, ver);
        if (existing is not null) return existing;
        var dir = Path.Combine(Root, "extracted", id.ToLowerInvariant(), ver.ToLowerInvariant());
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        // ExtractToDirectory rejects entries that would escape the destination folder.
        ZipFile.ExtractToDirectory(nupkg, dir, overwriteFiles: true);
        File.WriteAllText(Path.Combine(dir, ".complete"), nupkg);
        return dir;
    }
}

static class NupkgReader
{
    public static (string id, string version) ReadIdentity(string nupkg)
    {
        using var zip = ZipFile.OpenRead(nupkg);
        var entry = zip.Entries.First(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var md = doc.Root!.Elements().First(e => e.Name.LocalName == "metadata");
        return (Val(md, "id")!, Val(md, "version")!);
    }

    public static string? Val(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
}

public sealed class PackageResolver
{
    private readonly List<IPackageSource> _sources = new();
    private readonly Tfm _target;
    private readonly Options _opt;
    private readonly PackageCache _cache;
    private readonly Action<string> _log;
    private readonly Dictionary<string, IReadOnlyList<NuVersion>> _versionCache = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Warnings { get; } = new();

    public PackageResolver(Options opt, Action<string> log)
    {
        _opt = opt;
        _log = log;
        _target = Tfm.Parse(opt.Framework);
        _cache = new PackageCache(opt.CacheDir);

        var gp = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrEmpty(gp))
            gp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        if (Directory.Exists(gp) && !opt.NoGlobalPackages) _sources.Add(new GlobalPackagesSource(gp));

        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NuModel/1.0");
        var srcs = opt.Sources.Count > 0 ? opt.Sources : new List<string> { "https://api.nuget.org/v3/index.json" };
        foreach (var s in srcs)
        {
            if (Directory.Exists(s)) _sources.Add(new LocalFeedSource(Path.GetFullPath(s), _cache));
            else if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) _sources.Add(new HttpV3Source(s, http, _cache));
            else Warn($"Source '{s}' is neither a folder nor a URL; ignored.");
        }
    }

    private void Warn(string w) { Warnings.Add(w); _log("  ! " + w); }

    public bool IsExcluded(string id) => IsExcluded(id, _opt.Excludes);

    /// <summary>True when <paramref name="id"/> matches one of the exclude patterns (exact id, or prefix with a trailing *).</summary>
    public static bool IsExcluded(string id, IEnumerable<string> excludes)
    {
        foreach (var raw in excludes)
        {
            var p = raw.Trim();
            if (p.Length == 0) continue;
            if (p.EndsWith('*') ? id.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)
                                : id.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private async Task<IReadOnlyList<NuVersion>> VersionsAsync(string id)
    {
        if (_versionCache.TryGetValue(id, out var c)) return c;
        var all = new HashSet<NuVersion>();
        foreach (var s in _sources)
        {
            try { foreach (var v in await s.GetVersionsAsync(id)) all.Add(v); }
            catch (Exception ex) { Warn($"{s.Name}: cannot list versions of {id}: {ex.Message}"); }
        }
        return _versionCache[id] = all.ToList();
    }

    private async Task<(string folder, string source)?> FetchAsync(string id, NuVersion v)
    {
        foreach (var s in _sources)
        {
            try
            {
                var f = await s.GetPackageFolderAsync(id, v);
                if (f is not null) return (f, s.Name);
            }
            catch (Exception ex) { Warn($"{s.Name}: cannot fetch {id} {v}: {ex.Message}"); }
        }
        return null;
    }

    /// <summary>Resolves the root package requests and (optionally) their transitive dependency graph.</summary>
    public async Task<List<ResolvedPackage>> ResolveAsync(IEnumerable<(string id, string? version)> roots, IEnumerable<string> nupkgFiles, bool followDependencies = true)
    {
        var chosen = new Dictionary<string, ResolvedPackage>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string id, NuVersionRange range, int depth, string? parent, string? folder, string? source)>();

        foreach (var file in nupkgFiles)
        {
            var (id, ver) = NupkgReader.ReadIdentity(file);
            var folder = _cache.Extract(file, id, NuVersion.Parse(ver).Normalized);
            queue.Enqueue((id, NuVersionRange.Parse($"[{ver}]"), 0, null, folder, "file:" + file));
        }
        foreach (var (id, version) in roots)
            queue.Enqueue((id, NuVersionRange.Parse(version is null ? "*" : (version.StartsWith('[') || version.StartsWith('(') || version.Contains('*') ? version : $"[{version}]")), 0, null, null, null));

        while (queue.Count > 0)
        {
            var (id, range, depth, parent, presetFolder, presetSource) = queue.Dequeue();
            var isRoot = parent is null;

            if (chosen.TryGetValue(id, out var existing))
            {
                if (parent is not null) existing.DependedOnBy.Add(parent);
                existing.Depth = Math.Min(existing.Depth, depth);
                if (existing.Root || range.Satisfies(NuVersion.Parse(existing.Version))) continue;
            }

            NuVersion? version;
            if (presetFolder is not null) version = range.Min!;
            else
            {
                var versions = await VersionsAsync(id);
                version = range.Pick(versions, _opt.Prerelease || (isRoot && range.Floating && versions.All(v => v.IsPrerelease)));
                if (version is null)
                {
                    Warn($"No version of '{id}' satisfies {(range.Floating ? "latest" : range.ToString())}" +
                         (versions.Count == 0 ? " (package not found in any source)" : ""));
                    continue;
                }
            }

            if (existing is not null)
            {
                var ev = NuVersion.Parse(existing.Version);
                if (version.CompareTo(ev) <= 0) continue; // keep the higher version already chosen
                Warn($"Version conflict for {id}: {ev} -> {version} (required by {parent})");
                chosen.Remove(id);
            }

            string folder; string source;
            if (presetFolder is not null) { folder = presetFolder; source = presetSource!; }
            else
            {
                var f = await FetchAsync(id, version);
                if (f is null) { Warn($"Could not download {id} {version}"); continue; }
                (folder, source) = f.Value;
            }

            _log($"  {new string(' ', depth * 2)}{id} {version}");
            var pkg = LoadPackage(folder, id, version.Normalized);
            pkg.Root = isRoot;
            pkg.Depth = depth;
            pkg.Source = source;
            if (parent is not null) pkg.DependedOnBy.Add(parent);
            if (existing is not null) foreach (var d in existing.DependedOnBy) pkg.DependedOnBy.Add(d);
            chosen[pkg.Id] = pkg;

            if (_opt.NoDependencies || !followDependencies) continue;
            if (_opt.MaxDepth >= 0 && depth + 1 > _opt.MaxDepth) continue;
            foreach (var dep in pkg.Dependencies)
            {
                if (IsExcluded(dep.Id)) { dep.Excluded = true; continue; }
                NuVersionRange r;
                try { r = NuVersionRange.Parse(dep.Range); }
                catch { Warn($"{pkg.Id}: unparsable range '{dep.Range}' for {dep.Id}"); continue; }
                queue.Enqueue((dep.Id, r, depth + 1, pkg.Id, null, null));
            }
        }

        foreach (var p in chosen.Values)
            foreach (var d in p.Dependencies)
                if (chosen.TryGetValue(d.Id, out var r)) d.Resolved = r.Version;

        return chosen.Values.OrderBy(p => p.Depth).ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private ResolvedPackage LoadPackage(string folder, string requestedId, string version)
    {
        var md = ReadNuspecMetadata(folder);
        var pkg = new ResolvedPackage
        {
            Id = (md is null ? null : NupkgReader.Val(md, "id")) ?? requestedId,
            Version = version,
        };
        if (md is not null)
        {
            ApplyMetadata(pkg, md);

            var deps = md.Elements().FirstOrDefault(e => e.Name.LocalName == "dependencies");
            if (deps is not null)
            {
                var groups = deps.Elements().Where(e => e.Name.LocalName == "group").ToList();
                IEnumerable<XElement> depEls;
                if (groups.Count > 0)
                {
                    depEls = _target.TryPickBest(groups, x => Tfm.Parse(x.Attribute("targetFramework")?.Value), out var g, out _)
                        ? g.Elements().Where(e => e.Name.LocalName == "dependency")
                        : Enumerable.Empty<XElement>();
                }
                else depEls = deps.Elements().Where(e => e.Name.LocalName == "dependency");

                foreach (var d in depEls)
                {
                    var did = d.Attribute("id")?.Value;
                    if (string.IsNullOrEmpty(did)) continue;
                    if (pkg.Dependencies.Any(x => x.Id.Equals(did, StringComparison.OrdinalIgnoreCase))) continue;
                    pkg.Dependencies.Add(new PackageDependency(did, d.Attribute("version")?.Value ?? "0.0.0"));
                }
            }
        }

        // Pick assemblies: prefer ref/<tfm> (exact public surface), fall back to lib/<tfm>.
        AddAssemblies(pkg, folder);
        return pkg;
    }

    /// <summary>The &lt;metadata&gt; element of the package's .nuspec, or null.</summary>
    public static XElement? ReadNuspecMetadata(string folder)
    {
        var nuspec = Directory.EnumerateFiles(folder, "*.nuspec").FirstOrDefault();
        if (nuspec is null) return null;
        try { return XDocument.Load(nuspec).Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata"); }
        catch { return null; }
    }

    /// <summary>Copies descriptive nuspec metadata (not dependencies) onto the package.</summary>
    public static void ApplyMetadata(ResolvedPackage pkg, XElement md)
    {
        pkg.Description = NupkgReader.Val(md, "description");
        pkg.Authors = NupkgReader.Val(md, "authors");
        pkg.ProjectUrl = NupkgReader.Val(md, "projectUrl");
        pkg.Tags = NupkgReader.Val(md, "tags");
        pkg.License = NupkgReader.Val(md, "license");
        pkg.RepositoryUrl = md.Elements().FirstOrDefault(e => e.Name.LocalName == "repository")?.Attribute("url")?.Value;
    }

    /// <summary>Finds the XML documentation for <paramref name="dll"/>: next to it first, then anywhere in the package (lib/ vs ref/).</summary>
    public static string? FindXmlDoc(string dll, string packageFolder)
    {
        var dir = Path.GetDirectoryName(dll)!;
        var xmlName = Path.GetFileNameWithoutExtension(dll) + ".xml";
        var xml = Path.Combine(dir, xmlName);
        if (File.Exists(xml)) return xml;
        return Directory.EnumerateFiles(packageFolder, "*.xml", SearchOption.AllDirectories)
            .Where(x => Path.GetFileName(x).Equals(xmlName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => Path.GetFileName(Path.GetDirectoryName(x)) == Path.GetFileName(dir))
            .FirstOrDefault();
    }

    private void AddAssemblies(ResolvedPackage pkg, string folder)
    {
        List<(Tfm tfm, string dir)> Groups(string kind)
        {
            var root = Path.Combine(folder, kind);
            var list = new List<(Tfm, string)>();
            if (!Directory.Exists(root)) return list;
            if (Directory.EnumerateFiles(root, "*.dll").Any()) list.Add((Tfm.Parse("any"), root));
            foreach (var d in Directory.GetDirectories(root))
                if (Directory.EnumerateFiles(d, "*.dll").Any()) list.Add((Tfm.Parse(Path.GetFileName(d)), d));
            return list;
        }

        var hasRef = _target.TryPickBest(Groups("ref"), g => g.tfm, out var refPick, out var refExact);
        var hasLib = _target.TryPickBest(Groups("lib"), g => g.tfm, out var libPick, out var libExact);
        (Tfm tfm, string dir)? chosen = null;
        bool exact = false;
        if (hasRef && refExact) { chosen = refPick; exact = true; }
        else if (hasLib) { chosen = libPick; exact = libExact; }
        else if (hasRef) { chosen = refPick; exact = false; }

        if (chosen is null) return;
        pkg.ChosenFramework = chosen.Value.tfm.Raw.Length == 0 ? "any" : chosen.Value.tfm.Raw;
        pkg.FrameworkExact = exact;
        if (!exact) Warn($"{pkg.Id}: no assets compatible with {_target.Raw}; using '{pkg.ChosenFramework}' instead.");

        var allXml = Directory.EnumerateFiles(folder, "*.xml", SearchOption.AllDirectories).ToList();
        foreach (var dll in Directory.EnumerateFiles(chosen.Value.dir, "*.dll").OrderBy(x => x))
        {
            if (dll.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)) continue;
            var xmlName = Path.GetFileNameWithoutExtension(dll) + ".xml";
            var xml = Path.Combine(chosen.Value.dir, xmlName);
            if (!File.Exists(xml))
            {
                // documentation may live in the lib/ folder while we analyze ref/ (or vice versa)
                xml = allXml.Where(x => Path.GetFileName(x).Equals(xmlName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => Path.GetFileName(Path.GetDirectoryName(x)) == Path.GetFileName(chosen.Value.dir))
                    .FirstOrDefault();
            }
            pkg.Assemblies.Add(new AssemblyFile(dll, xml, chosen.Value.dir));
        }
    }
}
