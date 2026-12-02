namespace Sim.Common;

/// <summary>A Brewhaha-style build number such as 3.14.0, compared part by part as integers.</summary>
public readonly record struct BuildVersion(int Major, int Minor, int Patch) : IComparable<BuildVersion>
{
    public static BuildVersion Parse(string s)
    {
        if (!TryParse(s, out var v)) throw new FormatException($"'{s}' is not a build number like 3.14.0");
        return v;
    }

    public static bool TryParse(string? s, out BuildVersion version)
    {
        version = default;
        var parts = s?.Trim().Split('.');
        if (parts is not { Length: 3 }) return false;
        if (!int.TryParse(parts[0], out var a) || !int.TryParse(parts[1], out var b) || !int.TryParse(parts[2], out var c)) return false;
        version = new BuildVersion(a, b, c);
        return true;
    }

    public int CompareTo(BuildVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(BuildVersion a, BuildVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(BuildVersion a, BuildVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(BuildVersion a, BuildVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(BuildVersion a, BuildVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
