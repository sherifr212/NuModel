using System.Text.RegularExpressions;

namespace NuModel;

/// <summary>
/// Detects design patterns (GoF and common .NET / Microsoft patterns) from the structure of the model alone:
/// inheritance, implemented interfaces, constructor parameters, the types of fields and properties, method names and
/// return types, modifiers. It is deterministic and uses no AI. Every finding carries the structural facts that matched
/// and a confidence: "high" when the structure alone is characteristic, "medium" when a naming convention is also
/// needed (e.g. *Adapter, *Repository). Findings are hints for exploration, not proofs of intent.
/// </summary>
public static class PatternDetector
{
    private const string Creational = "GoF creational", Structural = "GoF structural", Behavioral = "GoF behavioral", DotNet = ".NET / Microsoft";

    // interfaces that say nothing about a type's role (a class "implementing" them and holding one is not a decorator)
    private static readonly HashSet<string> Marker = new(StringComparer.Ordinal)
    {
        "T:System.IDisposable", "T:System.IAsyncDisposable", "T:System.IEquatable`1", "T:System.IComparable", "T:System.IComparable`1",
        "T:System.ICloneable", "T:System.IFormattable", "T:System.ISpanFormattable", "T:System.IUtf8SpanFormattable",
        "T:System.Runtime.Serialization.ISerializable", "T:System.Runtime.Serialization.IDeserializationCallback",
        "T:System.Collections.IEnumerable", "T:System.Collections.ICollection", "T:System.Collections.IStructuralEquatable",
        "T:System.Collections.IStructuralComparable", "T:System.IParsable`1", "T:System.ISpanParsable`1", "T:System.IUtf8SpanParsable`1",
        "T:System.Object", "T:System.ValueType", "T:System.Enum", "T:System.Attribute", "T:System.Exception", "T:System.EventArgs",
    };
    private static readonly HashSet<string> AbstractExternals = new(StringComparer.Ordinal)
    {
        "T:System.IO.Stream", "T:System.IO.TextWriter", "T:System.IO.TextReader", "T:System.Net.Http.HttpMessageHandler",
        "T:System.Data.Common.DbConnection", "T:System.Data.Common.DbCommand", "T:System.Text.Json.Serialization.JsonConverter`1",
    };
    private static readonly Regex CreateName = new("^(Create|Make|New|Build)([A-Z]|$)", RegexOptions.Compiled);

    private sealed class Ctx(ModelRoot model)
    {
        public readonly Dictionary<string, TypeDto> Types = model.Types.ToDictionary(t => t.Id, StringComparer.Ordinal);
        public readonly Dictionary<string, List<TypeDto>> Implementers = new(StringComparer.Ordinal); // direct + inherited
        public readonly Dictionary<string, List<TypeDto>> Derived = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<(TypeDto owner, MemberDto m)>> ExtensionsOf = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<TypeDto>> HeldBy = new(StringComparer.Ordinal); // ctor param / field / property
        public readonly Dictionary<TypeDto, List<PatternDto>> Found = new();

        public void Index()
        {
            foreach (var t in Types.Values)
            {
                if (t.Base is not null) Add(Derived, t.Base, t);
                foreach (var i in AllInterfaces(t)) Add(Implementers, i, t);
                foreach (var m in t.Members)
                    if (m.ExtensionOf is not null) Add(ExtensionsOf, m.ExtensionOf, (t, m));
                foreach (var h in Held(t).Concat(CtorParams(t)).Distinct()) if (h != t.Id) Add(HeldBy, h, t);
            }
        }

        private static void Add<T>(Dictionary<string, List<T>> d, string k, T v) { if (!d.TryGetValue(k, out var l)) d[k] = l = new(); if (!l.Contains(v)) l.Add(v); }

        public IEnumerable<string> BaseChain(TypeDto t)
        {
            var seen = new HashSet<string>();
            for (var b = t.Base; b is not null && seen.Add(b); b = Types.TryGetValue(b, out var bt) ? bt.Base : null) yield return b;
        }

        public HashSet<string> AllInterfaces(TypeDto t)
        {
            var set = new HashSet<string>(t.Interfaces ?? new(), StringComparer.Ordinal);
            foreach (var b in BaseChain(t)) if (Types.TryGetValue(b, out var bt) && bt.Interfaces is not null) set.UnionWith(bt.Interfaces);
            return set;
        }

        public HashSet<string> Supertypes(TypeDto t) { var s = AllInterfaces(t); s.UnionWith(BaseChain(t)); return s; }

        public static IEnumerable<string> CtorParams(TypeDto t) =>
            t.Members.Where(m => m.Kind == "ctor").SelectMany(m => m.Refs ?? new());

        public static IEnumerable<string> Held(TypeDto t) =>
            t.Members.Where(m => m.Kind is "field" or "property" && !(m.Mods?.Contains("static") ?? false)).SelectMany(m => m.TypeRefs ?? new());

        public bool IsAbstraction(string id)
        {
            if (Marker.Contains(id) || id.StartsWith("T:System.Numerics.", StringComparison.Ordinal)) return false;
            if (Types.TryGetValue(id, out var t)) return t.Kind == "interface" || (t.Mods?.Contains("abstract") ?? false);
            return AbstractExternals.Contains(id) || Regex.IsMatch(Short(id), "^I[A-Z]");
        }

        public bool IsConcrete(TypeDto t) => t.Kind is "class" or "record" && !(t.Mods?.Contains("abstract") ?? false) && !(t.Mods?.Contains("static") ?? false);

        public void Report(TypeDto t, string name, string family, string role, string why, IEnumerable<string>? with = null, string conf = "high")
        {
            if (!Found.TryGetValue(t, out var l)) Found[t] = l = new();
            if (l.Any(p => p.Name == name && p.Role == role)) return;
            var related = with?.Where(x => x != t.Id).Distinct().Take(40).ToList();
            l.Add(new PatternDto { Name = name, Family = family, Role = role, Evidence = why, Related = related is { Count: > 0 } ? related : null, Confidence = conf });
        }
    }

    public static string Short(string id)
    {
        var s = id.StartsWith("T:") ? id[2..] : id;
        s = s[(s.LastIndexOf('.') + 1)..];
        var tick = s.IndexOf('`');
        return tick >= 0 ? s[..tick] : s;
    }

    private static string Name(Ctx c, string id) => c.Types.TryGetValue(id, out var t) ? t.Name : Short(id);

    /// <summary>Runs every detector and attaches the findings to <see cref="TypeDto.Patterns"/>. Returns the number of findings.</summary>
    public static int Detect(ModelRoot model)
    {
        var c = new Ctx(model);
        c.Index();
        foreach (var t in model.Types)
        {
            try
            {
                Singleton(c, t); NullObject(c, t); Factories(c, t); Builder(c, t); Prototype(c, t);
                Wrappers(c, t); Bridge(c, t); Facade(c, t);
                Strategy(c, t); TemplateMethod(c, t); Observer(c, t); Visitor(c, t); Command(c, t); Chain(c, t); Iterator(c, t); Mediator(c, t);
                DotNetPatterns(c, t);
            }
            catch { /* a detector must never break the analysis */ }
        }
        var n = 0;
        foreach (var (t, l) in c.Found) { t.Patterns = l.OrderBy(p => p.Family).ThenBy(p => p.Name).ToList(); n += l.Count; }
        return n;
    }

    // ------------------------------------------------------------------------------------------------ creational

    private static void Singleton(Ctx c, TypeDto t)
    {
        if (t.Kind is not ("class" or "record") || (t.Mods?.Contains("static") ?? false)) return;
        var ctors = t.Members.Where(m => m.Kind == "ctor").ToList();
        if (ctors.Count == 0 || ctors.Any(m => m.Vis is "public" or "protected" or "protected internal" or "internal")) return;
        var holder = t.Members.FirstOrDefault(m => m.Kind is "field" or "property" && (m.Mods?.Contains("static") ?? false) && m.TypeText == t.Name);
        if (holder is null) return;
        c.Report(t, "Singleton", Creational, "Singleton", $"only private constructors; static {holder.Kind} {holder.Name} holds the single instance");
    }

    private static void Factories(Ctx c, TypeDto t)
    {
        bool ReturnsAbstraction(MemberDto m, out string ret)
        {
            ret = (m.TypeRefs ?? new()).FirstOrDefault(r => r != t.Id && c.IsAbstraction(r)) ?? "";
            return m.Kind == "method" && ret.Length > 0 && CreateName.IsMatch(m.Name);
        }
        var creators = t.Members.Select(m => (m, ok: ReturnsAbstraction(m, out var r), r)).Where(x => x.ok).ToList();
        var isAbstract = t.Kind == "interface" || (t.Mods?.Contains("abstract") ?? false);

        if (isAbstract && creators.Count > 0 && (t.Kind == "interface" || creators.Any(x => x.m.Mods?.Contains("abstract") ?? false)))
        {
            var products = creators.Select(x => x.r).Distinct().ToList();
            var concrete = (t.Kind == "interface" ? c.Implementers : c.Derived).GetValueOrDefault(t.Id, new()).Where(c.IsConcrete).ToList();
            if (products.Count >= 2 || Short(t.Id).EndsWith("Factory"))
            {
                c.Report(t, "Abstract Factory", Creational, "AbstractFactory",
                    $"abstract creation methods {string.Join(", ", creators.Select(x => x.m.Name).Distinct().Take(4))} return abstractions ({string.Join(", ", products.Take(4).Select(p => Name(c, p)))})",
                    products.Concat(concrete.Select(x => x.Id)), products.Count >= 2 ? "high" : "medium");
                foreach (var f in concrete) c.Report(f, "Abstract Factory", Creational, "ConcreteFactory", $"implements the factory {t.Name}", new[] { t.Id });
                foreach (var p in products.Where(c.Types.ContainsKey)) c.Report(c.Types[p], "Abstract Factory", Creational, "AbstractProduct", $"created by {t.Name}", new[] { t.Id });
                return;
            }
        }
        // Factory Method: an overridable creation method in a class hierarchy
        var fm = t.Members.Where(m => m.Kind == "method" && m.Name.StartsWith("Create") && (m.Mods?.Contains("abstract") == true || m.Mods?.Contains("virtual") == true))
                          .Where(m => (m.TypeRefs ?? new()).Any(r => r != t.Id && c.IsAbstraction(r))).ToList();
        if (t.Kind is "class" or "record" && fm.Count > 0)
        {
            var subs = c.Derived.GetValueOrDefault(t.Id, new()).Where(d => d.Members.Any(m => fm.Any(f => f.Name == m.Name) && (m.Mods?.Contains("override") ?? false))).ToList();
            c.Report(t, "Factory Method", Creational, "Creator", $"overridable {string.Join(", ", fm.Select(m => m.Name).Distinct())} returns an abstraction" + (subs.Count > 0 ? $"; overridden in {subs.Count} subclass(es)" : ""),
                subs.Select(s => s.Id), subs.Count > 0 ? "high" : "medium");
            foreach (var s in subs) c.Report(s, "Factory Method", Creational, "ConcreteCreator", $"overrides the factory method of {t.Name}", new[] { t.Id });
            return;
        }
        // Simple (static) factory
        if (c.Supertypes(t).Any(s => Short(s).EndsWith("Factory"))) return; // already a ConcreteFactory of its interface
        if (t.Kind is "class" && (Short(t.Id).EndsWith("Factory") || (t.Mods?.Contains("static") ?? false) && creators.Count > 0 && creators.All(x => x.m.Mods?.Contains("static") ?? false))
            && creators.Count > 0 && !isAbstract)
            c.Report(t, "Factory", Creational, "Factory", $"creation methods {string.Join(", ", creators.Select(x => x.m.Name).Distinct().Take(4))} return abstractions",
                creators.Select(x => x.r), Short(t.Id).EndsWith("Factory") ? "high" : "medium");
    }

    private static void Builder(Ctx c, TypeDto t)
    {
        if (t.Kind is "enum" or "delegate") return;
        var fluent = t.Members.Where(m => m.Kind == "method" && !(m.Mods?.Contains("static") ?? false) && m.TypeText == t.Name).Select(m => m.Name).Distinct().ToList();
        var fluentExt = c.ExtensionsOf.GetValueOrDefault(t.Id, new()).Where(x => x.m.TypeText == t.Name).Select(x => x.m.Name).Distinct().ToList();
        var build = t.Members.FirstOrDefault(m => m.Kind == "method" && m.Name is "Build" or "BuildAsync" or "Create" or "ToImmutable" && m.TypeText != t.Name);
        if (build is not null && fluent.Count + fluentExt.Count >= 2)
            c.Report(t, "Builder", Creational, "Builder", $"{fluent.Count + fluentExt.Count} chainable configuration methods return the builder; {build.Name}() returns {build.TypeText}",
                build.TypeRefs, "high");
        else if (Short(t.Id).EndsWith("Builder") && fluent.Count + fluentExt.Count >= 2)
            c.Report(t, "Builder", Creational, "Builder", $"{fluent.Count + fluentExt.Count} chainable configuration methods (incl. {fluentExt.Count} extension methods) return the builder", null, "medium");
    }

    private static void Prototype(Ctx c, TypeDto t)
    {
        if (t.Kind is "record" or "record struct" or "enum") return;
        var clone = t.Members.FirstOrDefault(m => m.Kind == "method" && m.Name is "Clone" or "DeepClone" or "Copy" or "DeepCopy" && (m.TypeText == t.Name || (m.TypeRefs?.Contains(t.Id) ?? false)));
        if (clone is not null) c.Report(t, "Prototype", Creational, "Prototype", $"{clone.Name}() returns a copy of its own type {t.Name}");
        else if (t.Interfaces?.Contains("T:System.ICloneable") == true && c.IsConcrete(t)) c.Report(t, "Prototype", Creational, "Prototype", "implements ICloneable", null, "medium");
    }

    // ------------------------------------------------------------------------------------------------ structural

    private static void Wrappers(Ctx c, TypeDto t)
    {
        if (t.Kind is not ("class" or "record")) return;
        var supers = c.Supertypes(t).Where(c.IsAbstraction).ToList();
        if (supers.Count == 0) return;
        var ctorParams = Ctx.CtorParams(t).ToHashSet();
        var held = Ctx.Held(t).ToHashSet();
        var name = Short(t.Id);

        // Composite: is-a Component and holds a collection of Components
        foreach (var a in supers)
        {
            var coll = t.Members.FirstOrDefault(m => m.Kind is "field" or "property" && (m.TypeRefs?.Contains(a) ?? false)
                && m.TypeText is { } tt && (tt.EndsWith("[]") || (tt.Contains('<') && tt.Contains(Short(a)))) && tt != Short(a));
            if (coll is not null)
            {
                c.Report(t, "Composite", Structural, "Composite", $"is a {Name(c, a)} and holds {coll.Name} : {coll.TypeText}", new[] { a });
                if (c.Types.TryGetValue(a, out var at)) c.Report(at, "Composite", Structural, "Component", $"{t.Name} composes children of this type", new[] { t.Id });
                return;
            }
        }
        // Chain of responsibility: is-a Handler and receives the next Handler
        foreach (var a in supers)
        {
            var ctor = t.Members.FirstOrDefault(m => m.Kind == "ctor" && Regex.IsMatch(m.Sig, $@"\b{Regex.Escape(Short(a))}(<[^>]*>)?\??\s+(next|successor|nextHandler|innerHandler)\b", RegexOptions.IgnoreCase));
            if (ctor is not null)
            {
                c.Report(t, "Chain of Responsibility", Behavioral, "Handler", $"is a {Name(c, a)} and its constructor receives the next {Name(c, a)}", new[] { a });
                return;
            }
        }
        // Decorator / Proxy: is-a Component and wraps a Component
        foreach (var a in supers)
        {
            var viaCtor = ctorParams.Contains(a);
            if (!viaCtor && !held.Contains(a)) continue;
            if (c.Types.TryGetValue(a, out var at2) && at2.Kind == "interface" && at2.Members.Count == 0) continue; // empty marker interface
            var proxy = name.Contains("Proxy");
            var pattern = proxy ? "Proxy" : "Decorator";
            c.Report(t, pattern, Structural, pattern, $"is a {Name(c, a)} and {(viaCtor ? "receives" : "holds")} another {Name(c, a)} to delegate to", new[] { a });
            if (c.Types.TryGetValue(a, out var comp)) c.Report(comp, pattern, Structural, proxy ? "Subject" : "Component", $"{t.Name} wraps this type", new[] { t.Id });
            return;
        }
        // Adapter: is-a Target, wraps an unrelated Adaptee (naming needed: plenty of services hold unrelated dependencies)
        if (Regex.IsMatch(name, "Adapter|Wrapper"))
        {
            var adaptee = ctorParams.Concat(held).FirstOrDefault(x => x != t.Id && !supers.Contains(x) && !Marker.Contains(x)
                && !x.StartsWith("T:System.", StringComparison.Ordinal) && !(c.Types.TryGetValue(x, out var xt) && c.Supertypes(xt).Overlaps(supers)));
            if (adaptee is not null)
                c.Report(t, "Adapter", Structural, "Adapter", $"is a {Name(c, supers[0])} and wraps {Name(c, adaptee)}, which is not one", new[] { supers[0], adaptee }, "medium");
        }
    }

    private static void Bridge(Ctx c, TypeDto t)
    {
        if (t.Kind != "class" || !(t.Mods?.Contains("abstract") ?? false)) return;
        var refined = c.Derived.GetValueOrDefault(t.Id, new());
        if (refined.Count == 0) return;
        var mine = c.Supertypes(t);
        foreach (var impl in Ctx.CtorParams(t).Concat(Ctx.Held(t)).Distinct())
        {
            if (impl == t.Id || mine.Contains(impl) || !c.Types.TryGetValue(impl, out var it) || it.Kind != "interface") continue;
            var concrete = c.Implementers.GetValueOrDefault(impl, new()).Where(c.IsConcrete).ToList();
            if (concrete.Count < 2) continue;
            c.Report(t, "Bridge", Structural, "Abstraction", $"abstract, refined by {refined.Count} subclass(es), and delegates to the {it.Name} implementor ({concrete.Count} implementations)",
                refined.Select(r => r.Id).Append(impl), "medium");
            c.Report(it, "Bridge", Structural, "Implementor", $"implementation side of {t.Name}", concrete.Select(x => x.Id).Append(t.Id), "medium");
            return;
        }
    }

    private static void Facade(Ctx c, TypeDto t)
    {
        if (t.Kind != "class" || !Short(t.Id).EndsWith("Facade")) return;
        var parts = Ctx.CtorParams(t).Concat(Ctx.Held(t)).Where(x => x != t.Id && !x.StartsWith("T:System.")).Distinct().ToList();
        c.Report(t, "Facade", Structural, "Facade", $"named *Facade; fronts {parts.Count} collaborator(s)", parts, "medium");
    }

    // ------------------------------------------------------------------------------------------------ behavioral

    private static void Strategy(Ctx c, TypeDto t)
    {
        var abstractClass = t.Kind == "class" && (t.Mods?.Contains("abstract") ?? false);
        if (t.Kind != "interface" && !abstractClass) return;
        if (c.Found.TryGetValue(t, out var already) && already.Any(p => p.Family != DotNet)) return; // e.g. already an abstract factory
        var ops = t.Members.Where(m => m.Kind == "method" && !(m.Mods?.Contains("static") ?? false)).ToList();
        // a strategy is behavior, not data: a few operations, no properties/indexers/events
        if (ops.Count is 0 or > 3 || t.Members.Any(m => m.Kind is "property" or "indexer" or "event")) return;
        var concrete = (t.Kind == "interface" ? c.Implementers : c.Derived).GetValueOrDefault(t.Id, new()).Where(c.IsConcrete).ToList();
        if (concrete.Count < 2) return;
        // the context receives the strategy (constructor) or keeps it in a field; a public property returning it is not enough
        var contexts = c.HeldBy.GetValueOrDefault(t.Id, new()).Where(h => !c.Supertypes(h).Contains(t.Id)
            && (Ctx.CtorParams(h).Contains(t.Id) || h.Members.Any(m => m.Kind == "field" && (m.TypeRefs?.Contains(t.Id) ?? false)))).ToList();
        if (contexts.Count == 0) return;
        var isState = Short(t.Id).EndsWith("State");
        var name = isState ? "State" : "Strategy";
        c.Report(t, name, Behavioral, name, $"{concrete.Count} interchangeable implementations of {string.Join(", ", ops.Select(o => o.Name).Distinct())}; held by {string.Join(", ", contexts.Take(3).Select(x => x.Name))}",
            concrete.Select(x => x.Id).Concat(contexts.Select(x => x.Id)), isState || ops.Count > 1 ? "medium" : "high");
        foreach (var x in concrete) c.Report(x, name, Behavioral, "Concrete" + name, $"one of the {t.Name} implementations", new[] { t.Id });
        foreach (var x in contexts) c.Report(x, name, Behavioral, "Context", $"delegates to a {t.Name}", new[] { t.Id });
    }

    private static void TemplateMethod(Ctx c, TypeDto t)
    {
        if (t.Kind != "class" || !(t.Mods?.Contains("abstract") ?? false)) return;
        var hooks = t.Members.Where(m => m.Kind == "method" && m.Vis is "protected" or "protected internal" or "private protected" && (m.Mods?.Contains("abstract") ?? false)).ToList();
        var templates = t.Members.Where(m => m.Kind == "method" && m.Vis == "public" && !(m.Mods ?? new()).Intersect(new[] { "abstract", "virtual", "override", "static" }).Any()).ToList();
        if (hooks.Count == 0 || templates.Count == 0) return;
        var subs = c.Derived.GetValueOrDefault(t.Id, new());
        c.Report(t, "Template Method", Behavioral, "AbstractClass", $"public {string.Join(", ", templates.Select(m => m.Name).Distinct().Take(3))} rely on protected abstract steps {string.Join(", ", hooks.Select(m => m.Name).Distinct().Take(4))}",
            subs.Select(s => s.Id));
        foreach (var s in subs.Where(c.IsConcrete)) c.Report(s, "Template Method", Behavioral, "ConcreteClass", $"implements the steps of {t.Name}", new[] { t.Id });
    }

    private static void Observer(Ctx c, TypeDto t)
    {
        var ifs = c.AllInterfaces(t);
        if (ifs.Contains("T:System.IObservable`1")) c.Report(t, "Observer", Behavioral, "Subject", "implements IObservable<T>");
        if (ifs.Contains("T:System.IObserver`1")) c.Report(t, "Observer", Behavioral, "Observer", "implements IObserver<T>");
        if (t.Kind == "interface" && Regex.IsMatch(Short(t.Id), "(Listener|Observer|Subscriber)$") && t.Members.Any(m => m.Kind == "method" && m.Name.StartsWith("On")))
        {
            var subjects = c.HeldBy.GetValueOrDefault(t.Id, new());
            c.Report(t, "Observer", Behavioral, "Observer", "listener interface with On* notification methods", subjects.Select(s => s.Id).Concat(c.Implementers.GetValueOrDefault(t.Id, new()).Select(x => x.Id)), "medium");
        }
    }

    private static void Visitor(Ctx c, TypeDto t)
    {
        if (t.Kind != "interface" && !(t.Kind == "class" && (t.Mods?.Contains("abstract") ?? false))) return;
        var visits = t.Members.Where(m => m.Kind == "method" && m.Name.StartsWith("Visit") && m.Sig.Count(ch => ch == ',') == 0 && m.Sig.Contains('(') && !m.Sig.EndsWith("()")).ToList();
        if (visits.Count < 2) return;
        var elements = c.Types.Values.Where(e => e.Members.Any(m => m.Kind == "method" && m.Name.StartsWith("Accept") && (m.Refs?.Contains(t.Id) ?? false))).ToList();
        var concrete = (t.Kind == "interface" ? c.Implementers : c.Derived).GetValueOrDefault(t.Id, new()).Where(c.IsConcrete).ToList();
        c.Report(t, "Visitor", Behavioral, "Visitor", $"{visits.Count} Visit* methods, one per element type" + (elements.Count > 0 ? $"; {elements.Count} element type(s) Accept it" : ""),
            elements.Select(e => e.Id).Concat(concrete.Select(x => x.Id)), elements.Count > 0 ? "high" : "medium");
        foreach (var e in elements) c.Report(e, "Visitor", Behavioral, "Element", $"Accept({t.Name}) double-dispatches to the visitor", new[] { t.Id });
        foreach (var x in concrete) c.Report(x, "Visitor", Behavioral, "ConcreteVisitor", $"implements {t.Name}", new[] { t.Id });
    }

    private static void Command(Ctx c, TypeDto t)
    {
        var ifs = c.AllInterfaces(t);
        if (ifs.Contains("T:System.Windows.Input.ICommand") && c.IsConcrete(t)) { c.Report(t, "Command", Behavioral, "ConcreteCommand", "implements System.Windows.Input.ICommand"); return; }
        if (t.Kind != "interface") return;
        var ops = t.Members.Where(m => m.Kind == "method").ToList();
        if (ops.Count != 1 || !Regex.IsMatch(ops[0].Name, "^(Execute|Run|Invoke|Undo|Do)(Async)?$")) return;
        var concrete = c.Implementers.GetValueOrDefault(t.Id, new()).Where(c.IsConcrete).ToList();
        if (concrete.Count < 2) return;
        c.Report(t, "Command", Behavioral, "Command", $"single {ops[0].Name} operation with {concrete.Count} implementations", concrete.Select(x => x.Id));
        foreach (var x in concrete) c.Report(x, "Command", Behavioral, "ConcreteCommand", $"implements {t.Name}", new[] { t.Id });
    }

    private static void Chain(Ctx c, TypeDto t)
    {
        if (t.Kind is not ("class" or "record")) return;
        var supers = c.Supertypes(t);
        if (supers.Contains("T:System.Net.Http.DelegatingHandler"))
            c.Report(t, "Chain of Responsibility", Behavioral, "Handler", "a DelegatingHandler in the HttpClient message-handler pipeline", null);
        var ctorTakesNext = Ctx.CtorParams(t).Contains("T:Microsoft.AspNetCore.Http.RequestDelegate");
        if (ctorTakesNext && t.Members.Any(m => m.Kind == "method" && m.Name is "Invoke" or "InvokeAsync"))
            c.Report(t, "Chain of Responsibility", Behavioral, "Middleware", "ASP.NET Core middleware: receives the next RequestDelegate and exposes Invoke/InvokeAsync", null);
    }

    private static void Iterator(Ctx c, TypeDto t)
    {
        var ifs = c.AllInterfaces(t);
        if (ifs.Contains("T:System.Collections.Generic.IEnumerator`1") || ifs.Contains("T:System.Collections.IEnumerator") || ifs.Contains("T:System.Collections.Generic.IAsyncEnumerator`1"))
            c.Report(t, "Iterator", Behavioral, "Iterator", "implements an enumerator interface (MoveNext/Current)");
    }

    private static void Mediator(Ctx c, TypeDto t)
    {
        var ifs = c.AllInterfaces(t);
        if (ifs.Contains("T:MediatR.IMediator") || (t.Kind == "class" && Short(t.Id).EndsWith("Mediator")))
            c.Report(t, "Mediator", Behavioral, "Mediator", ifs.Contains("T:MediatR.IMediator") ? "implements MediatR's IMediator" : "named *Mediator", null, ifs.Contains("T:MediatR.IMediator") ? "high" : "medium");
        foreach (var h in new[] { "T:MediatR.IRequestHandler`2", "T:MediatR.IRequestHandler`1", "T:MediatR.INotificationHandler`1" })
            if (ifs.Contains(h)) c.Report(t, "Mediator", Behavioral, "Colleague (handler)", $"implements {Short(h)}; called through the mediator", new[] { h });
        if (ifs.Contains("T:MediatR.IPipelineBehavior`2")) c.Report(t, "Chain of Responsibility", Behavioral, "Handler", "MediatR pipeline behavior (wraps the next handler)", null);
    }

    private static void NullObject(Ctx c, TypeDto t)
    {
        if (!c.IsConcrete(t) || !Regex.IsMatch(Short(t.Id), "^(Null|NoOp|Noop|Empty)[A-Z]")) return;
        var a = c.Supertypes(t).FirstOrDefault(c.IsAbstraction);
        if (a is null) return;
        c.Report(t, "Null Object", Behavioral, "NullObject", $"do-nothing implementation of {Name(c, a)}", new[] { a }, "medium");
    }

    // ------------------------------------------------------------------------------------------------ .NET / Microsoft

    private static void DotNetPatterns(Ctx c, TypeDto t)
    {
        var ifs = c.AllInterfaces(t);
        var supers = c.Supertypes(t);
        // Dispose pattern
        if (ifs.Contains("T:System.IDisposable") && t.Members.Any(m => m.Kind == "method" && m.Name == "Dispose" && m.Sig.Contains("(bool") && (m.Mods?.Contains("virtual") ?? false)))
            c.Report(t, "Dispose pattern", DotNet, "Disposable", "implements IDisposable with protected virtual Dispose(bool disposing)");
        // Options pattern
        foreach (var (iface, role) in new[] { ("T:Microsoft.Extensions.Options.IConfigureOptions`1", "Options configurator"), ("T:Microsoft.Extensions.Options.IPostConfigureOptions`1", "Options post-configurator"), ("T:Microsoft.Extensions.Options.IValidateOptions`1", "Options validator") })
            if (ifs.Contains(iface)) c.Report(t, "Options pattern", DotNet, role, $"implements {Short(iface)}<T>", new[] { iface });
        if (t.Kind == "class" && Short(t.Id).EndsWith("Options") && !(t.Mods?.Contains("static") ?? false))
        {
            var settable = t.Members.Count(m => m.Kind == "property" && m.Sig.Contains("set;"));
            var methods = t.Members.Count(m => m.Kind == "method" && !(m.Mods?.Contains("override") ?? false));
            if (settable >= 1 && methods <= settable)
                c.Report(t, "Options pattern", DotNet, "Options", $"settings class: {settable} settable properties, bound through IOptions<{t.Name}>", null, "medium");
        }
        // service registration / builder extension classes
        if (t.Mods?.Contains("static") ?? false)
        {
            var targets = t.Members.Where(m => m.ExtensionOf is not null).GroupBy(m => m.ExtensionOf!).ToList();
            foreach (var g in targets)
            {
                var target = Short(g.Key);
                if (g.Key == "T:Microsoft.Extensions.DependencyInjection.IServiceCollection")
                    c.Report(t, "Service registration", DotNet, "Registration extensions", $"{g.Count()} IServiceCollection extension method(s) ({string.Join(", ", g.Select(m => m.Name).Distinct().Take(4))}) register services in DI", new[] { g.Key });
                else if (target.EndsWith("Builder") && g.Count(m => m.TypeText == target || (m.TypeText?.StartsWith(target + "<") ?? false)) >= 1)
                    c.Report(t, "Builder", Creational, "Builder extensions", $"fluent extension methods on {target} ({string.Join(", ", g.Select(m => m.Name).Distinct().Take(4))})", new[] { g.Key });
            }
        }
        // hosted services
        if (ifs.Contains("T:Microsoft.Extensions.Hosting.IHostedService") && c.IsConcrete(t))
            c.Report(t, "Hosted service", DotNet, supers.Contains("T:Microsoft.Extensions.Hosting.BackgroundService") ? "BackgroundService" : "IHostedService", "long-running service started and stopped by the generic host");
        // Provider
        if (c.IsConcrete(t))
        {
            var prov = ifs.FirstOrDefault(i => Short(i).EndsWith("Provider") && Regex.IsMatch(Short(i), "^I[A-Z]"));
            if (prov is not null) c.Report(t, "Provider", DotNet, "Provider", $"implements {Short(prov)}", new[] { prov }, "medium");
        }
        // Repository / Unit of Work (Fowler, DDD)
        var shortName = Short(t.Id);
        if (shortName.EndsWith("Repository") || ifs.Any(i => Regex.IsMatch(Short(i), "^I\\w*Repository$")))
        {
            var ops = t.Members.Where(m => m.Kind == "method" && Regex.IsMatch(m.Name, "^(Get|Find|Add|Remove|Delete|Update|Save|List|Query)")).Select(m => m.Name).Distinct().ToList();
            if (ops.Count >= 2) c.Report(t, "Repository", DotNet, t.Kind == "interface" ? "Repository contract" : "Repository", $"collection-like data access ({string.Join(", ", ops.Take(5))})", null, "medium");
        }
        if (shortName.EndsWith("UnitOfWork") && t.Members.Any(m => m.Kind == "method" && Regex.IsMatch(m.Name, "^(SaveChanges|Commit|Complete)")))
            c.Report(t, "Unit of Work", DotNet, "UnitOfWork", "groups changes and commits them together", null, "medium");
        // Object pool
        if (supers.Contains("T:Microsoft.Extensions.ObjectPool.ObjectPool`1") || supers.Contains("T:Microsoft.Extensions.ObjectPool.IPooledObjectPolicy`1"))
            c.Report(t, "Object Pool", DotNet, supers.Contains("T:Microsoft.Extensions.ObjectPool.ObjectPool`1") ? "Pool" : "Pooling policy", "Microsoft.Extensions.ObjectPool");
    }
}
