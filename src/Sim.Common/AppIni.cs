namespace Sim.Common;

/// <summary>
/// The fake brewhaha.ini: KEY=VALUE lines. Section headers ([...]) and comments (; or #) are ignored, keys are
/// case-insensitive. Known keys: SERVER, DATABASE (the system database), PORT, and for this simulation
/// USERID and PASSWORD (SQL login; omitted means integrated security).
/// </summary>
public sealed class AppIni
{
    public const string FileName = "brewhaha.ini";

    private readonly Dictionary<string, string> _values;

    public AppIni(IDictionary<string, string>? values = null) =>
        _values = new Dictionary<string, string>(values ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var v) ? v : null;
        set { if (value is null) _values.Remove(key); else _values[key] = value; }
    }

    public string Server => Required("SERVER");
    public string Database => Required("DATABASE");
    public int WebServicePort => int.Parse(Required("PORT"));

    private string Required(string key) =>
        this[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{FileName} has no {key}");

    public static AppIni Parse(string text)
    {
        var ini = new AppIni();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#' or '[') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            ini[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return ini;
    }

    public static AppIni Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>The working directory first, then beside the executable, as the real app does.</summary>
    public static string? Locate(string workingDirectory, string exeDirectory)
    {
        foreach (var dir in new[] { workingDirectory, exeDirectory })
        {
            var p = Path.Combine(dir, FileName);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public string Render()
    {
        var lines = new List<string> { "[Brewhaha]" };
        foreach (var key in new[] { "SERVER", "DATABASE", "PORT", "USERID", "PASSWORD", "CERTFILE", "CERTPASSWORD", "PRINTDIR" })
            if (this[key] is { } v) lines.Add($"{key}={v}");
        foreach (var (k, v) in _values.Where(kv => kv.Key.ToUpperInvariant() is not ("SERVER" or "DATABASE" or "PORT" or "USERID" or "PASSWORD" or "CERTFILE" or "CERTPASSWORD" or "PRINTDIR")))
            lines.Add($"{k}={v}");
        return string.Join("\r\n", lines) + "\r\n";
    }

    public void Save(string path) => File.WriteAllText(path, Render());

    /// <summary>Connection string for the ini's server and the given database.</summary>
    public string ConnectionString(string? database = null)
    {
        var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
        {
            DataSource = Server,
            InitialCatalog = database ?? Database,
            TrustServerCertificate = true,
            Encrypt = false,
            ConnectTimeout = 15,
            ApplicationName = "Brewhaha",
        };
        if (this["USERID"] is { Length: > 0 } user)
        {
            b.UserID = user;
            b.Password = this["PASSWORD"] ?? "";
        }
        else b.IntegratedSecurity = true;
        return b.ConnectionString;
    }
}
