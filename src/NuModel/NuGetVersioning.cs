namespace NuModel;

/// <summary>Minimal SemVer 2.0 / NuGet version implementation (no external dependencies).</summary>
public sealed class NuVersion : IComparable<NuVersion>, IEquatable<NuVersion>
{
    public int[] Parts { get; }           // major, minor, patch, revision
    public string[] Pre { get; }          // prerelease labels
    public string Original { get; }

    private NuVersion(int[] parts, string[] pre, string original)
    {
        Parts = parts; Pre = pre; Original = original;
    }

    public bool IsPrerelease => Pre.Length > 0;

    public static bool TryParse(string? s, out NuVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        var plus = s.IndexOf('+');
        var core = plus >= 0 ? s[..plus] : s;
        var dash = core.IndexOf('-');
        var nums = dash >= 0 ? core[..dash] : core;
        var pre = dash >= 0 ? core[(dash + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
        var segs = nums.Split('.');
        if (segs.Length is < 1 or > 4) return false;
        var parts = new int[4];
        for (int i = 0; i < segs.Length; i++)
            if (!int.TryParse(segs[i], out parts[i]) || parts[i] < 0) return false;
        version = new NuVersion(parts, pre, s);
        return true;
    }

    public static NuVersion Parse(string s) =>
        TryParse(s, out var v) ? v : throw new FormatException($"Invalid version '{s}'");

    /// <summary>Normalized string (as used in NuGet folder names): trailing .0 revision dropped.</summary>
    public string Normalized
    {
        get
        {
            var core = Parts[3] != 0 ? $"{Parts[0]}.{Parts[1]}.{Parts[2]}.{Parts[3]}" : $"{Parts[0]}.{Parts[1]}.{Parts[2]}";
            return Pre.Length > 0 ? core + "-" + string.Join('.', Pre) : core;
        }
    }

    public int CompareTo(NuVersion? other)
    {
        if (other is null) return 1;
        for (int i = 0; i < 4; i++)
        {
            var c = Parts[i].CompareTo(other.Parts[i]);
            if (c != 0) return c;
        }
        if (Pre.Length == 0 && other.Pre.Length == 0) return 0;
        if (Pre.Length == 0) return 1;
        if (other.Pre.Length == 0) return -1;
        for (int i = 0; i < Math.Min(Pre.Length, other.Pre.Length); i++)
        {
            var a = Pre[i]; var b = other.Pre[i];
            var an = int.TryParse(a, out var ai); var bn = int.TryParse(b, out var bi);
            int c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return Pre.Length.CompareTo(other.Pre.Length);
    }

    public bool Equals(NuVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is NuVersion v && Equals(v);
    public override int GetHashCode() => Normalized.ToLowerInvariant().GetHashCode();
    public override string ToString() => Normalized;
}

/// <summary>NuGet version range: "1.0" (>= 1.0), "[1.0]", "[1.0,2.0)", "(,2.0]", "*" etc.</summary>
public sealed class NuVersionRange
{
    public NuVersion? Min { get; init; }
    public bool MinInclusive { get; init; } = true;
    public NuVersion? Max { get; init; }
    public bool MaxInclusive { get; init; }
    public string Original { get; init; } = "";
    public bool Floating { get; init; }

    public static NuVersionRange Parse(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0 || s == "*") return new NuVersionRange { Original = s, Floating = true };
        if (s.EndsWith("*"))
        {
            // floating like 1.2.* -> treat as >= 1.2.0, prefer highest
            var baseText = s.TrimEnd('*').TrimEnd('.', '-');
            NuVersion.TryParse(baseText.Length == 0 ? "0.0.0" : baseText, out var fmin);
            return new NuVersionRange { Min = fmin, Original = s, Floating = true };
        }
        if (s[0] != '[' && s[0] != '(')
            return new NuVersionRange { Min = NuVersion.Parse(s), MinInclusive = true, Original = s };

        var minInc = s[0] == '[';
        var maxInc = s[^1] == ']';
        var inner = s[1..^1];
        var comma = inner.IndexOf(',');
        if (comma < 0)
        {
            var exact = NuVersion.Parse(inner);
            return new NuVersionRange { Min = exact, Max = exact, MinInclusive = true, MaxInclusive = true, Original = s };
        }
        var a = inner[..comma].Trim();
        var b = inner[(comma + 1)..].Trim();
        return new NuVersionRange
        {
            Min = a.Length > 0 ? NuVersion.Parse(a) : null,
            MinInclusive = minInc,
            Max = b.Length > 0 ? NuVersion.Parse(b) : null,
            MaxInclusive = maxInc,
            Original = s
        };
    }

    public bool Satisfies(NuVersion v)
    {
        if (Min is not null)
        {
            var c = v.CompareTo(Min);
            if (c < 0 || (c == 0 && !MinInclusive)) return false;
        }
        if (Max is not null)
        {
            var c = v.CompareTo(Max);
            if (c > 0 || (c == 0 && !MaxInclusive)) return false;
        }
        return true;
    }

    /// <summary>NuGet's rule: lowest applicable version (or highest when floating).</summary>
    public NuVersion? Pick(IEnumerable<NuVersion> available, bool allowPrerelease)
    {
        var ok = available.Where(Satisfies)
            .Where(v => allowPrerelease || !v.IsPrerelease || (Min is not null && Min.IsPrerelease))
            .OrderBy(v => v).ToList();
        if (ok.Count == 0) return null;
        return Floating ? ok[^1] : ok[0];
    }

    public override string ToString() => Original;
}
