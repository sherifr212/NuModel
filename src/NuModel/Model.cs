using System.Text.Json.Serialization;

namespace NuModel;

// Compact JSON model consumed by the viewer. Property names are short on purpose:
// large packages produce tens of thousands of members.

public sealed class ModelRoot
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("generator")] public string Generator { get; set; } = "NuModel 1.0";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("created")] public string Created { get; set; } = DateTime.UtcNow.ToString("u");
    [JsonPropertyName("framework")] public string Framework { get; set; } = "";
    [JsonPropertyName("options")] public Dictionary<string, string> Options { get; set; } = new();
    [JsonPropertyName("packages")] public List<PackageDto> Packages { get; set; } = new();
    [JsonPropertyName("assemblies")] public List<AssemblyDto> Assemblies { get; set; } = new();
    [JsonPropertyName("types")] public List<TypeDto> Types { get; set; } = new();
    [JsonPropertyName("externals")] public List<ExternalTypeDto> Externals { get; set; } = new();
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
}

public sealed class PackageDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("root")] public bool Root { get; set; }
    [JsonPropertyName("depth")] public int Depth { get; set; }
    [JsonPropertyName("tfm")] public string? Tfm { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("authors")] public string? Authors { get; set; }
    [JsonPropertyName("projectUrl")] public string? ProjectUrl { get; set; }
    [JsonPropertyName("repositoryUrl")] public string? RepositoryUrl { get; set; }
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("deps")] public List<DepDto> Dependencies { get; set; } = new();
    [JsonPropertyName("usedBy")] public List<string> UsedBy { get; set; } = new();
    [JsonPropertyName("assemblies")] public List<string> Assemblies { get; set; } = new();
}

public sealed class DepDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("range")] public string Range { get; set; } = "";
    [JsonPropertyName("resolved")] public string? Resolved { get; set; }
    [JsonPropertyName("excluded")] public bool Excluded { get; set; }
}

public sealed class AssemblyDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("pkg")] public string? Package { get; set; }
    [JsonPropertyName("hasDocs")] public bool HasDocs { get; set; }
    [JsonPropertyName("refs")] public List<string> References { get; set; } = new();
}

public sealed class TypeDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";            // doc id, e.g. T:Ns.Outer`1.Inner
    [JsonPropertyName("name")] public string Name { get; set; } = "";        // Inner<T>
    [JsonPropertyName("full")] public string Full { get; set; } = "";        // Outer<T>.Inner<U> (no namespace)
    [JsonPropertyName("ns")] public string Ns { get; set; } = "";
    [JsonPropertyName("asm")] public string Asm { get; set; } = "";
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "class";   // class|interface|struct|enum|delegate|record|record struct
    [JsonPropertyName("vis")] public string Vis { get; set; } = "public";
    [JsonPropertyName("mods")] public List<string>? Mods { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("base")] public string? Base { get; set; }             // type id
    [JsonPropertyName("baseText")] public string? BaseText { get; set; }
    [JsonPropertyName("ifaces")] public List<string>? Interfaces { get; set; }
    [JsonPropertyName("decl")] public string? DeclaringType { get; set; }
    [JsonPropertyName("gps")] public List<string>? GenericParams { get; set; }
    [JsonPropertyName("attrs")] public List<string>? Attributes { get; set; }
    [JsonPropertyName("obsolete")] public string? Obsolete { get; set; }
    [JsonPropertyName("doc")] public DocDto? Doc { get; set; }
    /// <summary>Source locations ("relative/path.cs:line") of the declaration(s), for types of on-disk projects.</summary>
    [JsonPropertyName("src")] public List<string>? Src { get; set; }
    /// <summary>Ordinary (non-XML) comments written right above the declaration, for types of on-disk projects.</summary>
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    /// <summary>Design patterns this type takes part in, detected structurally (see PatternDetector).</summary>
    [JsonPropertyName("patterns")] public List<PatternDto>? Patterns { get; set; }
    [JsonPropertyName("parts")] public List<TypePartDto>? Parts { get; set; }  // set when the type is split across assemblies
    [JsonPropertyName("members")] public List<MemberDto> Members { get; set; } = new();
}

public sealed class TypePartDto
{
    [JsonPropertyName("asm")] public string Asm { get; set; } = "";
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
}

public sealed class MemberDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";        // ctor|method|property|indexer|field|const|event|operator|enumValue
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("type")] public string? TypeText { get; set; }         // return / property / field type (display)
    [JsonPropertyName("vis")] public string Vis { get; set; } = "public";
    [JsonPropertyName("mods")] public List<string>? Mods { get; set; }
    [JsonPropertyName("ext")] public string? ExtensionOf { get; set; }       // type id the extension method targets
    [JsonPropertyName("refs")] public List<string>? Refs { get; set; }       // type ids used in the signature
    [JsonPropertyName("tref")] public List<string>? TypeRefs { get; set; }   // type ids of the member's own type (property/field/return)
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonPropertyName("obsolete")] public string? Obsolete { get; set; }
    [JsonPropertyName("doc")] public DocDto? Doc { get; set; }
    [JsonPropertyName("attrs")] public List<string>? Attributes { get; set; }
    [JsonPropertyName("src")] public string? Src { get; set; }
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    [JsonPropertyName("asm")] public string? Asm { get; set; }               // only when contributed by another assembly (split types)
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
}

public sealed class PatternDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";       // e.g. Decorator
    [JsonPropertyName("family")] public string Family { get; set; } = "";   // GoF creational/structural/behavioral, .NET
    [JsonPropertyName("role")] public string Role { get; set; } = "";       // e.g. Decorator, Component, ConcreteStrategy
    [JsonPropertyName("why")] public string Evidence { get; set; } = "";    // the structural facts that matched
    [JsonPropertyName("with")] public List<string>? Related { get; set; }   // other participants (type ids)
    [JsonPropertyName("conf")] public string Confidence { get; set; } = "high"; // high: structure alone; medium: structure + naming
}

public sealed class ExternalTypeDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("ns")] public string Ns { get; set; } = "";
    [JsonPropertyName("asm")] public string? Asm { get; set; }
}

public sealed class DocDto
{
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("remarks")] public string? Remarks { get; set; }
    [JsonPropertyName("returns")] public string? Returns { get; set; }
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonPropertyName("example")] public string? Example { get; set; }
    [JsonPropertyName("params")] public Dictionary<string, string>? Params { get; set; }
    [JsonPropertyName("typeparams")] public Dictionary<string, string>? TypeParams { get; set; }
    [JsonPropertyName("exceptions")] public List<CrefText>? Exceptions { get; set; }
    [JsonPropertyName("seealso")] public List<CrefText>? SeeAlso { get; set; }
    [JsonPropertyName("inherited")] public string? InheritedFrom { get; set; }
    /// <summary>Other documentation tags (permission, threadsafety, note, custom tags), by display name.</summary>
    [JsonPropertyName("extra")] public Dictionary<string, string>? Extra { get; set; }

    [JsonIgnore] public bool Inherit { get; set; }
    [JsonIgnore] public string? InheritCref { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Summary is null && Remarks is null && Returns is null && Value is null && Example is null
                           && Params is null && TypeParams is null && Exceptions is null && SeeAlso is null && Extra is null;

    public DocDto Clone() => (DocDto)MemberwiseClone();
}

public sealed class CrefText
{
    [JsonPropertyName("cref")] public string? Cref { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

/// <summary>Where a declaration of the on-disk source lives, and the ordinary comment written above it.</summary>
public sealed class SourceInfo
{
    public List<string> Locations { get; } = new();
    public string? Comment { get; set; }
    /// <summary>Modifiers only the source knows (async, partial); metadata-only assemblies don't record them.</summary>
    public List<string>? Mods { get; set; }
}
