namespace Orchestrator;

/// <summary>
/// Settings (section "Orchestrator"). Paths ending in ForSql are the same folder as the SQL Server process sees it;
/// on the VM they equal the plain path, in local tests SQL runs in a container with the folder mounted elsewhere.
/// </summary>
public sealed class OrchestratorOptions
{
    /// <summary>sysadmin connection to the environment host's SQL Server (restores, logins, snapshots).</summary>
    public string HostSqlConnectionString { get; set; } = "";

    /// <summary>Server name written into environments' brewhaha.ini (how Brewhaha reaches the host SQL).</summary>
    public string HostSqlServerForApps { get; set; } = "localhost";

    public string StateDatabase { get; set; } = "EnvOrch";

    /// <summary>Connection to sim-source's SQL Server. Used only by the golden job and the baseline path.</summary>
    public string SourceSqlConnectionString { get; set; } = "";

    /// <summary>The sim-files share: Builds\&lt;version&gt;\ and Test Systems\{Support,Implementation}\&lt;customer&gt;\.</summary>
    public string ShareRoot { get; set; } = "";

    /// <summary>Where sim-source's SQL writes backups (its local path) and the same folder as a share.</summary>
    public string SourceBackupDirForSql { get; set; } = "";
    public string SourceBackupShare { get; set; } = "";

    public string GoldenRoot { get; set; } = "";
    public string? GoldenRootForSql { get; set; }
    public string BuildCacheRoot { get; set; } = "";
    public string EnvironmentsRoot { get; set; } = "";
    public string StagingRoot { get; set; } = "";
    public string? StagingRootForSql { get; set; }

    /// <summary>Folder for restored data and log files, as SQL sees it.</summary>
    public string SqlDataDirForSql { get; set; } = "";

    /// <summary>
    /// Ready-to-attach golden files and the data folder attached environments live in. Both on one volume: on ReFS the
    /// "clone" method block-clones files between them instead of copying. Empty: attach and clone are off.
    /// </summary>
    public string AttachGoldenRoot { get; set; } = "";
    public string? AttachGoldenRootForSql { get; set; }
    public string AttachDataRoot { get; set; } = "";
    public string? AttachDataRootForSql { get; set; }
    public bool AttachEnabled => AttachGoldenRoot.Length > 0 && AttachDataRoot.Length > 0;
    public string AttachGoldenForSql => AttachGoldenRootForSql ?? AttachGoldenRoot;
    public string AttachDataForSql => AttachDataRootForSql ?? AttachDataRoot;

    /// <summary>
    /// S3 mode: golden files live in this bucket (golden/&lt;customer&gt;/&lt;build&gt;/) and are cached under CacheRoot,
    /// which must be on the same ReFS volume as AttachDataRoot for cloning. Empty: the share/golden-store mode.
    /// </summary>
    public string GoldenBucket { get; set; } = "";
    public string AwsRegion { get; set; } = "us-east-1";
    public string CacheRoot { get; set; } = "";
    /// <summary>Warm the cache for every customer when the service starts (the cache is wiped when the host stops).</summary>
    public bool PrefetchOnStart { get; set; }

    /// <summary>Certificate (PFX) the environments serve HTTPS with; empty means plain http.</summary>
    public string AppCertPath { get; set; } = "";
    public string AppCertPassword { get; set; } = "";
    public bool AppsUseHttps => AppCertPath.Length > 0;

    /// <summary>On Windows, give each environment its own capture printers (PDF and raw ZPL to files).</summary>
    public bool CapturePrinters { get; set; } = true;

    /// <summary>Host name in returned URLs (the VM's Azure DNS name).</summary>
    public string PublicHost { get; set; } = "localhost";
    public int PortRangeStart { get; set; } = 9000;
    public int PortRangeEnd { get; set; } = 9100;
    public double ExpiryHours { get; set; } = 8;
    public int HealthTimeoutSeconds { get; set; } = 90;

    /// <summary>API key → owner name. Every MCP request must send one (X-Api-Key, or Authorization: Bearer).</summary>
    public Dictionary<string, string> ApiKeys { get; set; } = new();

    public string GoldenForSql => GoldenRootForSql ?? GoldenRoot;
    public string StagingForSql => StagingRootForSql ?? StagingRoot;
}
