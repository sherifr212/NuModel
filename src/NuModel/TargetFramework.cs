namespace NuModel;

/// <summary>Simplified target-framework moniker handling, sufficient for choosing lib folders and dependency groups.</summary>
public sealed record Tfm(string Family, Version Version, string Platform, string Raw)
{
    // Families: "net" (.NET 5+), "netcoreapp", "netstandard", "netfx", "any", "unknown"

    public static Tfm Parse(string? raw)
    {
        raw = (raw ?? "").Trim();
        if (raw.Length == 0 || raw.Equals("any", StringComparison.OrdinalIgnoreCase))
            return new Tfm("any", new Version(0, 0), "", raw);

        var s = raw.ToLowerInvariant();
        var platform = "";
        var dash = s.IndexOf('-');
        if (dash > 0) { platform = s[(dash + 1)..]; s = s[..dash]; }

        // Long forms used in nuspec dependency groups
        if (s.StartsWith(".netstandard")) return new Tfm("netstandard", V(s[".netstandard".Length..]), platform, raw);
        if (s.StartsWith(".netcoreapp"))
        {
            var v = V(s[".netcoreapp".Length..]);
            return new Tfm(v.Major >= 5 ? "net" : "netcoreapp", v, platform, raw);
        }
        if (s.StartsWith(".netframework")) return new Tfm("netfx", V(s[".netframework".Length..]), platform, raw);

        if (s.StartsWith("netstandard")) return new Tfm("netstandard", V(s["netstandard".Length..]), platform, raw);
        if (s.StartsWith("netcoreapp")) return new Tfm("netcoreapp", V(s["netcoreapp".Length..]), platform, raw);
        if (s.StartsWith("net"))
        {
            var rest = s[3..];
            if (rest.Contains('.'))
            {
                var v = V(rest);
                return new Tfm(v.Major >= 5 ? "net" : "netfx", v, platform, raw);
            }
            // net462, net48 → .NET Framework
            if (rest.Length > 0 && rest.All(char.IsDigit))
            {
                var digits = rest.Select(c => c - '0').ToArray();
                var v = new Version(digits[0], digits.Length > 1 ? digits[1] : 0, digits.Length > 2 ? digits[2] : 0);
                return new Tfm("netfx", v, platform, raw);
            }
        }
        return new Tfm("unknown", new Version(0, 0), platform, raw);
    }

    private static Version V(string s)
    {
        s = s.Trim().TrimStart('v');
        if (s.Length == 0) return new Version(0, 0);
        if (!s.Contains('.') && s.All(char.IsDigit))
        {
            var d = s.Select(c => c - '0').ToArray();
            return new Version(d[0], d.Length > 1 ? d[1] : 0);
        }
        return Version.TryParse(s, out var v) ? v : new Version(0, 0);
    }

    /// <summary>
    /// Returns a compatibility score of <paramref name="candidate"/> for this (target) framework.
    /// Higher is better, negative means incompatible.
    /// </summary>
    public int Score(Tfm candidate)
    {
        if (candidate.Family == "any") return 1;
        static string PName(string p) => new(p.TakeWhile(char.IsLetter).ToArray());
        if (candidate.Platform.Length > 0 && PName(candidate.Platform) != PName(Platform))
            return -1;

        static int Ver(Version v) => v.Major * 100 + v.Minor * 10 + Math.Max(0, v.Build);

        switch (Family)
        {
            case "net":
                if (candidate.Family == "net" && candidate.Version <= Version) return 30000 + Ver(candidate.Version);
                if (candidate.Family == "netcoreapp") return 20000 + Ver(candidate.Version);
                if (candidate.Family == "netstandard" && candidate.Version <= new Version(2, 1)) return 10000 + Ver(candidate.Version);
                return -1;
            case "netcoreapp":
                if (candidate.Family == "netcoreapp" && candidate.Version <= Version) return 20000 + Ver(candidate.Version);
                var maxStd = Version >= new Version(3, 0) ? new Version(2, 1) : new Version(2, 0);
                if (candidate.Family == "netstandard" && candidate.Version <= maxStd) return 10000 + Ver(candidate.Version);
                return -1;
            case "netstandard":
                if (candidate.Family == "netstandard" && candidate.Version <= Version) return 10000 + Ver(candidate.Version);
                return -1;
            case "netfx":
                if (candidate.Family == "netfx" && candidate.Version <= Version) return 20000 + Ver(candidate.Version);
                if (candidate.Family == "netstandard" && candidate.Version <= new Version(2, 0) && Version >= new Version(4, 6, 1))
                    return 10000 + Ver(candidate.Version);
                return -1;
            default:
                return candidate.Family == Family ? 1000 : -1;
        }
    }

    /// <summary>Picks the best item for this target; falls back to the "most modern" item when nothing is strictly compatible.</summary>
    public bool TryPickBest<T>(IEnumerable<T> items, Func<T, Tfm> tfmOf, out T best, out bool exact)
    {
        var list = items.ToList();
        best = default!; exact = false;
        if (list.Count == 0) return false;
        var compatible = list.Select(i => (i, s: Score(tfmOf(i)))).Where(x => x.s >= 0).OrderByDescending(x => x.s).ToList();
        if (compatible.Count > 0) { best = compatible[0].i; exact = true; return true; }
        static int Rank(Tfm t) => t.Family switch { "net" => 4, "netstandard" => 3, "netcoreapp" => 2, "netfx" => 1, _ => 0 };
        best = list.OrderByDescending(i => Rank(tfmOf(i))).ThenByDescending(i => tfmOf(i).Version)
                   .ThenBy(i => tfmOf(i).Platform.Length).First();
        return true;
    }

    public override string ToString() => Raw;
}