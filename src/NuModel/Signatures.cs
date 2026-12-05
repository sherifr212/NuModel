using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace NuModel;

public enum SigKind { Named, GenericInst, SZArray, Array, Pointer, ByRef, TypeParam, MethodParam, FunctionPointer }

/// <summary>Decodes metadata signatures into <see cref="TypeSig"/> trees.</summary>
public sealed class SigProvider : ISignatureTypeProvider<TypeSig, GenericContext>, ICustomAttributeTypeProvider<TypeSig>
{
    private readonly Dictionary<MetadataReader, string> _asmNames = new();
    private readonly Dictionary<string, TypeSig> _primCache = new();

    public TypeSig Decode(MetadataReader reader, EntityHandle handle, GenericContext ctx) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
        HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
        HandleKind.TypeSpecification => GetTypeFromSpecification(reader, ctx, (TypeSpecificationHandle)handle, 0),
        _ => throw new BadImageFormatException("Unexpected handle kind " + handle.Kind)
    };
    public TypeSig GetArrayType(TypeSig elementType, ArrayShape shape) => new() { Kind = SigKind.Array, Elem = elementType, Rank = shape.Rank };
    public TypeSig GetByReferenceType(TypeSig elementType) => new() { Kind = SigKind.ByRef, Elem = elementType };
    public TypeSig GetFunctionPointerType(MethodSignature<TypeSig> signature) => new() { Kind = SigKind.FunctionPointer };

    public TypeSig GetGenericInstantiation(TypeSig genericType, ImmutableArray<TypeSig> typeArguments) =>
        new() { Kind = SigKind.GenericInst, Elem = genericType, Args = typeArguments };

    public TypeSig GetGenericMethodParameter(GenericContext ctx, int index) =>
        new() { Kind = SigKind.MethodParam, Index = index, ParamName = index < ctx.MethodParams.Length ? ctx.MethodParams[index] : null };

    public TypeSig GetGenericTypeParameter(GenericContext ctx, int index) =>
        new() { Kind = SigKind.TypeParam, Index = index, ParamName = index < ctx.TypeParams.Length ? ctx.TypeParams[index] : null };
    public TypeSig GetModifiedType(TypeSig modifier, TypeSig unmodifiedType, bool isRequired)
    {
        if (isRequired && modifier.DefinitionId == "T:System.Runtime.CompilerServices.IsExternalInit")
        {
            var copy = (TypeSig)unmodifiedType.MemberwiseCloneSig();
            copy.InitOnly = true;
            return copy;
        }
        return unmodifiedType;
    }
    public TypeSig GetPinnedType(TypeSig elementType) => elementType;
    public TypeSig GetPointerType(TypeSig elementType) => new() { Kind = SigKind.Pointer, Elem = elementType };

    public TypeSig GetPrimitiveType(PrimitiveTypeCode typeCode)
    {
        var name = typeCode switch
        {
            PrimitiveTypeCode.Boolean => "Boolean",
            PrimitiveTypeCode.Byte => "Byte",
            PrimitiveTypeCode.SByte => "SByte",
            PrimitiveTypeCode.Char => "Char",
            PrimitiveTypeCode.Int16 => "Int16",
            PrimitiveTypeCode.UInt16 => "UInt16",
            PrimitiveTypeCode.Int32 => "Int32",
            PrimitiveTypeCode.UInt32 => "UInt32",
            PrimitiveTypeCode.Int64 => "Int64",
            PrimitiveTypeCode.UInt64 => "UInt64",
            PrimitiveTypeCode.Single => "Single",
            PrimitiveTypeCode.Double => "Double",
            PrimitiveTypeCode.IntPtr => "IntPtr",
            PrimitiveTypeCode.UIntPtr => "UIntPtr",
            PrimitiveTypeCode.Object => "Object",
            PrimitiveTypeCode.String => "String",
            PrimitiveTypeCode.TypedReference => "TypedReference",
            PrimitiveTypeCode.Void => "Void",
            _ => typeCode.ToString()
        };
        if (!_primCache.TryGetValue(name, out var t))
            _primCache[name] = t = TypeSig.Named("System", new[] { name }, new[] { 0 }, "System.Runtime", typeCode);
        return t;
    }

    public TypeSig GetSZArrayType(TypeSig elementType) => new() { Kind = SigKind.SZArray, Elem = elementType };

    // ICustomAttributeTypeProvider (used to decode e.g. [Obsolete("...")])
    public TypeSig GetSystemType() => TypeSig.Named("System", new[] { "Type" }, new[] { 0 }, "System.Runtime");

    public TypeSig GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        var names = new List<string>(); var arities = new List<int>();
        var td = reader.GetTypeDefinition(handle);
        string ns;
        while (true)
        {
            var (n, a) = SplitArity(reader.GetString(td.Name));
            names.Insert(0, n); arities.Insert(0, a);
            var decl = td.GetDeclaringType();
            if (decl.IsNil) { ns = reader.GetString(td.Namespace); break; }
            td = reader.GetTypeDefinition(decl);
        }
        return TypeSig.Named(ns, names.ToArray(), arities.ToArray(), AsmName(reader));
    }

    public TypeSig GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var names = new List<string>(); var arities = new List<int>();
        var tr = reader.GetTypeReference(handle);
        string ns; string? asm;
        while (true)
        {
            var (n, a) = SplitArity(reader.GetString(tr.Name));
            names.Insert(0, n); arities.Insert(0, a);
            var scope = tr.ResolutionScope;
            if (!scope.IsNil && scope.Kind == HandleKind.TypeReference)
            {
                tr = reader.GetTypeReference((TypeReferenceHandle)scope);
                continue;
            }
            ns = reader.GetString(tr.Namespace);
            asm = scope.IsNil ? null : scope.Kind switch
            {
                HandleKind.AssemblyReference => reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                HandleKind.ModuleDefinition or HandleKind.ModuleReference => AsmName(reader),
                _ => null
            };
            break;
        }
        var full = ns + "." + string.Join('.', names);
        PrimitiveTypeCode? prim = full switch { "System.Object" => PrimitiveTypeCode.Object, "System.String" => PrimitiveTypeCode.String, _ => null };
        return TypeSig.Named(ns, names.ToArray(), arities.ToArray(), asm, prim);
    }
    public TypeSig GetTypeFromSerializedName(string name)
    {
        var comma = name.IndexOf(',');
        if (comma >= 0) name = name[..comma];
        var dot = name.LastIndexOf('.');
        var ns = dot > 0 ? name[..dot] : "";
        var parts = (dot > 0 ? name[(dot + 1)..] : name).Split('+');
        var names = parts.Select(p => SplitArity(p)).ToArray();
        return TypeSig.Named(ns, names.Select(x => x.name).ToArray(), names.Select(x => x.arity).ToArray(), null);
    }

    public TypeSig GetTypeFromSpecification(MetadataReader reader, GenericContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    public PrimitiveTypeCode GetUnderlyingEnumType(TypeSig type) => PrimitiveTypeCode.Int32; // best effort
    public bool IsSystemType(TypeSig type) => type.DefinitionId == "T:System.Type";

    private static (string name, int arity) SplitArity(string raw)
    {
        var i = raw.LastIndexOf('`');
        if (i > 0 && int.TryParse(raw.AsSpan(i + 1), out var a)) return (raw[..i], a);
        return (raw, 0);
    }

    private string AsmName(MetadataReader r)
    {
        if (_asmNames.TryGetValue(r, out var n)) return n;
        n = r.IsAssembly ? r.GetString(r.GetAssemblyDefinition().Name) : r.GetString(r.GetModuleDefinition().Name);
        return _asmNames[r] = n;
    }
}

/// <summary>A decoded type reference, independent of the assembly it came from.</summary>
public sealed class TypeSig
{
    public ImmutableArray<TypeSig> Args = ImmutableArray<TypeSig>.Empty;
    public int[] Arities = Array.Empty<int>();       // generic arity declared at each nesting level
    public string? Asm;                              // assembly that defines / is expected to define it
    public TypeSig? Elem;                            // element (arrays, pointers, byref) or generic definition
    public int Index;
    public bool InitOnly;                            // modreq(IsExternalInit) on a setter's return
    public SigKind Kind;
    public string[] Names = Array.Empty<string>();   // nesting chain, without `arity
    public string Ns = "";
    public string? ParamName;
    public PrimitiveTypeCode? Prim;
    public int Rank;

    private static readonly Dictionary<string, string> Keywords = new()
    {
        ["System.Void"] = "void",
        ["System.Boolean"] = "bool",
        ["System.Char"] = "char",
        ["System.SByte"] = "sbyte",
        ["System.Byte"] = "byte",
        ["System.Int16"] = "short",
        ["System.UInt16"] = "ushort",
        ["System.Int32"] = "int",
        ["System.UInt32"] = "uint",
        ["System.Int64"] = "long",
        ["System.UInt64"] = "ulong",
        ["System.Single"] = "float",
        ["System.Double"] = "double",
        ["System.String"] = "string",
        ["System.Object"] = "object",
        ["System.Decimal"] = "decimal",
        ["System.IntPtr"] = "nint",
        ["System.UIntPtr"] = "nuint",
    };

    /// <summary>The "T:" documentation id of the (generic definition of the) named type.</summary>
    public string? DefinitionId
    {
        get
        {
            var n = Kind == SigKind.GenericInst ? Elem! : this;
            if (n.Kind != SigKind.Named) return null;
            var sb = new StringBuilder("T:");
            if (n.Ns.Length > 0) sb.Append(n.Ns).Append('.');
            for (int i = 0; i < n.Names.Length; i++)
            {
                if (i > 0) sb.Append('.');
                sb.Append(n.Names[i]);
                if (n.Arities[i] > 0) sb.Append('`').Append(n.Arities[i]);
            }
            return sb.ToString();
        }
    }

    public static TypeSig Named(string ns, string[] names, int[] arities, string? asm, PrimitiveTypeCode? prim = null) =>
        new() { Kind = SigKind.Named, Ns = ns, Names = names, Arities = arities, Asm = asm, Prim = prim };

    /// <summary>All named type definition ids referenced in this signature (excluding primitives).</summary>
    public void CollectRefs(HashSet<string> into)
    {
        switch (Kind)
        {
            case SigKind.Named:
                if (Prim is null || Prim == PrimitiveTypeCode.Object || Prim == PrimitiveTypeCode.String)
                {
                    var id = DefinitionId;
                    if (id is not null && id is not "T:System.Object" and not "T:System.String" and not "T:System.Void") into.Add(id);
                }
                break;
            case SigKind.GenericInst:
                Elem!.CollectRefs(into);
                foreach (var a in Args) a.CollectRefs(into);
                break;
            case SigKind.SZArray:
            case SigKind.Array:
            case SigKind.Pointer:
            case SigKind.ByRef:
                Elem!.CollectRefs(into);
                break;
        }
    }

    /// <summary>C#-like display text (no namespaces).</summary>
    public string Display()
    {
        switch (Kind)
        {
            case SigKind.Named:
                {
                    var full = (Ns.Length > 0 ? Ns + "." : "") + string.Join('.', Names);
                    if (Keywords.TryGetValue(full, out var kw)) return kw;
                    return string.Join('.', Names);
                }
            case SigKind.GenericInst:
                {
                    var d = Elem!;
                    var full = (d.Ns.Length > 0 ? d.Ns + "." : "") + string.Join('.', d.Names);
                    if (full == "System.Nullable" && Args.Length == 1) return Args[0].Display() + "?";
                    if (full == "System.ValueTuple" && Args.Length is > 1 and < 8) return "(" + string.Join(", ", Args.Select(x => x.Display())) + ")";
                    var sb = new StringBuilder();
                    int a = 0;
                    for (int i = 0; i < d.Names.Length; i++)
                    {
                        if (i > 0) sb.Append('.');
                        sb.Append(d.Names[i]);
                        if (d.Arities[i] > 0)
                        {
                            sb.Append('<');
                            for (int k = 0; k < d.Arities[i] && a < Args.Length; k++, a++)
                            {
                                if (k > 0) sb.Append(", ");
                                sb.Append(Args[a].Display());
                            }
                            sb.Append('>');
                        }
                    }
                    return sb.ToString();
                }
            case SigKind.SZArray: return Elem!.Display() + "[]";
            case SigKind.Array: return Elem!.Display() + "[" + new string(',', Math.Max(0, Rank - 1)) + "]";
            case SigKind.Pointer: return Elem!.Display() + "*";
            case SigKind.ByRef: return "ref " + Elem!.Display();
            case SigKind.TypeParam:
            case SigKind.MethodParam: return ParamName ?? (Kind == SigKind.TypeParam ? "T" : "TM") + Index;
            default: return "delegate*<...>";
        }
    }

    /// <summary>Encoding used inside documentation ids for member parameters.</summary>
    public string DocName()
    {
        switch (Kind)
        {
            case SigKind.Named:
                {
                    var sb = new StringBuilder();
                    if (Ns.Length > 0) sb.Append(Ns).Append('.');
                    for (int i = 0; i < Names.Length; i++)
                    {
                        if (i > 0) sb.Append('.');
                        sb.Append(Names[i]);
                        if (Arities[i] > 0) sb.Append('`').Append(Arities[i]);
                    }
                    return sb.ToString();
                }
            case SigKind.GenericInst:
                {
                    var d = Elem!;
                    var sb = new StringBuilder();
                    if (d.Ns.Length > 0) sb.Append(d.Ns).Append('.');
                    int a = 0;
                    for (int i = 0; i < d.Names.Length; i++)
                    {
                        if (i > 0) sb.Append('.');
                        sb.Append(d.Names[i]);
                        if (d.Arities[i] > 0)
                        {
                            sb.Append('{');
                            for (int k = 0; k < d.Arities[i] && a < Args.Length; k++, a++)
                            {
                                if (k > 0) sb.Append(',');
                                sb.Append(Args[a].DocName());
                            }
                            sb.Append('}');
                        }
                    }
                    return sb.ToString();
                }
            case SigKind.SZArray: return Elem!.DocName() + "[]";
            case SigKind.Array: return Elem!.DocName() + "[" + string.Join(",", Enumerable.Repeat("0:", Rank)) + "]";
            case SigKind.Pointer: return Elem!.DocName() + "*";
            case SigKind.ByRef: return Elem!.DocName() + "@";
            case SigKind.TypeParam: return "`" + Index;
            case SigKind.MethodParam: return "``" + Index;
            default: return "System.IntPtr";
        }
    }

    public TypeSig MemberwiseCloneSig() => (TypeSig)MemberwiseClone();

    public TypeSig StripByRef() => Kind == SigKind.ByRef ? Elem! : this;
}

public sealed record GenericContext(string[] TypeParams, string[] MethodParams)
{
    public static readonly GenericContext Empty = new(Array.Empty<string>(), Array.Empty<string>());
}