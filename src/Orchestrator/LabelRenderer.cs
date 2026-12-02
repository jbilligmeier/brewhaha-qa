using BinaryKits.Zpl.Viewer;

namespace Orchestrator;

/// <summary>
/// Turns captured ZPL into PNG images on this host (BinaryKits.Zpl.Viewer, MIT), so labels never go to an outside
/// renderer. Close to a real Zebra printer but not pixel-exact: Zebra's built-in fonts are approximated.
/// </summary>
public static class LabelRenderer
{
    /// <summary>One PNG per label in the ZPL (^XA..^XZ), at 4 x 3 inches and 203 dpi unless the ZPL sets its own size.</summary>
    public static List<byte[]> Render(string zpl, double widthMm = 101.6, double heightMm = 76.2, int dpmm = 8)
    {
        IPrinterStorage storage = new PrinterStorage();
        var analysis = new ZplAnalyzer(storage).Analyze(zpl);
        var drawer = new ZplElementDrawer(storage);
        return analysis.LabelInfos.Select(l => drawer.Draw(l.ZplElements, widthMm, heightMm, dpmm)).ToList();
    }
}
