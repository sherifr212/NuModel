using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NuModel;

/// <summary>
/// Reads compiler-generated XML documentation files and converts each member's docs into a small,
/// safe HTML subset (p, code, pre, a[data-cref|href], ul/ol/li, b, i, table) for the viewer.
/// </summary>
public static class XmlDocs
{

    private static readonly Regex Ws = new("\\s+", RegexOptions.Compiled);

    public static string Html(XElement e)
    {
        var sb = new StringBuilder();
        Render(e.Nodes(), sb);
        return Tidy(sb.ToString());
    }
    public static Dictionary<string, DocDto> Load(string path)
    {
        var result = new Dictionary<string, DocDto>(StringComparer.Ordinal);
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(path, settings);
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch { return result; }

        var members = doc.Root?.Element("members");
        if (members is null) return result;
        foreach (var m in members.Elements("member"))
        {
            var name = m.Attribute("name")?.Value;
            if (string.IsNullOrEmpty(name)) continue;
            result[name] = Parse(m);
        }
        return result;
    }

    public static DocDto Parse(XElement m)
    {
        var d = new DocDto();
        foreach (var e in m.Elements())
        {
            switch (e.Name.LocalName)
            {
                case "summary": d.Summary = Append(d.Summary, Html(e)); break;
                case "remarks": d.Remarks = Append(d.Remarks, Html(e)); break;
                case "returns": d.Returns = Html(e); break;
                case "value": d.Value = Html(e); break;
                case "example": d.Example = Append(d.Example, Html(e)); break;
                case "param":
                    (d.Params ??= new())[e.Attribute("name")?.Value ?? "?"] = Html(e);
                    break;
                case "typeparam":
                    (d.TypeParams ??= new())[e.Attribute("name")?.Value ?? "?"] = Html(e);
                    break;
                case "exception":
                    (d.Exceptions ??= new()).Add(new CrefText { Cref = e.Attribute("cref")?.Value, Text = Html(e) });
                    break;
                case "seealso":
                    {
                        var cref = e.Attribute("cref")?.Value;
                        var href = e.Attribute("href")?.Value;
                        var text = Html(e);
                        if (cref is not null) (d.SeeAlso ??= new()).Add(new CrefText { Cref = cref, Text = text.Length > 0 ? text : Enc(ShortName(cref)) });
                        else if (href is not null && IsSafeUrl(href))
                            (d.SeeAlso ??= new()).Add(new CrefText { Text = $"<a href=\"{Enc(href)}\">{(text.Length > 0 ? text : Enc(href))}</a>" });
                        break;
                    }
                case "inheritdoc":
                    d.Inherit = true;
                    d.InheritCref = e.Attribute("cref")?.Value;
                    break;
                case "include" or "filterpriority" or "exclude": break;
                default:
                    {
                        // permission, threadsafety, note, completionlist and custom tags: keep them, under a readable name
                        var label = char.ToUpperInvariant(e.Name.LocalName[0]) + e.Name.LocalName[1..];
                        if (label == "Threadsafety") label = "Thread safety";
                        var text = Html(e);
                        var cref = e.Attribute("cref")?.Value;
                        if (cref is not null) text = $"<a data-cref=\"{Enc(cref)}\">{Enc(ShortName(cref))}</a>" + (text.Length > 0 ? " — " + text : "");
                        if (text.Length == 0 && e.HasAttributes) text = Enc(string.Join(", ", e.Attributes().Select(a => $"{a.Name.LocalName}={a.Value}")));
                        if (text.Length > 0) { d.Extra ??= new(); d.Extra[label] = d.Extra.TryGetValue(label, out var prev) ? prev + "<br>" + text : text; }
                        break;
                    }
            }
        }
        // <member><inheritdoc/></member> alone, or summary missing with inheritdoc present
        return d;
    }

    public static string ShortName(string cref)
    {
        var s = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var paren = s.IndexOf('(');
        var core = paren >= 0 ? s[..paren] : s;
        // member: keep "Type.Member"; type: keep last segment
        var parts = core.Split('.');
        string pick;
        if (cref.StartsWith("T:") || parts.Length < 2) pick = parts[^1];
        else pick = parts[^2] + "." + parts[^1];
        pick = Regex.Replace(pick, "``?\\d+", "");
        pick = pick.Replace("#ctor", "ctor");
        if (paren >= 0 && !cref.StartsWith("P:")) pick += "()";
        return pick;
    }

    private static string? Append(string? a, string b) => string.IsNullOrEmpty(a) ? (b.Length == 0 ? null : b) : a + b;

    private static string Dedent(string code)
    {
        var lines = code.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0])) lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        var indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join('\n', lines.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart()));
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private static bool IsSafeUrl(string u) =>
        u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static void Render(IEnumerable<XNode> nodes, StringBuilder sb)
    {
        foreach (var n in nodes)
        {
            switch (n)
            {
                case XText t:
                    sb.Append(Enc(t.Value));
                    break;
                case XElement el:
                    RenderElement(el, sb);
                    break;
            }
        }
    }

    private static void RenderElement(XElement el, StringBuilder sb)
    {
        switch (el.Name.LocalName)
        {
            case "see":
            case "seealso":
                {
                    var cref = el.Attribute("cref")?.Value;
                    var href = el.Attribute("href")?.Value;
                    var lang = el.Attribute("langword")?.Value;
                    var inner = new StringBuilder();
                    Render(el.Nodes(), inner);
                    var text = inner.ToString().Trim();
                    if (lang is not null) sb.Append("<code>").Append(Enc(lang)).Append("</code>");
                    else if (cref is not null)
                        sb.Append("<a data-cref=\"").Append(Enc(cref)).Append("\">")
                          .Append(text.Length > 0 ? text : Enc(ShortName(cref))).Append("</a>");
                    else if (href is not null && IsSafeUrl(href))
                        sb.Append("<a href=\"").Append(Enc(href)).Append("\">").Append(text.Length > 0 ? text : Enc(href)).Append("</a>");
                    else sb.Append(text);
                    break;
                }
            case "paramref":
            case "typeparamref":
                sb.Append("<code class=\"pref\">").Append(Enc(el.Attribute("name")?.Value ?? "")).Append("</code>");
                break;
            case "c":
                sb.Append("<code>"); Render(el.Nodes(), sb); sb.Append("</code>");
                break;
            case "code":
                sb.Append("<pre>").Append(Enc(Dedent(el.Value))).Append("</pre>");
                break;
            case "para":
                sb.Append("<p>"); Render(el.Nodes(), sb); sb.Append("</p>");
                break;
            case "br":
                sb.Append("<br>");
                break;
            case "b":
            case "strong":
                sb.Append("<b>"); Render(el.Nodes(), sb); sb.Append("</b>");
                break;
            case "i":
            case "em":
                sb.Append("<i>"); Render(el.Nodes(), sb); sb.Append("</i>");
                break;
            case "list":
                {
                    var type = el.Attribute("type")?.Value ?? "bullet";
                    if (type == "table")
                    {
                        sb.Append("<table>");
                        foreach (var row in el.Elements().Where(x => x.Name.LocalName is "listheader" or "item"))
                        {
                            var cell = row.Name.LocalName == "listheader" ? "th" : "td";
                            sb.Append("<tr>");
                            foreach (var c in row.Elements())
                            {
                                sb.Append('<').Append(cell).Append('>'); Render(c.Nodes(), sb); sb.Append("</").Append(cell).Append('>');
                            }
                            sb.Append("</tr>");
                        }
                        sb.Append("</table>");
                    }
                    else
                    {
                        var tag = type == "number" ? "ol" : "ul";
                        sb.Append('<').Append(tag).Append('>');
                        foreach (var item in el.Elements().Where(x => x.Name.LocalName == "item"))
                        {
                            sb.Append("<li>");
                            var term = item.Element("term");
                            var desc = item.Element("description");
                            if (term is not null) { sb.Append("<b>"); Render(term.Nodes(), sb); sb.Append("</b>"); if (desc is not null) sb.Append(" — "); }
                            if (desc is not null) Render(desc.Nodes(), sb);
                            if (term is null && desc is null) Render(item.Nodes(), sb);
                            sb.Append("</li>");
                        }
                        sb.Append("</").Append(tag).Append('>');
                    }
                    break;
                }
            default:
                Render(el.Nodes(), sb);
                break;
        }
    }

    private static string Tidy(string s)
    {
        s = s.Trim();
        // collapse runs of spaces created by indentation, but leave <pre> untouched
        var parts = Regex.Split(s, "(<pre>.*?</pre>)", RegexOptions.Singleline);
        for (int i = 0; i < parts.Length; i++)
            if (!parts[i].StartsWith("<pre>")) parts[i] = Ws.Replace(parts[i], " ");
        return string.Concat(parts).Trim();
    }
}