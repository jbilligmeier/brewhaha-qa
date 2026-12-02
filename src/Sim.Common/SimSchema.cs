using Microsoft.Data.SqlClient;

namespace Sim.Common;

/// <summary>
/// The Brewhaha schema. Only table and column names are borrowed so the simulation has the same shape:
/// a system database (sysinfo holds the build number, companies one row per company) pointing at a company database
/// (parts, settings, filler padding) and a docs database.
/// </summary>
public static class SimSchema
{
    public const string BaseBuild = "3.14.0";

    /// <summary>Every build Brewhaha is published as, oldest first.</summary>
    public static readonly string[] Builds = ["3.14.0", "3.14.1"];

    public static string CreateSystemTables => """
        CREATE TABLE dbo.sysinfo (sysname nvarchar(50) NOT NULL, buildnum varchar(20) NOT NULL);
        CREATE TABLE dbo.companies (
            compid int NOT NULL PRIMARY KEY,
            compname nvarchar(100) NOT NULL,
            compdb sysname NOT NULL,
            docsdb sysname NOT NULL);
        """;

    public static string CreateCompanyTables => """
        CREATE TABLE dbo.parts (
            partid int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            partno nvarchar(30) NOT NULL UNIQUE,
            descr nvarchar(200) NOT NULL,
            price decimal(12,2) NOT NULL DEFAULT 0,
            created datetime2 NOT NULL DEFAULT sysutcdatetime());
        CREATE TABLE dbo.settings (name nvarchar(50) NOT NULL PRIMARY KEY, value nvarchar(200) NOT NULL);
        CREATE TABLE dbo.filler (id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY, noise varbinary(1000) NOT NULL, text char(3000) NOT NULL);
        CREATE TABLE dbo.taxrates (
            state char(2) NOT NULL PRIMARY KEY,
            rate decimal(6,4) NOT NULL,
            tax_shipping bit NOT NULL);
        CREATE TABLE dbo.customers (
            custid int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            custno nvarchar(20) NOT NULL UNIQUE,
            name nvarchar(100) NOT NULL,
            ship_state char(2) NOT NULL REFERENCES dbo.taxrates (state),
            tax_exempt bit NOT NULL DEFAULT 0);
        CREATE TABLE dbo.orders (
            orderid int IDENTITY(1000,1) NOT NULL PRIMARY KEY,
            custid int NOT NULL REFERENCES dbo.customers (custid),
            ship_state char(2) NOT NULL,
            discount_pct decimal(5,2) NOT NULL DEFAULT 0,
            subtotal decimal(12,2) NOT NULL,
            discount decimal(12,2) NOT NULL,
            shipping decimal(12,2) NOT NULL,
            taxable decimal(12,2) NOT NULL,
            tax_rate decimal(6,4) NOT NULL,
            tax decimal(12,2) NOT NULL,
            total decimal(12,2) NOT NULL,
            build varchar(20) NOT NULL,
            created datetime2 NOT NULL DEFAULT sysutcdatetime());
        CREATE TABLE dbo.print_destinations (
            dest_id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            dest_name nvarchar(50) NOT NULL,
            printer nvarchar(200) NOT NULL);
        CREATE TABLE dbo.orderlines (
            lineid int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            orderid int NOT NULL REFERENCES dbo.orders (orderid),
            partid int NOT NULL REFERENCES dbo.parts (partid),
            qty int NOT NULL CHECK (qty > 0),
            price decimal(12,2) NOT NULL);
        """;

    public static string CreateDocsTables => """
        CREATE TABLE dbo.docs (
            docid int IDENTITY(1,1) NOT NULL PRIMARY KEY,
            partno nvarchar(30) NOT NULL,
            filename nvarchar(260) NOT NULL,
            content varbinary(max) NOT NULL);
        """;

    /// <summary>
    /// One batch of filler: @n rows of about 4 KB, a quarter random bytes and the rest repetitive text, so
    /// compressed backups shrink roughly as much as real business data does (about 3 to 4 times), not to nothing.
    /// </summary>
    public static string FillerBatch => """
        INSERT dbo.filler (noise, text)
        SELECT TOP (@n) CRYPT_GEN_RANDOM(1000), REPLICATE(CONVERT(char(36), NEWID()), 83)
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        """;

    public const long FillerRowBytes = 4096;

    /// <summary>Upgrade steps: each runs on every company database when moving past its build.</summary>
    public static readonly IReadOnlyList<(string Build, string CompanySql)> Upgrades =
    [
        ("3.14.1", """
            IF COL_LENGTH('dbo.parts', 'fixed') IS NULL
                ALTER TABLE dbo.parts ADD fixed bit NOT NULL CONSTRAINT df_parts_fixed DEFAULT (0);
            """),
    ];

    public static async Task<string> ReadBuildAsync(SqlConnection system, CancellationToken ct = default)
    {
        await using var cmd = new SqlCommand("SELECT TOP (1) buildnum FROM dbo.sysinfo", system);
        return (string?)await cmd.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("sysinfo has no row");
    }

    public static async Task<List<Company>> ReadCompaniesAsync(SqlConnection system, CancellationToken ct = default)
    {
        var list = new List<Company>();
        await using var cmd = new SqlCommand("SELECT compid, compname, compdb, docsdb FROM dbo.companies ORDER BY compid", system);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new Company(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return list;
    }
}

public sealed record Company(int Id, string Name, string CompanyDatabase, string DocsDatabase);
