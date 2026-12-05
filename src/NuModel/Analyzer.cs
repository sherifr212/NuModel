using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace NuModel;

/// <summary>
/// Reads assemblies with System.Reflection.Metadata (no loading/executing of package code) and builds the
/// type model: types, members, signatures, inheritance, interface implementation, nesting, extension methods
/// and member-signature references. Types are identified by their documentation id ("T:Ns.Type`1"), which is
/// stable across assemblies, so relationships that span packages connect automatically.
/// </summary>
public sealed class Analyzer
{

    private static readonly HashSet<string> NoiseAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute", "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute", "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute", "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Reflection.DefaultMemberAttribute", "System.Runtime.CompilerServices.TypeForwardedFromAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute", "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Diagnostics.DebuggerDisplayAttribute", "System.Diagnostics.DebuggerTypeProxyAttribute",
        "System.Diagnostics.DebuggerBrowsableAttribute", "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.Diagnostics.DebuggerHiddenAttribute", "System.Diagnostics.DebuggerNonUserCodeAttribute",
        "System.Runtime.CompilerServices.IsUnmanagedAttribute", "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute", "System.Runtime.CompilerServices.DynamicAttribute",
        "System.ParamArrayAttribute", "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute", "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.NativeIntegerAttribute", "System.Runtime.CompilerServices.RequiredMemberAttribute",
        "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute", "System.Runtime.Versioning.NonVersionableAttribute",
        "System.Runtime.TargetedPatchingOptOutAttribute", "System.Security.SecuritySafeCriticalAttribute",
        "System.Runtime.CompilerServices.IntrinsicAttribute", "System.Runtime.CompilerServices.SkipLocalsInitAttribute",
    };

    private static readonly Dictionary<string, string> Operators = new()
    {
        ["op_Addition"] = "+",
        ["op_Subtraction"] = "-",
        ["op_Multiply"] = "*",
        ["op_Division"] = "/",
        ["op_Modulus"] = "%",
        ["op_Equality"] = "==",
        ["op_Inequality"] = "!=",
        ["op_LessThan"] = "<",
        ["op_GreaterThan"] = ">",
        ["op_LessThanOrEqual"] = "<=",
        ["op_GreaterThanOrEqual"] = ">=",
        ["op_BitwiseAnd"] = "&",
        ["op_BitwiseOr"] = "|",
        ["op_ExclusiveOr"] = "^",
        ["op_LeftShift"] = "<<",
        ["op_RightShift"] = ">>",
        ["op_UnsignedRightShift"] = ">>>",
        ["op_UnaryNegation"] = "-",
        ["op_UnaryPlus"] = "+",
        ["op_LogicalNot"] = "!",
        ["op_OnesComplement"] = "~",
        ["op_Increment"] = "++",
        ["op_Decrement"] = "--",
        ["op_True"] = "true",
        ["op_False"] = "false",
        ["op_CheckedAddition"] = "checked +",
        ["op_CheckedSubtraction"] = "checked -",
        ["op_CheckedMultiply"] = "checked *",
        ["op_CheckedDivision"] = "checked /",
    };
    private readonly HashSet<string> _analyzedAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DocDto> _docs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private readonly Action<string> _log;
    private readonly Options _opt;
    private readonly SigProvider _p = new();
    private readonly Dictionary<string, TypeSig> _referenced = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seeds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDto> _types = new(StringComparer.Ordinal);

    // Usage filtering (solution mode): types of these packages are kept only when the solution's code uses them.
    private HashSet<string>? _filteredPackages;

    // Visibility filter for the assembly being read: on-disk projects are analyzed with all visibilities,
    // packages follow --nonpublic.
    private bool _nonPublic;

    public Analyzer(Options opt, Action<string> log) { _opt = opt; _log = log; }

    public ModelRoot Model { get; } = new();

    /// <summary>Source locations and plain comments of on-disk code, by documentation id (solution mode).</summary>
    public Dictionary<string, SourceInfo> Source { get; } = new(StringComparer.Ordinal);

    public void AddAssembly(string dllPath, string? xmlPath, string? packageId, bool? includeNonPublic = null)
    {
        _nonPublic = includeNonPublic ?? _opt.IncludeNonPublic;
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        if (!pe.HasMetadata) { _log($"  - {Path.GetFileName(dllPath)}: not a managed assembly, skipped"); return; }
        var r = pe.GetMetadataReader();
        if (!r.IsAssembly) return;
        var asmDef = r.GetAssemblyDefinition();
        var asmName = r.GetString(asmDef.Name);
        if (!_analyzedAssemblies.Add(asmName))
        {
            Model.Warnings.Add($"Assembly {asmName} appears in more than one package; analyzed only once (kept {Model.Assemblies.First(a => a.Name == asmName).Package}).");
            return;
        }

        var docs = xmlPath is not null && File.Exists(xmlPath) ? XmlDocs.Load(xmlPath) : new();
        foreach (var kv in docs) _docs.TryAdd(kv.Key, kv.Value);

        Model.Assemblies.Add(new AssemblyDto
        {
            Name = asmName,
            Version = asmDef.Version.ToString(),
            Package = packageId,
            HasDocs = docs.Count > 0,
            References = r.AssemblyReferences.Select(h => r.GetString(r.GetAssemblyReference(h).Name)).OrderBy(x => x).ToList(),
        });

        int count = 0;
        foreach (var th in r.TypeDefinitions)
        {
            try { if (AnalyzeType(r, th, asmName, packageId)) count++; }
            catch (Exception ex) { Model.Warnings.Add($"{asmName}: failed to read type {r.GetString(r.GetTypeDefinition(th).Name)}: {ex.Message}"); }
        }
        _log($"  - {asmName}: {count} types{(docs.Count > 0 ? $", {docs.Count} doc entries" : ", no XML docs")}");
    }

    // ------------------------------------------------------------------------------------------------

    /// <summary>Attaches documentation, resolves &lt;inheritdoc/&gt;, prunes hidden types and builds the externals list.</summary>
    public void Complete()
    {
        PruneUnused();

        foreach (var t in _types.Values)
        {
            if (Source.TryGetValue(t.Id, out var ts))
            {
                t.Src = ts.Locations.Count > 0 ? ts.Locations : null; t.Comment = ts.Comment;
                foreach (var x in ts.Mods ?? new()) if (!(t.Mods ??= new()).Contains(x)) t.Mods.Add(x);
            }
            foreach (var m in t.Members)
                if (Source.TryGetValue(m.Id, out var ms))
                {
                    m.Src = ms.Locations.FirstOrDefault(); m.Comment = ms.Comment;
                    foreach (var x in ms.Mods ?? new()) if (!(m.Mods ??= new()).Contains(x)) m.Mods.Add(x);
                }
            if (_docs.TryGetValue(t.Id, out var d)) t.Doc = d.Clone();
            foreach (var m in t.Members)
                if (_docs.TryGetValue(m.Id, out var md)) m.Doc = md.Clone();
        }

        // <inheritdoc/> resolution (types first so members can see base types' docs)
        foreach (var t in _types.Values.Where(x => x.Doc?.Inherit == true))
        {
            var src = t.Doc!.InheritCref is { } cref ? (_docs.TryGetValue(cref, out var cd) ? (cref, cd) : default)
                     : BaseChain(t).Concat(AllInterfaces(t)).Select(id => _docs.TryGetValue(id, out var bd) ? (id, bd) : default).FirstOrDefault(x => x.bd is not null && !x.bd.IsEmpty);
            if (src.Item2 is not null) Merge(t.Doc, src.Item2, src.Item1);
        }
        foreach (var t in _types.Values)
        {
            foreach (var m in t.Members)
            {
                if (m.Doc?.Inherit != true) continue;
                var source = FindInheritedDoc(t, m);
                if (source is not null) Merge(m.Doc, source.Value.doc, source.Value.id);
            }
        }
        foreach (var t in _types.Values)
        {
            if (t.Doc is not null && t.Doc.IsEmpty) t.Doc = null;
            foreach (var m in t.Members) if (m.Doc is not null && m.Doc.IsEmpty) m.Doc = null;
        }

        // prune references to non-public types of analyzed assemblies
        foreach (var t in _types.Values)
        {
            if (t.Interfaces is not null)
            {
                t.Interfaces = t.Interfaces.Where(i => !_hidden.Contains(i)).ToList();
                if (t.Interfaces.Count == 0) t.Interfaces = null;
            }
            foreach (var m in t.Members)
            {
                if (m.Refs is not null) { m.Refs = m.Refs.Where(x => !_hidden.Contains(x)).ToList(); if (m.Refs.Count == 0) m.Refs = null; }
                if (m.TypeRefs is not null) { m.TypeRefs = m.TypeRefs.Where(x => !_hidden.Contains(x)).ToList(); if (m.TypeRefs.Count == 0) m.TypeRefs = null; }
            }
            t.Members.Sort((x, y) => KindOrder(x.Kind).CompareTo(KindOrder(y.Kind)) is var c && c != 0 ? c : string.CompareOrdinal(x.Name, y.Name));
        }

        Model.Types = _types.Values.OrderBy(t => t.Ns, StringComparer.Ordinal).ThenBy(t => t.Full, StringComparer.Ordinal).ToList();
        var stillReferenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in _types.Values)
        {
            if (t.Base is not null) stillReferenced.Add(t.Base);
            if (t.Interfaces is not null) stillReferenced.UnionWith(t.Interfaces);
            foreach (var m in t.Members)
            {
                if (m.Refs is not null) stillReferenced.UnionWith(m.Refs);
                if (m.TypeRefs is not null) stillReferenced.UnionWith(m.TypeRefs);
                if (m.ExtensionOf is not null) stillReferenced.Add(m.ExtensionOf);
            }
        }
        Model.Externals = _referenced
            .Where(kv => !_types.ContainsKey(kv.Key) && !_hidden.Contains(kv.Key) && (_filteredPackages is null || stillReferenced.Contains(kv.Key)))
            .Select(kv =>
            {
                var s = kv.Value;
                var name = new StringBuilder();
                for (int i = 0; i < s.Names.Length; i++)
                {
                    if (i > 0) name.Append('.');
                    name.Append(s.Names[i]);
                    if (s.Arities[i] == 1) name.Append("<T>");
                    else if (s.Arities[i] > 1) name.Append('<').Append(string.Join(", ", Enumerable.Range(1, s.Arities[i]).Select(n => "T" + n))).Append('>');
                }
                return new ExternalTypeDto { Id = kv.Key, Name = name.ToString(), Ns = s.Ns, Asm = s.Asm };
            })
            .OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Keeps, from the given packages, only the types in <paramref name="usedTypeIds"/>: the ones the solution's code
    /// uses directly (with their declaring types). Other package types are dropped; when a kept type's signature mentions
    /// them they appear as external references. Applied in <see cref="Complete"/>.
    /// </summary>
    public void KeepOnlyUsed(IEnumerable<string> filteredPackages, IEnumerable<string> usedTypeIds)
    {
        _filteredPackages = new HashSet<string>(filteredPackages, StringComparer.OrdinalIgnoreCase);
        _seeds.UnionWith(usedTypeIds);
    }

    private static string? ConstantText(MetadataReader r, ConstantHandle h)
    {
        if (h.IsNil) return null;
        var c = r.GetConstant(h);
        var br = r.GetBlobReader(c.Value);
        try
        {
            return c.TypeCode switch
            {
                ConstantTypeCode.Boolean => br.ReadBoolean() ? "true" : "false",
                ConstantTypeCode.Char => "'" + br.ReadChar() + "'",
                ConstantTypeCode.SByte => br.ReadSByte().ToString(),
                ConstantTypeCode.Byte => br.ReadByte().ToString(),
                ConstantTypeCode.Int16 => br.ReadInt16().ToString(),
                ConstantTypeCode.UInt16 => br.ReadUInt16().ToString(),
                ConstantTypeCode.Int32 => br.ReadInt32().ToString(),
                ConstantTypeCode.UInt32 => br.ReadUInt32().ToString(),
                ConstantTypeCode.Int64 => br.ReadInt64().ToString(),
                ConstantTypeCode.UInt64 => br.ReadUInt64().ToString(),
                ConstantTypeCode.Single => br.ReadSingle().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ConstantTypeCode.Double => br.ReadDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ConstantTypeCode.String => "\"" + br.ReadUTF16(br.Length).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"",
                ConstantTypeCode.NullReference => "null",
                _ => null
            };
        }
        catch { return null; }
    }

    private static TypeSig? FindNamed(TypeSig s, string id)
    {
        switch (s.Kind)
        {
            case SigKind.Named: return s.DefinitionId == id ? s : null;
            case SigKind.GenericInst:
                var e = FindNamed(s.Elem!, id); if (e is not null) return e;
                foreach (var a in s.Args) { var x = FindNamed(a, id); if (x is not null) return x; }
                return null;
            default: return s.Elem is null ? null : FindNamed(s.Elem, id);
        }
    }

    private static int KindOrder(string k) => k switch
    {
        "enumValue" => 0,
        "const" => 1,
        "field" => 2,
        "ctor" => 3,
        "property" => 4,
        "indexer" => 5,
        "event" => 6,
        "method" => 7,
        "operator" => 8,
        _ => 9
    };

    private static string MemberVis(MethodAttributes a) => (a & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => "public",
        MethodAttributes.Family => "protected",
        MethodAttributes.FamORAssem => "protected internal",
        MethodAttributes.FamANDAssem => "private protected",
        MethodAttributes.Assembly => "internal",
        _ => "private",
    };

    private static void Merge(DocDto target, DocDto src, string fromId)
    {
        target.Summary ??= src.Summary;
        target.Remarks ??= src.Remarks;
        target.Returns ??= src.Returns;
        target.Value ??= src.Value;
        target.Example ??= src.Example;
        target.Params ??= src.Params;
        target.TypeParams ??= src.TypeParams;
        target.Exceptions ??= src.Exceptions;
        target.SeeAlso ??= src.SeeAlso;
        target.InheritedFrom = fromId;
        target.Inherit = false;
    }

    private static string TypeVis(TypeAttributes a) => (a & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
        TypeAttributes.NestedFamily => "protected",
        TypeAttributes.NestedFamORAssem => "protected internal",
        TypeAttributes.NestedFamANDAssem => "private protected",
        TypeAttributes.NestedPrivate => "private",
        _ => "internal",
    };

    private static int VisRank(string v) => v switch
    {
        "public" => 5,
        "protected internal" => 4,
        "protected" => 3,
        "internal" => 2,
        "private protected" => 1,
        _ => 0
    };

    private void AddMember(TypeDto t, MemberDto m)
    {
        t.Members.Add(m);
    }

    private IEnumerable<string> AllInterfaces(TypeDto t)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        foreach (var x in (t.Interfaces ?? new()).AsEnumerable().Reverse()) stack.Push(x);
        foreach (var b in BaseChain(t))
            if (_types.TryGetValue(b, out var bt) && bt.Interfaces is not null)
                foreach (var x in bt.Interfaces) stack.Push(x);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            if (!seen.Add(i)) continue;
            yield return i;
            if (_types.TryGetValue(i, out var it) && it.Interfaces is not null)
                foreach (var x in it.Interfaces) stack.Push(x);
        }
    }

    private void AnalyzeMembers(MetadataReader r, TypeDefinition td, TypeDto t, GenericContext typeCtx, string kind)
    {
        var tid = t.Id[2..];
        var inInterface = kind == "interface";
        var typeShortName = t.Name.Contains('<') ? t.Name[..t.Name.IndexOf('<')] : t.Name;

        // ---------- fields ----------
        foreach (var fh in td.GetFields())
        {
            var f = r.GetFieldDefinition(fh);
            var name = r.GetString(f.Name);
            if (name == "value__" || name.Contains('<')) continue;
            var fa = f.Attributes;
            var vis = (fa & FieldAttributes.FieldAccessMask) switch
            {
                FieldAttributes.Public => "public",
                FieldAttributes.Family => "protected",
                FieldAttributes.FamORAssem => "protected internal",
                FieldAttributes.FamANDAssem => "private protected",
                FieldAttributes.Assembly => "internal",
                _ => "private",
            };
            if (!MemberVisible(vis)) continue;
            TypeSig ft;
            try { ft = f.DecodeSignature(_p, typeCtx); } catch { continue; }
            var (attrs, obs, fAll) = ReadAttributes(r, f.GetCustomAttributes());
            var m = new MemberDto { Id = $"F:{tid}.{name}", Name = name, Vis = vis, TypeText = ft.Display(), Obsolete = obs, Attributes = attrs.Count > 0 ? attrs : null };
            var literal = fa.HasFlag(FieldAttributes.Literal);
            if (literal) m.Value = ConstantText(r, f.GetDefaultValue());
            if (kind == "enum")
            {
                m.Kind = "enumValue";
                m.Sig = name + (m.Value is not null ? " = " + m.Value : "");
                m.TypeText = null;
            }
            else
            {
                var mods = new List<string>();
                if (literal) mods.Add("const");
                else
                {
                    if (fa.HasFlag(FieldAttributes.Static)) mods.Add("static");
                    if (fa.HasFlag(FieldAttributes.InitOnly)) mods.Add("readonly");
                    if (fAll.Contains("System.Runtime.CompilerServices.RequiredMemberAttribute")) mods.Add("required");
                }
                m.Kind = literal ? "const" : "field";
                m.Mods = mods.Count > 0 ? mods : null;
                m.Sig = $"{vis} {(mods.Count > 0 ? string.Join(' ', mods) + " " : "")}{ft.Display()} {name}{(m.Value is not null ? " = " + m.Value : "")}";
                SetRefs(m, ft, null);
            }
            AddMember(t, m);
        }

        if (kind == "enum") return;

        // ---------- properties ----------
        foreach (var ph in td.GetProperties())
        {
            var p = r.GetPropertyDefinition(ph);
            var name = r.GetString(p.Name);
            if (name.Contains('.') && !_nonPublic) continue; // explicit interface implementation
            var acc = p.GetAccessors();
            MethodDefinition? getter = acc.Getter.IsNil ? null : r.GetMethodDefinition(acc.Getter);
            MethodDefinition? setter = acc.Setter.IsNil ? null : r.GetMethodDefinition(acc.Setter);
            var gVis = getter is { } g ? MemberVis(g.Attributes) : null;
            var sVis = setter is { } s ? MemberVis(s.Attributes) : null;
            var gOk = gVis is not null && MemberVisible(gVis);
            var sOk = sVis is not null && MemberVisible(sVis);
            if (!gOk && !sOk) continue;
            var main = gOk ? getter!.Value : setter!.Value;
            var vis = gOk && sOk ? (VisRank(gVis!) >= VisRank(sVis!) ? gVis! : sVis!) : gOk ? gVis! : sVis!;

            MethodSignature<TypeSig> psig;
            try { psig = p.DecodeSignature(_p, typeCtx); } catch { continue; }
            var mods = MethodMods(main.Attributes, inInterface);
            var (attrs, obs, pAll) = ReadAttributes(r, p.GetCustomAttributes());
            if (pAll.Contains("System.Runtime.CompilerServices.RequiredMemberAttribute")) mods.Add("required");
            var isIndexer = psig.ParameterTypes.Length > 0;

            var accessors = new List<string>();
            if (gOk) accessors.Add((gVis != vis ? gVis + " " : "") + "get;");
            if (sOk)
            {
                var init = false;
                try
                {
                    var ssig = setter!.Value.DecodeSignature(_p, typeCtx);
                    init = ssig.ReturnType.InitOnly;
                }
                catch { }
                accessors.Add((sVis != vis ? sVis + " " : "") + (init ? "init;" : "set;"));
            }

            var m = new MemberDto { Name = name, Vis = vis, TypeText = psig.ReturnType.Display(), Mods = mods.Count > 0 ? mods : null, Obsolete = obs, Attributes = attrs.Count > 0 ? attrs : null };
            var modText = mods.Count > 0 ? string.Join(' ', mods) + " " : "";
            if (isIndexer)
            {
                var (plist, ps, _) = ParamList(r, gOk ? getter!.Value : setter!.Value, psig, false);
                m.Kind = "indexer";
                m.Id = $"P:{tid}.{name}({string.Join(",", psig.ParameterTypes.Select(x => x.DocName()))})";
                m.Sig = $"{vis} {modText}{psig.ReturnType.Display()} this[{plist}] {{ {string.Join(' ', accessors)} }}";
            }
            else
            {
                m.Kind = "property";
                m.Id = $"P:{tid}.{name}";
                m.Sig = $"{vis} {modText}{psig.ReturnType.Display()} {name} {{ {string.Join(' ', accessors)} }}";
            }
            SetRefs(m, psig.ReturnType, psig.ParameterTypes);
            AddMember(t, m);
        }

        // ---------- events ----------
        foreach (var eh in td.GetEvents())
        {
            var e = r.GetEventDefinition(eh);
            var name = r.GetString(e.Name);
            if (name.Contains('.') && !_nonPublic) continue;
            var adder = e.GetAccessors().Adder;
            if (adder.IsNil) continue;
            var am = r.GetMethodDefinition(adder);
            var vis = MemberVis(am.Attributes);
            if (!MemberVisible(vis)) continue;
            TypeSig et;
            try { et = _p.Decode(r, e.Type, typeCtx); } catch { continue; }
            var mods = MethodMods(am.Attributes, inInterface);
            var (attrs, obs, _) = ReadAttributes(r, e.GetCustomAttributes());
            var m = new MemberDto
            {
                Id = $"E:{tid}.{name}",
                Kind = "event",
                Name = name,
                Vis = vis,
                TypeText = et.Display(),
                Mods = mods.Count > 0 ? mods : null,
                Obsolete = obs,
                Attributes = attrs.Count > 0 ? attrs : null,
                Sig = $"{vis} {(mods.Count > 0 ? string.Join(' ', mods) + " " : "")}event {et.Display()} {name}",
            };
            SetRefs(m, et, null);
            AddMember(t, m);
        }

        // ---------- methods, constructors, operators ----------
        foreach (var mh in td.GetMethods())
        {
            var md = r.GetMethodDefinition(mh);
            var name = r.GetString(md.Name);
            var a = md.Attributes;
            if (name == ".cctor") continue;
            var isCtor = name == ".ctor";
            var isOp = a.HasFlag(MethodAttributes.SpecialName) && name.StartsWith("op_");
            if (a.HasFlag(MethodAttributes.SpecialName) && !isCtor && !isOp) continue; // accessors
            if (name.Contains('<')) continue;
            if (name.Contains('.') && !isCtor && !_nonPublic) continue;
            if (kind == "delegate" && name != "Invoke") continue;
            var vis = MemberVis(a);
            if (!MemberVisible(vis)) continue;

            var mgps = md.GetGenericParameters().Select(h => r.GetString(r.GetGenericParameter(h).Name)).ToArray();
            var ctx = new GenericContext(typeCtx.TypeParams, mgps);
            MethodSignature<TypeSig> sig;
            try { sig = md.DecodeSignature(_p, ctx); } catch { continue; }

            var (attrs, obs, allAttrs) = ReadAttributes(r, md.GetCustomAttributes());
            var isExt = a.HasFlag(MethodAttributes.Static) && allAttrs.Contains("System.Runtime.CompilerServices.ExtensionAttribute") && sig.ParameterTypes.Length > 0;
            var (plist, ps, _) = ParamList(r, md, sig, isExt);
            var (gpNames, where) = GenericParams(r, md.GetGenericParameters(), ctx, 0);
            var mods = MethodMods(a, inInterface);
            if (allAttrs.Contains("System.Runtime.CompilerServices.AsyncStateMachineAttribute") || allAttrs.Contains("System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")) mods.Add("async");
            if (allAttrs.Contains("System.Runtime.CompilerServices.IsReadOnlyAttribute") && !a.HasFlag(MethodAttributes.Static)) mods.Add("readonly");
            var modText = mods.Count > 0 ? string.Join(' ', mods) + " " : "";
            var gpText = gpNames.Count > 0 ? "<" + string.Join(", ", gpNames) + ">" : "";

            var docParams = sig.ParameterTypes.Length > 0 ? "(" + string.Join(",", sig.ParameterTypes.Select(x => x.DocName())) + ")" : "";
            var docName = isCtor ? "#ctor" : name.Replace('.', '#');
            var id = $"M:{tid}.{docName}{(mgps.Length > 0 ? "``" + mgps.Length : "")}{docParams}";
            if (name is "op_Implicit" or "op_Explicit") id += "~" + sig.ReturnType.DocName();

            var m = new MemberDto { Id = id, Vis = vis, Mods = mods.Count > 0 ? mods : null, Obsolete = obs, Attributes = attrs.Count > 0 ? attrs : null };
            if (isCtor)
            {
                m.Kind = "ctor";
                m.Name = typeShortName;
                m.Sig = $"{vis} {typeShortName}({plist})";
            }
            else if (isOp)
            {
                m.Kind = "operator";
                m.TypeText = sig.ReturnType.Display();
                if (name is "op_Implicit" or "op_Explicit")
                {
                    var conv = name == "op_Implicit" ? "implicit" : "explicit";
                    m.Name = $"{conv} operator {sig.ReturnType.Display()}";
                    m.Sig = $"{vis} static {conv} operator {sig.ReturnType.Display()}({plist})";
                }
                else
                {
                    var sym = Operators.TryGetValue(name, out var o) ? o : name;
                    m.Name = "operator " + sym;
                    m.Sig = $"{vis} {modText}{sig.ReturnType.Display()} operator {sym}({plist})";
                }
            }
            else
            {
                m.Kind = "method";
                m.Name = name + gpText;
                m.TypeText = sig.ReturnType.Display();
                m.Sig = $"{vis} {modText}{sig.ReturnType.Display()} {name}{gpText}({plist}){where}";
                if (isExt)
                {
                    var target = sig.ParameterTypes[0].StripByRef();
                    if (target.Kind == SigKind.MethodParam)
                    {
                        // `this T x where T : IFoo` → extension of IFoo
                        var gph = md.GetGenericParameters()[target.Index];
                        var cons = r.GetGenericParameter(gph).GetConstraints();
                        if (cons.Count > 0)
                        {
                            try { target = _p.Decode(r, r.GetGenericParameterConstraint(cons[0]).Type, ctx); } catch { }
                        }
                    }
                    if (target.Kind is SigKind.SZArray or SigKind.Array) target = target.Elem!;
                    m.ExtensionOf = target.DefinitionId;
                    if (m.ExtensionOf is not null) Reference(target.Kind == SigKind.GenericInst ? target.Elem! : target);
                }
            }
            SetRefs(m, isCtor ? null : sig.ReturnType, sig.ParameterTypes);
            AddMember(t, m);
        }
    }

    private bool AnalyzeType(MetadataReader r, TypeDefinitionHandle th, string asmName, string? pkg)
    {
        var td = r.GetTypeDefinition(th);
        var rawName = r.GetString(td.Name);
        if (rawName == "<Module>" || rawName.Contains('<') || rawName.StartsWith("__")) return false;

        var self = _p.GetTypeFromDefinition(r, th, 0);
        var id = self.DefinitionId!;

        if (!IsVisible(r, td)) { _hidden.Add(id); return false; }

        var (attrs, obsolete, allAttrs) = ReadAttributes(r, td.GetCustomAttributes());
        if (allAttrs.Contains("System.Runtime.CompilerServices.CompilerGeneratedAttribute")) { _hidden.Add(id); return false; }
        if (allAttrs.Contains("Microsoft.CodeAnalysis.EmbeddedAttribute")) { _hidden.Add(id); return false; }

        // generic parameter names (metadata repeats the outer type's parameters on nested types)
        var allGpNames = td.GetGenericParameters().Select(h => r.GetString(r.GetGenericParameter(h).Name)).ToArray();
        var declHandle = td.GetDeclaringType();
        var outerCount = declHandle.IsNil ? 0 : r.GetTypeDefinition(declHandle).GetGenericParameters().Count;
        var ctx = new GenericContext(allGpNames, Array.Empty<string>());

        TypeSig? baseSig = null;
        if (!td.BaseType.IsNil) { try { baseSig = _p.Decode(r, td.BaseType, ctx); } catch { } }
        var baseId = baseSig?.DefinitionId;

        var methodNames = td.GetMethods().Select(h => r.GetString(r.GetMethodDefinition(h).Name)).ToHashSet();
        string kind;
        var a = td.Attributes;
        if (a.HasFlag(TypeAttributes.Interface)) kind = "interface";
        else if (baseId == "T:System.Enum") kind = "enum";
        else if (baseId == "T:System.ValueType" && id != "T:System.Enum") kind = methodNames.Contains("PrintMembers") ? "record struct" : "struct";
        else if (baseId is "T:System.MulticastDelegate" && id != "T:System.MulticastDelegate") kind = "delegate";
        else kind = methodNames.Contains("<Clone>$") ? "record" : "class";

        var mods = new List<string>();
        if (kind is "class" or "record")
        {
            if (a.HasFlag(TypeAttributes.Abstract) && a.HasFlag(TypeAttributes.Sealed)) mods.Add("static");
            else if (a.HasFlag(TypeAttributes.Abstract)) mods.Add("abstract");
            else if (a.HasFlag(TypeAttributes.Sealed)) mods.Add("sealed");
        }
        if (kind is "struct" or "record struct")
        {
            if (allAttrs.Contains("System.Runtime.CompilerServices.IsReadOnlyAttribute")) mods.Add("readonly");
            if (allAttrs.Contains("System.Runtime.CompilerServices.IsByRefLikeAttribute")) mods.Add("ref");
        }

        var (ownGps, where) = GenericParams(r, td.GetGenericParameters(), ctx, outerCount);
        var displayName = self.Names[^1] + (ownGps.Count > 0 ? "<" + string.Join(", ", ownGps.Select(g => g.Replace("in ", "").Replace("out ", ""))) + ">" : "");

        // full display (outer chain) using generic param names
        var full = new StringBuilder();
        int gi = 0;
        for (int i = 0; i < self.Names.Length; i++)
        {
            if (i > 0) full.Append('.');
            full.Append(self.Names[i]);
            if (self.Arities[i] > 0)
            {
                full.Append('<').Append(string.Join(", ", allGpNames.Skip(gi).Take(self.Arities[i]))).Append('>');
                gi += self.Arities[i];
            }
        }

        var t = new TypeDto
        {
            Id = id,
            Name = displayName,
            Full = full.ToString(),
            Ns = self.Ns,
            Asm = asmName,
            Pkg = pkg,
            Kind = kind,
            Vis = TypeVis(a),
            Mods = mods.Count > 0 ? mods : null,
            Attributes = attrs.Count > 0 ? attrs : null,
            Obsolete = obsolete,
            GenericParams = ownGps.Count > 0 ? ownGps : null,
        };
        if (!declHandle.IsNil) t.DeclaringType = _p.GetTypeFromDefinition(r, declHandle, 0).DefinitionId;

        var inheritText = new List<string>();
        if (baseSig is not null && kind is "class" or "record" && baseId is not "T:System.Object")
        {
            t.Base = baseId;
            t.BaseText = baseSig.Display();
            Reference(baseSig);
            inheritText.Add(t.BaseText);
        }
        if (kind == "enum")
        {
            var underlying = td.GetFields().Select(h => r.GetFieldDefinition(h)).FirstOrDefault(f => r.GetString(f.Name) == "value__");
            if (!underlying.Equals(default(FieldDefinition)))
            {
                var u = underlying.DecodeSignature(_p, ctx).Display();
                if (u != "int") inheritText.Add(u);
            }
        }

        var ifaces = new List<string>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            try
            {
                var isig = _p.Decode(r, r.GetInterfaceImplementation(ih).Interface, ctx);
                var iid = isig.DefinitionId;
                if (iid is null) continue;
                ifaces.Add(iid);
                Reference(isig);
                inheritText.Add(isig.Display());
            }
            catch { }
        }
        if (ifaces.Count > 0) t.Interfaces = ifaces.Distinct().ToList();

        // signature text
        var kw = kind switch { "record struct" => "record struct", _ => kind };
        var sigSb = new StringBuilder();
        sigSb.Append(t.Vis).Append(' ');
        if (mods.Count > 0) sigSb.Append(string.Join(' ', mods)).Append(' ');

        MethodDefinition? invoke = null;
        if (kind == "delegate")
        {
            var ih = td.GetMethods().FirstOrDefault(h => r.GetString(r.GetMethodDefinition(h).Name) == "Invoke");
            if (!ih.IsNil) invoke = r.GetMethodDefinition(ih);
        }

        if (invoke is { } inv)
        {
            var msig = inv.DecodeSignature(_p, ctx);
            var (plist, _, _) = ParamList(r, inv, msig, false);
            sigSb.Append("delegate ").Append(msig.ReturnType.Display()).Append(' ')
                 .Append(self.Names[^1]).Append(ownGps.Count > 0 ? "<" + string.Join(", ", ownGps) + ">" : "")
                 .Append('(').Append(plist).Append(')').Append(where);
            Reference(msig.ReturnType);
            foreach (var pt in msig.ParameterTypes) Reference(pt);
        }
        else
        {
            sigSb.Append(kw).Append(' ').Append(self.Names[^1]);
            if (ownGps.Count > 0) sigSb.Append('<').Append(string.Join(", ", ownGps)).Append('>');
            if (inheritText.Count > 0) sigSb.Append(" : ").Append(string.Join(", ", inheritText));
            sigSb.Append(where);
        }
        t.Sig = sigSb.ToString();

        AnalyzeMembers(r, td, t, ctx, kind);

        if (_types.TryGetValue(id, out var primary))
        {
            // Same type identity in another assembly: typically a static/extension class that several packages
            // contribute to (e.g. LoggingBuilderExtensions). Merge it and remember which package contributed what.
            primary.Parts ??= new() { new TypePartDto { Asm = primary.Asm, Pkg = primary.Pkg } };
            primary.Parts.Add(new TypePartDto { Asm = asmName, Pkg = pkg });
            var existing = primary.Members.Select(m => m.Id).ToHashSet();
            foreach (var m in t.Members.Where(m => existing.Add(m.Id)))
            {
                m.Asm = asmName; m.Pkg = pkg;
                primary.Members.Add(m);
            }
            if (t.Interfaces is not null)
                primary.Interfaces = (primary.Interfaces ?? new()).Concat(t.Interfaces).Distinct().ToList();
            return true;
        }
        _types[id] = t;
        return true;
    }

    private string AttrTypeName(MetadataReader r, CustomAttribute ca)
    {
        EntityHandle parent;
        if (ca.Constructor.Kind == HandleKind.MemberReference) parent = r.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
        else if (ca.Constructor.Kind == HandleKind.MethodDefinition) parent = r.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType();
        else return "";
        try
        {
            if (parent.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
            {
                var sig = _p.Decode(r, parent, GenericContext.Empty);
                return (sig.Kind == SigKind.GenericInst ? sig.Elem! : sig).DocName();
            }
        }
        catch { }
        return "";
    }

    private IEnumerable<string> BaseChain(TypeDto t)
    {
        var seen = new HashSet<string>();
        var cur = t.Base;
        while (cur is not null && seen.Add(cur))
        {
            yield return cur;
            cur = _types.TryGetValue(cur, out var bt) ? bt.Base : null;
        }
    }

    private (string id, DocDto doc)? FindInheritedDoc(TypeDto owner, MemberDto m)
    {
        if (m.Doc!.InheritCref is { } cref && _docs.TryGetValue(cref, out var cd)) return (cref, cd);
        var prefix = m.Id[..2];
        var suffix = m.Id[(2 + owner.Id.Length - 2)..]; // ".Name(params)"
        var nameOnly = m.Kind == "ctor" ? ".#ctor" : "." + m.Id[(2 + owner.Id.Length - 2 + 1)..].Split('(', '`', '~')[0];
        var paramCount = m.Id.Contains('(') ? m.Id.Count(c => c == ',') + 1 : 0;

        foreach (var candidate in BaseChain(owner).Concat(AllInterfaces(owner)))
        {
            var tid = candidate[2..];
            if (_docs.TryGetValue(prefix + tid + suffix, out var d) && !d.IsEmpty && !d.Inherit) return (prefix + tid + suffix, d);
        }
        // fallback: same name + parameter count (handles generic substitution, e.g. Foo<T>.M(T) vs Bar.M(int))
        foreach (var candidate in BaseChain(owner).Concat(AllInterfaces(owner)))
        {
            var tid = candidate[2..];
            var start = prefix + tid + nameOnly;
            foreach (var kv in _docs)
            {
                if (!kv.Key.StartsWith(start, StringComparison.Ordinal)) continue;
                var rest = kv.Key[start.Length..];
                if (rest.Length > 0 && rest[0] is not '(' and not '`' and not '~') continue;
                var pc = kv.Key.Contains('(') ? kv.Key.Count(c => c == ',') + 1 : 0;
                if (pc == paramCount && !kv.Value.IsEmpty && !kv.Value.Inherit) return (kv.Key, kv.Value);
            }
        }
        return null;
    }

    private (List<string> names, string where) GenericParams(MetadataReader r, GenericParameterHandleCollection gps, GenericContext ctx, int skip)
    {
        var names = new List<string>();
        var where = new StringBuilder();
        int i = 0;
        foreach (var h in gps)
        {
            if (i++ < skip) continue;
            var gp = r.GetGenericParameter(h);
            var name = r.GetString(gp.Name);
            var variance = (gp.Attributes & GenericParameterAttributes.VarianceMask) switch
            {
                GenericParameterAttributes.Covariant => "out ",
                GenericParameterAttributes.Contravariant => "in ",
                _ => ""
            };
            names.Add(variance + name);

            var parts = new List<string>();
            var special = gp.Attributes & GenericParameterAttributes.SpecialConstraintMask;
            var isStruct = special.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint);
            if (special.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint)) parts.Add("class");
            if (isStruct) parts.Add("struct");
            foreach (var ch in gp.GetConstraints())
            {
                try
                {
                    var c = _p.Decode(r, r.GetGenericParameterConstraint(ch).Type, ctx);
                    if (isStruct && c.DefinitionId == "T:System.ValueType") continue;
                    Reference(c);
                    parts.Add(c.Display());
                }
                catch { }
            }
            if (special.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint) && !isStruct) parts.Add("new()");
            if (parts.Count > 0) where.Append(" where ").Append(name).Append(" : ").Append(string.Join(", ", parts));
        }
        return (names, where.ToString());
    }

    private bool IsVisible(MetadataReader r, TypeDefinition td)
    {
        if (_nonPublic) return true;
        var vis = td.Attributes & TypeAttributes.VisibilityMask;
        var decl = td.GetDeclaringType();
        if (decl.IsNil) return vis == TypeAttributes.Public;
        if (vis is not (TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem)) return false;
        return IsVisible(r, r.GetTypeDefinition(decl));
    }

    private bool MemberVisible(string vis) => _nonPublic || VisRank(vis) >= 3;

    private List<string> MethodMods(MethodAttributes a, bool inInterface)
    {
        var m = new List<string>();
        if (a.HasFlag(MethodAttributes.Static)) m.Add("static");
        if (inInterface)
        {
            if (a.HasFlag(MethodAttributes.Static) && a.HasFlag(MethodAttributes.Abstract)) m.Add("abstract");
            else if (a.HasFlag(MethodAttributes.Static) && a.HasFlag(MethodAttributes.Virtual)) m.Add("virtual");
            else if (!a.HasFlag(MethodAttributes.Static) && !a.HasFlag(MethodAttributes.Abstract) && a.HasFlag(MethodAttributes.Virtual)) m.Add("default");
            return m;
        }
        if (a.HasFlag(MethodAttributes.Abstract)) m.Add("abstract");
        else if (a.HasFlag(MethodAttributes.Virtual))
        {
            var newSlot = a.HasFlag(MethodAttributes.NewSlot);
            var final = a.HasFlag(MethodAttributes.Final);
            if (newSlot && !final) m.Add("virtual");
            else if (!newSlot && final) { m.Add("sealed"); m.Add("override"); }
            else if (!newSlot) m.Add("override");
        }
        return m;
    }

    private (string text, List<(string name, TypeSig type)> ps, bool isExt) ParamList(MetadataReader r, MethodDefinition md, MethodSignature<TypeSig> sig, bool isExtension)
    {
        var count = sig.ParameterTypes.Length;
        var names = new string?[count];
        var flags = new ParameterAttributes[count];
        var defaults = new string?[count];
        var isParams = new bool[count];
        var isIn = new bool[count];
        foreach (var ph in md.GetParameters())
        {
            var p = r.GetParameter(ph);
            var idx = p.SequenceNumber - 1;
            if (idx < 0 || idx >= count) continue;
            names[idx] = r.GetString(p.Name);
            flags[idx] = p.Attributes;
            if (p.Attributes.HasFlag(ParameterAttributes.HasDefault)) defaults[idx] = ConstantText(r, p.GetDefaultValue());
            else if (p.Attributes.HasFlag(ParameterAttributes.Optional)) defaults[idx] = "default";
            foreach (var cah in p.GetCustomAttributes())
            {
                var n = AttrTypeName(r, r.GetCustomAttribute(cah));
                if (n == "System.ParamArrayAttribute") isParams[idx] = true;
                else if (n is "System.Runtime.CompilerServices.IsReadOnlyAttribute" or "System.Runtime.CompilerServices.RequiresLocationAttribute") isIn[idx] = true;
            }
        }
        var parts = new List<string>();
        var ps = new List<(string, TypeSig)>();
        for (int i = 0; i < count; i++)
        {
            var pt = sig.ParameterTypes[i];
            var sb = new StringBuilder();
            if (i == 0 && isExtension) sb.Append("this ");
            if (isParams[i]) sb.Append("params ");
            if (pt.Kind == SigKind.ByRef)
            {
                var f = flags[i];
                sb.Append(f.HasFlag(ParameterAttributes.Out) && !f.HasFlag(ParameterAttributes.In) ? "out " : isIn[i] ? "in " : "ref ");
                sb.Append(pt.Elem!.Display());
            }
            else sb.Append(pt.Display());
            var name = names[i] ?? $"arg{i}";
            sb.Append(' ').Append(name);
            if (defaults[i] is not null) sb.Append(" = ").Append(defaults[i]);
            parts.Add(sb.ToString());
            ps.Add((name, pt));
        }
        return (string.Join(", ", parts), ps, isExtension);
    }

    private void PruneUnused()
    {
        if (_filteredPackages is null) return;
        bool Filtered(TypeDto t) => t.Pkg is not null && _filteredPackages.Contains(t.Pkg);
        var removed = _types.Values.Where(t => Filtered(t) && !_seeds.Contains(t.Id)).ToList();
        var total = _types.Values.Count(Filtered);
        foreach (var t in removed) _types.Remove(t.Id);
        _log($"Kept {total - removed.Count} of {total} public package types (the ones the solution's code uses directly)");
    }

    private (List<string> list, string? obsolete, HashSet<string> all) ReadAttributes(MetadataReader r, CustomAttributeHandleCollection handles)
    {
        var list = new List<string>();
        var all = new HashSet<string>(StringComparer.Ordinal);
        string? obsolete = null;
        foreach (var h in handles)
        {
            var ca = r.GetCustomAttribute(h);
            var name = AttrTypeName(r, ca);
            if (name.Length == 0) continue;
            all.Add(name);
            if (name == "System.ObsoleteAttribute")
            {
                obsolete = "Obsolete";
                try
                {
                    var v = ca.DecodeValue(_p);
                    if (v.FixedArguments.Length > 0 && v.FixedArguments[0].Value is string s && s.Length > 0) obsolete = s;
                }
                catch { }
            }
            if (NoiseAttributes.Contains(name) || name.StartsWith("System.Runtime.CompilerServices.") || name.StartsWith("System.Diagnostics.CodeAnalysis.") || name.StartsWith("Microsoft.CodeAnalysis.")) continue;
            var shortName = name[(name.LastIndexOf('.') + 1)..];
            if (shortName.EndsWith("Attribute")) shortName = shortName[..^"Attribute".Length];
            if (!list.Contains(shortName)) list.Add(shortName);
        }
        return (list, obsolete, all);
    }

    private void Reference(TypeSig sig)
    {
        var set = new HashSet<string>();
        sig.CollectRefs(set);
        foreach (var id in set)
            if (!_referenced.ContainsKey(id)) _referenced[id] = FindNamed(sig, id) ?? sig;
    }

    private void SetRefs(MemberDto m, TypeSig? own, IEnumerable<TypeSig>? others)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        if (own is not null)
        {
            var o = new HashSet<string>(StringComparer.Ordinal);
            own.CollectRefs(o);
            if (o.Count > 0) m.TypeRefs = o.ToList();
            foreach (var x in o) all.Add(x);
            Reference(own);
        }
        if (others is not null)
            foreach (var s in others) { s.CollectRefs(all); Reference(s); }
        if (all.Count > 0) m.Refs = all.ToList();
    }
}