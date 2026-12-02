namespace Sim.Common;

public sealed record AttachFile(string Logical, string Type, string File);
public sealed record AttachDatabase(string Name, List<AttachFile> Files);

/// <summary>
/// A customer's database files at one build, cleanly detached and ready to attach: what's published to S3 under
/// golden/&lt;customer&gt;/&lt;build&gt;/ next to the files, and what the "attach" and "clone" methods read.
/// </summary>
public sealed class AttachManifest
{
    public required string Customer { get; init; }
    public string? Group { get; init; }
    public required string Build { get; init; }
    public required string SystemDatabase { get; init; }
    public required List<AttachDatabase> Databases { get; init; }
    public long Bytes { get; init; }
    public DateTime CreatedUtc { get; init; }
}
