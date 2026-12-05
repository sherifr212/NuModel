using Microsoft.CodeAnalysis;

using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace NuModel;

/// <summary>
/// Finds every type from referenced assemblies that a project's source code uses: in declarations (base types, member
/// signatures, attributes) and in method bodies, including the implicit uses the compiler resolves (extension methods,
/// var-inferred types, user-defined conversions, foreach/await patterns, collection initializers, constructor
/// initializers). Types are returned as documentation ids of their definitions ("T:Ns.Type`1").
/// </summary>
public static class UsageCollector
{
    public static HashSet<string> Collect(Compilation comp, CancellationToken ct = default)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var source = comp.Assembly;
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        void AddType(ITypeSymbol? t)
        {
            switch (t)
            {
                case null: return;
                case IArrayTypeSymbol a: AddType(a.ElementType); return;
                case IPointerTypeSymbol p: AddType(p.PointedAtType); return;
                case IFunctionPointerTypeSymbol f:
                    AddType(f.Signature.ReturnType);
                    foreach (var prm in f.Signature.Parameters) AddType(prm.Type);
                    return;
                case INamedTypeSymbol n:
                    if (!seen.Add(n)) return;
                    foreach (var ta in n.TypeArguments) AddType(ta);
                    var def = n.OriginalDefinition;
                    if (!SymbolEqualityComparer.Default.Equals(def.ContainingAssembly, source) && def.ContainingAssembly is not null)
                    {
                        for (var c = def; c is not null; c = c.ContainingType)
                            if (c.GetDocumentationCommentId() is { } id) used.Add(id);
                    }
                    if (n.IsTupleType) foreach (var e in n.TupleElements) AddType(e.Type);
                    return;
            }
        }

        void AddSymbol(ISymbol? s)
        {
            switch (s)
            {
                case null: return;
                case ITypeSymbol t: AddType(t); return;
                case IAliasSymbol a: AddSymbol(a.Target); return;
                case IMethodSymbol m:
                    if (!seen.Add(m)) return;
                    AddType((m.ReducedFrom ?? m).ContainingType); // extension methods live in their static class
                    foreach (var ta in m.TypeArguments) AddType(ta);
                    AddType(m.ReturnType);
                    foreach (var p in m.Parameters) AddType(p.Type);
                    return;
                case IPropertySymbol p: AddType(p.ContainingType); AddType(p.Type); return;
                case IFieldSymbol f: AddType(f.ContainingType); AddType(f.Type); return;
                case IEventSymbol e: AddType(e.ContainingType); AddType(e.Type); return;
                case ILocalSymbol l: AddType(l.Type); return;
                case IParameterSymbol p: AddType(p.Type); return;
                default: AddType(s.ContainingType); return;
            }
        }

        void AddInfo(SymbolInfo si)
        {
            AddSymbol(si.Symbol);
            foreach (var c in si.CandidateSymbols) AddSymbol(c);
        }

        // declarations (covers metadata the compiler synthesizes too, e.g. record members, primary constructors)
        foreach (var t in AllTypes(comp.Assembly.GlobalNamespace))
        {
            ct.ThrowIfCancellationRequested();
            AddType(t.BaseType);
            foreach (var i in t.Interfaces) AddType(i);
            foreach (var a in t.GetAttributes()) AddType(a.AttributeClass);
            foreach (var tp in t.TypeParameters) foreach (var c in tp.ConstraintTypes) AddType(c);
            foreach (var m in t.GetMembers())
            {
                foreach (var a in m.GetAttributes()) AddType(a.AttributeClass);
                switch (m)
                {
                    case IMethodSymbol ms:
                        AddType(ms.ReturnType);
                        foreach (var p in ms.Parameters) AddType(p.Type);
                        foreach (var tp in ms.TypeParameters) foreach (var c in tp.ConstraintTypes) AddType(c);
                        foreach (var ei in ms.ExplicitInterfaceImplementations) AddSymbol(ei);
                        break;
                    case IPropertySymbol ps: AddType(ps.Type); foreach (var p in ps.Parameters) AddType(p.Type); break;
                    case IFieldSymbol fs: AddType(fs.Type); break;
                    case IEventSymbol es: AddType(es.Type); break;
                }
            }
        }

        // bodies and everything else written in the source
        foreach (var tree in comp.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            var model = comp.GetSemanticModel(tree, ignoreAccessibility: true);
            foreach (var node in tree.GetRoot(ct).DescendantNodes())
            {
                switch (node)
                {
                    case CS.ExpressionSyntax e:
                        AddInfo(model.GetSymbolInfo(e, ct));
                        var ti = model.GetTypeInfo(e, ct);
                        AddType(ti.Type); AddType(ti.ConvertedType);
                        var conv = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(model, e, ct);
                        AddSymbol(conv.MethodSymbol);
                        if (e is CS.AwaitExpressionSyntax aw)
                        {
                            var ai = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetAwaitExpressionInfo(model, aw);
                            AddSymbol(ai.GetAwaiterMethod); AddSymbol(ai.GetResultMethod); AddSymbol(ai.IsCompletedProperty);
                        }
                        if (e.Parent is CS.InitializerExpressionSyntax { RawKind: (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.CollectionInitializerExpression })
                            AddInfo(Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetCollectionInitializerSymbolInfo(model, e, ct));
                        break;
                    case CS.CommonForEachStatementSyntax fe:
                        var fi = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetForEachStatementInfo(model, fe);
                        AddSymbol(fi.GetEnumeratorMethod); AddSymbol(fi.MoveNextMethod); AddSymbol(fi.CurrentProperty); AddType(fi.ElementType);
                        break;
                    case CS.AttributeSyntax or CS.ConstructorInitializerSyntax or CS.PrimaryConstructorBaseTypeSyntax:
                        AddInfo(model.GetSymbolInfo(node, ct));
                        break;
                    case CS.VariableDeclaratorSyntax or CS.SingleVariableDesignationSyntax:
                        AddSymbol(model.GetDeclaredSymbol(node, ct));
                        break;
                    case VB.ExpressionSyntax ve:
                        AddInfo(model.GetSymbolInfo(ve, ct));
                        var vti = model.GetTypeInfo(ve, ct);
                        AddType(vti.Type); AddType(vti.ConvertedType);
                        break;
                    case VB.AttributeSyntax:
                        AddInfo(model.GetSymbolInfo(node, ct));
                        break;
                }
            }
        }
        return used;
    }

    internal static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
            foreach (var x in WithNested(t)) yield return x;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var x in AllTypes(child)) yield return x;
    }

    private static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol t)
    {
        yield return t;
        foreach (var n in t.GetTypeMembers())
            foreach (var x in WithNested(n)) yield return x;
    }
}