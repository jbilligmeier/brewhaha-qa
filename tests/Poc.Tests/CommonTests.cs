using Orchestrator;
using Sim.Common;

public class CommonTests
{
    [Fact]
    public void Ini_parses_keys_case_insensitively_and_skips_sections_and_comments()
    {
        var ini = AppIni.Parse("[Brewhaha]\r\n; comment\r\nserver = sim-source\r\nDATABASE=AcmeSystem\r\nPort=9001\r\n");
        Assert.Equal("sim-source", ini.Server);
        Assert.Equal("AcmeSystem", ini.Database);
        Assert.Equal(9001, ini.WebServicePort);
    }

    [Fact]
    public void Ini_round_trips()
    {
        var ini = new AppIni { ["SERVER"] = "h", ["DATABASE"] = "d", ["PORT"] = "9000", ["USERID"] = "u", ["PASSWORD"] = "p;=x" };
        var back = AppIni.Parse(ini.Render());
        Assert.Equal("p;=x", back["PASSWORD"]);
        Assert.Contains("User ID=u", back.ConnectionString());
    }

    [Fact]
    public void Ini_is_found_in_the_working_directory_before_the_exe_directory()
    {
        var a = Directory.CreateTempSubdirectory().FullName;
        var b = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(b, AppIni.FileName), "SERVER=b");
        Assert.Equal(Path.Combine(b, AppIni.FileName), AppIni.Locate(a, b));
        File.WriteAllText(Path.Combine(a, AppIni.FileName), "SERVER=a");
        Assert.Equal(Path.Combine(a, AppIni.FileName), AppIni.Locate(a, b));
    }

    [Theory]
    [InlineData("3.14.0", "3.14.1", -1)]
    [InlineData("3.14.1", "3.14.0", 1)]
    [InlineData("17.10.000", "17.09.999", 1)]
    [InlineData("3.14.0", "3.014.000", 0)]
    public void Builds_compare_numerically(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(BuildVersion.Parse(a).CompareTo(BuildVersion.Parse(b))));

    [Fact]
    public void Build_formats_without_padding() => Assert.Equal("3.14.0", BuildVersion.Parse("3.014.000").ToString());

    [Theory]
    [InlineData(@"F:\golden", "x.bak", @"F:\golden\x.bak")]
    [InlineData("/golden/", "x.bak", "/golden/x.bak")]
    public void Sql_paths_keep_the_folder_separator_style(string dir, string file, string expected) =>
        Assert.Equal(expected, SqlOps.JoinSqlPath(dir, file));

    [Fact]
    public void Sql_names_are_quoted() => Assert.Equal("[a]]b]", SqlOps.Q("a]b"));
}
