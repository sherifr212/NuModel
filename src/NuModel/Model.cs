using System.Text.Json.Serialization;

namespace NuModel;

public sealed class AssemblyDto
{
    [JsonPropertyName("hasDocs")] public bool HasDocs { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("pkg")] public string? Package { get; set; }
    [JsonPropertyName("refs")] public List<string> References { get; set; } = new();
    [JsonPropertyName("version")] public string Version { get; set; } = "";
}

public sealed class CrefText
{
    [JsonPropertyName("cref")] public string? Cref { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

public sealed class DepDto
{
    [JsonPropertyName("excluded")] public bool Excluded { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("range")] public string Range { get; set; } = "";
    [JsonPropertyName("resolved")] public string? Resolved { get; set; }
}

public sealed class DocDto
{
    [JsonPropertyName("example")] public string? Example { get; set; }
    [JsonPropertyName("exceptions")] public List<CrefText>? Exceptions { get; set; }
    /// <summary>Other documentation tags (permission, threadsafety, note, custom tags), by display name.</summary>
    [JsonPropertyName("extra")] public Dictionary<string, string>? Extra { get; set; }

    [JsonIgnore] public bool Inherit { get; set; }
    [JsonIgnore] public string? InheritCref { get; set; }
    [JsonPropertyName("inherited")] public string? InheritedFrom { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Summary is null && Remarks is null && Returns is null && Value is null && Example is null
                           && Params is null && TypeParams is null && Exceptions is null && SeeAlso is null && Extra is null;
    [JsonPropertyName("params")] public Dictionary<string, string>? Params { get; set; }
    [JsonPropertyName("remarks")] public string? Remarks { get; set; }
    [JsonPropertyName("returns")] public string? Returns { get; set; }
    [JsonPropertyName("seealso")] public List<CrefText>? SeeAlso { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("typeparams")] public Dictionary<string, string>? TypeParams { get; set; }
    [JsonPropertyName("value")] public string? Value { get; set; }

    public DocDto Clone() => (DocDto)MemberwiseClone();
}

public sealed class ExternalTypeDto
{
    [JsonPropertyName("asm")] public string? Asm { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("ns")] public string Ns { get; set; } = "";
}

public sealed class MemberDto
{
    [JsonPropertyName("asm")] public string? Asm { get; set; }               // only when contributed by another assembly (split types)
    [JsonPropertyName("attrs")] public List<string>? Attributes { get; set; }
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    [JsonPropertyName("doc")] public DocDto? Doc { get; set; }
    [JsonPropertyName("ext")] public string? ExtensionOf { get; set; }       // type id the extension method targets
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";        // ctor|method|property|indexer|field|const|event|operator|enumValue
    [JsonPropertyName("mods")] public List<string>? Mods { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("obsolete")] public string? Obsolete { get; set; }
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
    [JsonPropertyName("refs")] public List<string>? Refs { get; set; }       // type ids used in the signature
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("src")] public string? Src { get; set; }
    [JsonPropertyName("tref")] public List<string>? TypeRefs { get; set; }   // type ids of the member's own type (property/field/return)
    [JsonPropertyName("type")] public string? TypeText { get; set; }         // return / property / field type (display)
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonPropertyName("vis")] public string Vis { get; set; } = "public";
}

// Compact JSON model consumed by the viewer. Property names are short on purpose:
// large packages produce tens of thousands of members.

public sealed class ModelRoot
{
    [JsonPropertyName("assemblies")] public List<AssemblyDto> Assemblies { get; set; } = new();
    [JsonPropertyName("created")] public string Created { get; set; } = DateTime.UtcNow.ToString("u");
    [JsonPropertyName("externals")] public List<ExternalTypeDto> Externals { get; set; } = new();
    [JsonPropertyName("framework")] public string Framework { get; set; } = "";
    [JsonPropertyName("generator")] public string Generator { get; set; } = "NuModel 1.0";
    [JsonPropertyName("options")] public Dictionary<string, string> Options { get; set; } = new();
    [JsonPropertyName("packages")] public List<PackageDto> Packages { get; set; } = new();
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("types")] public List<TypeDto> Types { get; set; } = new();
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
}

public sealed class PackageDto
{
    [JsonPropertyName("assemblies")] public List<string> Assemblies { get; set; } = new();
    [JsonPropertyName("authors")] public string? Authors { get; set; }
    [JsonPropertyName("deps")] public List<DepDto> Dependencies { get; set; } = new();
    [JsonPropertyName("depth")] public int Depth { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("projectUrl")] public string? ProjectUrl { get; set; }
    [JsonPropertyName("repositoryUrl")] public string? RepositoryUrl { get; set; }
    [JsonPropertyName("root")] public bool Root { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("tfm")] public string? Tfm { get; set; }
    [JsonPropertyName("usedBy")] public List<string> UsedBy { get; set; } = new();
    [JsonPropertyName("version")] public string Version { get; set; } = "";
}

public sealed class PatternDto
{
    [JsonPropertyName("conf")] public string Confidence { get; set; } = "high"; // high: structure alone; medium: structure + naming
    [JsonPropertyName("why")] public string Evidence { get; set; } = "";    // the structural facts that matched
    [JsonPropertyName("family")] public string Family { get; set; } = "";   // GoF creational/structural/behavioral, .NET
    [JsonPropertyName("name")] public string Name { get; set; } = "";       // e.g. Decorator
    [JsonPropertyName("with")] public List<string>? Related { get; set; }   // other participants (type ids)
    [JsonPropertyName("role")] public string Role { get; set; } = "";       // e.g. Decorator, Component, ConcreteStrategy
}

/// <summary>Where a declaration of the on-disk source lives, and the ordinary comment written above it.</summary>
public sealed class SourceInfo
{
    public string? Comment { get; set; }
    public List<string> Locations { get; } = new();
    /// <summary>Modifiers only the source knows (async, partial); metadata-only assemblies don't record them.</summary>
    public List<string>? Mods { get; set; }
}

public sealed class TypeDto
{
    [JsonPropertyName("asm")] public string Asm { get; set; } = "";
    [JsonPropertyName("attrs")] public List<string>? Attributes { get; set; }
    [JsonPropertyName("base")] public string? Base { get; set; }             // type id
    [JsonPropertyName("baseText")] public string? BaseText { get; set; }
    /// <summary>Ordinary (non-XML) comments written right above the declaration, for types of on-disk projects.</summary>
    [JsonPropertyName("comment")] public string? Comment { get; set; }
    [JsonPropertyName("decl")] public string? DeclaringType { get; set; }
    [JsonPropertyName("doc")] public DocDto? Doc { get; set; }
    [JsonPropertyName("full")] public string Full { get; set; } = "";        // Outer<T>.Inner<U> (no namespace)
    [JsonPropertyName("gps")] public List<string>? GenericParams { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";            // doc id, e.g. T:Ns.Outer`1.Inner
    [JsonPropertyName("ifaces")] public List<string>? Interfaces { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "class";   // class|interface|struct|enum|delegate|record|record struct
    [JsonPropertyName("members")] public List<MemberDto> Members { get; set; } = new();
    [JsonPropertyName("mods")] public List<string>? Mods { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";        // Inner<T>
    [JsonPropertyName("ns")] public string Ns { get; set; } = "";
    [JsonPropertyName("obsolete")] public string? Obsolete { get; set; }
    [JsonPropertyName("parts")] public List<TypePartDto>? Parts { get; set; }  // set when the type is split across assemblies
    /// <summary>Design patterns this type takes part in, detected structurally (see PatternDetector).</summary>
    [JsonPropertyName("patterns")] public List<PatternDto>? Patterns { get; set; }
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    /// <summary>Source locations ("relative/path.cs:line") of the declaration(s), for types of on-disk projects.</summary>
    [JsonPropertyName("src")] public List<string>? Src { get; set; }
    [JsonPropertyName("vis")] public string Vis { get; set; } = "public";
}

public sealed class TypePartDto
{
    [JsonPropertyName("asm")] public string Asm { get; set; } = "";
    [JsonPropertyName("pkg")] public string? Pkg { get; set; }
}