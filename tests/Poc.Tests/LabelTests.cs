using Orchestrator;

public class LabelTests
{
    private const string Zpl = "^XA\n^CF0,40\n^FO40,40^FDAcme Coatings^FS\n^CF0,30\n^FO40,100^FDShip to: C100 Lone Star Paint Supply^FS\n" +
        "^FO40,140^FDState: TX^FS\n^FO40,190^FDOrder 1003   Part ACM-003^FS\n^FO40,240^BY2^BCN,100,Y,N,N^FD1003^FS\n^XZ\n";

    [Fact]
    public void Renders_a_label_to_a_png()
    {
        var pngs = LabelRenderer.Render(Zpl);
        Assert.Single(pngs);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, pngs[0][..4]);
        var outFile = Environment.GetEnvironmentVariable("LABEL_PNG_OUT");
        if (outFile is not null) File.WriteAllBytes(outFile, pngs[0]);
    }
}
