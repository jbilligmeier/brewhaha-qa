using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// Printing the way Brewhaha's web server does it: to a Windows printer on its own host, picked by name. An invoice is
/// drawn through the printer driver (a capture printer turns it into a PDF file); a shipping label is sent as raw ZPL.
/// Off Windows (local tests) there are no printers, so the same output is written to the ini's PRINTDIR instead.
/// </summary>
public static class Printing
{
    public sealed record InvoiceLine(string PartNo, string Description, int Qty, decimal Price, decimal Amount);

    public sealed record Invoice(int OrderId, string Company, string Customer, string ShipTo, IReadOnlyList<InvoiceLine> Lines,
        decimal Subtotal, decimal DiscountPct, decimal Discount, decimal Shipping, decimal TaxRate, decimal Tax, decimal Total, string Build);

    /// <summary>The invoice's printed lines. The seeded bug: builds before 3.14.1 leave out the sales tax line.</summary>
    public static List<string> InvoiceText(Invoice inv, bool includesTaxLineFix)
    {
        static string M(decimal d) => d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            inv.Company.ToUpperInvariant(), "INVOICE", "",
            $"Invoice / order no.: {inv.OrderId}", $"Customer: {inv.Customer}", $"Ship to: {inv.ShipTo}", "",
            $"{"Part",-12}{"Description",-30}{"Qty",6}{"Price",12}{"Amount",12}",
        };
        lines.AddRange(inv.Lines.Select(l => $"{l.PartNo,-12}{Trim(l.Description, 29),-30}{l.Qty,6}{M(l.Price),12}{M(l.Amount),12}"));
        lines.Add("");
        lines.Add($"{"Subtotal",-60}{M(inv.Subtotal),12}");
        lines.Add($"{$"Discount ({inv.DiscountPct:0.##}%)",-60}{"-" + M(inv.Discount),12}");
        lines.Add($"{"Shipping",-60}{M(inv.Shipping),12}");
        if (includesTaxLineFix) lines.Add($"{$"Sales tax ({inv.TaxRate * 100:0.###}%)",-60}{M(inv.Tax),12}");
        lines.Add($"{"TOTAL",-60}{M(inv.Total),12}");
        lines.Add("");
        lines.Add($"Printed by Brewhaha {inv.Build}");
        return lines;
        static string Trim(string s, int n) => s.Length <= n ? s : s[..n];
    }

    public static string LabelZpl(Invoice inv, string partNo) =>
        "^XA\n^CF0,40\n" +
        $"^FO40,40^FD{Clean(inv.Company)}^FS\n^CF0,30\n" +
        $"^FO40,100^FDShip to: {Clean(inv.Customer)}^FS\n" +
        $"^FO40,140^FDState: {Clean(inv.ShipTo)}^FS\n" +
        $"^FO40,190^FDOrder {inv.OrderId}   Part {Clean(partNo)}^FS\n" +
        $"^FO40,240^BY2^BCN,100,Y,N,N^FD{inv.OrderId}^FS\n^XZ\n";

    private static string Clean(string s) => s.Replace("^", "").Replace("~", "");

    /// <summary>Print the invoice to the named printer (Windows) or write invoice PDF into printDir (elsewhere).</summary>
    public static void PrintInvoice(string printer, List<string> lines, string? printDir)
    {
        if (OperatingSystem.IsWindows()) { WindowsPrint.Document(printer, lines); return; }
        if (printDir is null) throw new InvalidOperationException("No PRINTDIR in brewhaha.ini for printing off Windows.");
        Directory.CreateDirectory(printDir);
        File.WriteAllBytes(Path.Combine(printDir, "out.pdf"), MinimalPdf.FromLines(lines));
    }

    public static void PrintLabel(string printer, string zpl, string? printDir)
    {
        if (OperatingSystem.IsWindows()) { WindowsPrint.Raw(printer, "Shipping label", Encoding.ASCII.GetBytes(zpl)); return; }
        if (printDir is null) throw new InvalidOperationException("No PRINTDIR in brewhaha.ini for printing off Windows.");
        Directory.CreateDirectory(printDir);
        File.WriteAllText(Path.Combine(printDir, "label.zpl"), zpl);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class WindowsPrint
{
    /// <summary>
    /// Draw text pages through the printer's driver, with no dialog (StandardPrintController). Microsoft Print to PDF
    /// fails a job (0x88985006) when two render at the same instant, even on different printers, so every Brewhaha
    /// on this server takes one machine-wide lock and holds it until its job has left the queue.
    /// </summary>
    public static void Document(string printer, List<string> lines)
    {
        using var gate = new System.Threading.Mutex(false, @"Global\BrewhahaPdfRender");
        try { gate.WaitOne(TimeSpan.FromSeconds(60)); } catch (System.Threading.AbandonedMutexException) { }
        try
        {
            Render(printer, lines);
            WaitForEmptyQueue(printer, TimeSpan.FromSeconds(30));
        }
        finally { gate.ReleaseMutex(); }
    }

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EnumJobs(IntPtr h, int first, int count, int level, IntPtr buffer, int size, out int needed, out int returned);

    private static void WaitForEmptyQueue(string printer, TimeSpan timeout)
    {
        if (!OpenPrinter(printer, out var h, IntPtr.Zero)) return;
        try
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                EnumJobs(h, 0, 32, 1, IntPtr.Zero, 0, out var needed, out _);
                if (needed == 0) return;
                Thread.Sleep(150);
            }
        }
        finally { ClosePrinter(h); }
    }

    private static void Render(string printer, List<string> lines)
    {
        using var doc = new System.Drawing.Printing.PrintDocument();
        doc.PrinterSettings.PrinterName = printer;
        if (!doc.PrinterSettings.IsValid) throw new InvalidOperationException($"Printer '{printer}' doesn't exist on this server.");
        doc.DocumentName = lines.Count > 3 ? lines[3] : "Invoice";
        doc.PrintController = new System.Drawing.Printing.StandardPrintController();
        using var font = new System.Drawing.Font("Consolas", 9.5f);
        using var bold = new System.Drawing.Font("Consolas", 13f, System.Drawing.FontStyle.Bold);
        var next = 0;
        doc.PrintPage += (_, e) =>
        {
            float y = e.MarginBounds.Top;
            while (next < lines.Count)
            {
                var f = next < 2 ? bold : font;
                var h = f.GetHeight(e.Graphics!);
                if (y + h > e.MarginBounds.Bottom) { e.HasMorePages = true; return; }
                e.Graphics!.DrawString(lines[next++], f, System.Drawing.Brushes.Black, e.MarginBounds.Left, y);
                y += h;
            }
            e.HasMorePages = false;
        };
        doc.Print();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfo { public string? Name; public string? Output; public string? Datatype; }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool OpenPrinter(string name, out IntPtr h, IntPtr defaults);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool ClosePrinter(IntPtr h);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int StartDocPrinter(IntPtr h, int level, [In] DocInfo di);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool EndDocPrinter(IntPtr h);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool StartPagePrinter(IntPtr h);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool EndPagePrinter(IntPtr h);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool WritePrinter(IntPtr h, byte[] data, int count, out int written);

    /// <summary>Send bytes to the printer untouched (RAW datatype), the way label printers expect ZPL.</summary>
    public static void Raw(string printer, string jobName, byte[] data)
    {
        if (!OpenPrinter(printer, out var h, IntPtr.Zero)) throw new InvalidOperationException($"Printer '{printer}' doesn't exist on this server.");
        try
        {
            if (StartDocPrinter(h, 1, new DocInfo { Name = jobName, Datatype = "RAW" }) == 0) throw new System.ComponentModel.Win32Exception();
            try
            {
                StartPagePrinter(h);
                if (!WritePrinter(h, data, data.Length, out _)) throw new System.ComponentModel.Win32Exception();
                EndPagePrinter(h);
            }
            finally { EndDocPrinter(h); }
        }
        finally { ClosePrinter(h); }
    }
}

/// <summary>A one-font, text-only PDF writer, for printing off Windows (local tests).</summary>
internal static class MinimalPdf
{
    public static byte[] FromLines(List<string> lines)
    {
        var content = new StringBuilder("BT /F1 10 Tf 50 760 Td 13 TL\n");
        foreach (var l in lines) content.Append('(').Append(l.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") '\n");
        content.Append("ET");
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>",
        };
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++) { offsets.Add(pdf.Length); pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append($"{o:0000000000} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
