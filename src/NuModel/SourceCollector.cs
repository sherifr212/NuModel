using System.Text;
using Microsoft.CodeAnalysis;
using CS = Microsoft.CodeAnalysis.CSharp;
using CSS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic;
using VBS = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace NuModel;

/// <summary>
/// Reads, for every type and member declared in a project's source, where it is declared (file and line), the
/// ordinary comments written right above it (or at the end of its line) and the modifiers that only the source knows
/// (async, partial). XML documentation comments are not taken here: they come through the emitted documentation file.
/// </summary>
public static class SourceCollector
{
    public static void Collect(Compilation comp, string root, Dictionary<string, SourceInfo> into)
    {
        foreach (var t in UsageCollector.AllTypes(comp.Assembly.GlobalNamespace))
        {
            Add(t, root, into);
            foreach (var m in t.GetMembers())
            {
                if (m.IsImplicitlyDeclared || m is INamedTypeSymbol) continue;
                if (m is IMethodSymbol { AssociatedSymbol: not null }) continue; // accessors
                Add(m, root, into);
            }
        }
    }

    private static void Add(ISymbol s, string root, Dictionary<string, SourceInfo> into)
    {
        var id = s.GetDocumentationCommentId();
        if (id is null || into.ContainsKey(id)) return;
        var info = new SourceInfo();
        foreach (var loc in s.Locations.Where(l => l.IsInSource))
        {
            var span = loc.GetLineSpan();
            var path = span.Path;
            string shown;
            if (string.IsNullOrEmpty(path)) continue;
            if (Path.IsPathRooted(path) && File.Exists(path))
                shown = Path.GetRelativePath(root, path).Replace('\\', '/');
            else shown = "(generated) " + Path.GetFileName(path);
            info.Locations.Add($"{shown}:{span.StartLinePosition.Line + 1}");
        }
        var comments = new List<string>();
        foreach (var r in s.DeclaringSyntaxReferences)
        {
            var node = r.GetSyntax();
            if (node is CSS.VariableDeclaratorSyntax) node = node.FirstAncestorOrSelf<CSS.MemberDeclarationSyntax>() ?? node;
            else if (node is VBS.ModifiedIdentifierSyntax) node = node.FirstAncestorOrSelf<VBS.DeclarationStatementSyntax>() ?? node;
            var c = Leading(node.GetLeadingTrivia()) ?? Trailing(node);
            if (c is not null && !comments.Contains(c)) comments.Add(c);
            if (node is CSS.MemberDeclarationSyntax md && md.Modifiers.Any(CS.SyntaxKind.PartialKeyword)) (info.Mods ??= new()).Add("partial");
        }
        if (comments.Count > 0) info.Comment = string.Join("\n\n", comments);
        if (s is IMethodSymbol { IsAsync: true }) (info.Mods ??= new()).Add("async");
        if (info.Mods is not null) info.Mods = info.Mods.Distinct().ToList();
        if (info.Locations.Count > 0 || info.Comment is not null || info.Mods is not null) into[id] = info;
    }

    private static bool IsComment(SyntaxTrivia t) =>
        t.IsKind(CS.SyntaxKind.SingleLineCommentTrivia) || t.IsKind(CS.SyntaxKind.MultiLineCommentTrivia) || t.IsKind(VB.SyntaxKind.CommentTrivia);

    private static bool IsNewLine(SyntaxTrivia t) => t.IsKind(CS.SyntaxKind.EndOfLineTrivia) || t.IsKind(VB.SyntaxKind.EndOfLineTrivia);

    /// <summary>The block of comments directly above a declaration (a blank line ends the block).</summary>
    private static string? Leading(SyntaxTriviaList trivia)
    {
        var lines = new List<string>();
        int newlines = 0;
        foreach (var t in trivia)
        {
            if (IsComment(t)) { if (newlines >= 2) lines.Clear(); lines.AddRange(Clean(t.ToString())); newlines = 0; }
            else if (IsNewLine(t)) newlines++;
            else if (t.HasStructure) { lines.Clear(); newlines = 0; } // doc comments, directives (#region) end a block
        }
        if (newlines >= 2) lines.Clear();
        return Join(lines);
    }

    /// <summary>A comment at the end of the declaration's line (e.g. after an enum value or a field).</summary>
    private static string? Trailing(SyntaxNode node)
    {
        var last = node.GetLastToken();
        var next = last.GetNextToken();
        var trivia = last.TrailingTrivia.AddRange(next.RawKind == (int)CS.SyntaxKind.CommaToken || next.RawKind == (int)CS.SyntaxKind.SemicolonToken ? next.TrailingTrivia : default);
        foreach (var t in trivia)
        {
            if (IsNewLine(t)) break;
            if (IsComment(t)) return Join(Clean(t.ToString()).ToList());
        }
        return null;
    }

    private static IEnumerable<string> Clean(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("/*")) s = s[2..];
        if (s.EndsWith("*/")) s = s[..^2];
        foreach (var line in s.Split('\n'))
        {
            var l = line.Trim().TrimEnd('\r');
            if (l.StartsWith("//")) l = l[2..];
            else if (l.StartsWith("'")) l = l[1..];
            else if (l.StartsWith("*")) l = l[1..];
            l = l.Trim();
            if (l.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase) || l.All(c => c is '-' or '=' or '*' or '/' or '#')) continue;
            yield return l;
        }
    }

    private static string? Join(List<string> lines)
    {
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        if (lines.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var l in lines) sb.Append(sb.Length > 0 ? "\n" : "").Append(l);
        var text = sb.ToString();
        return text.Length > 2000 ? text[..2000] + "…" : text;
    }
}
