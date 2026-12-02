using System.Globalization;
using System.Net;
using Microsoft.Data.SqlClient;
using Sim.Common;

/// <summary>
/// Sales orders with sales tax: /customers, /taxrates, /orders, /orders/new, /orders/{id}.
/// Totals are worked out by TaxCalculator when the order is saved and stored on the order, as a real system would,
/// so an order saved by a buggy build keeps its wrong tax after an upgrade.
/// </summary>
public static class OrderPages
{
    private const int LineRows = 5;
    private static string H(object? s) => WebUtility.HtmlEncode(s?.ToString() ?? "");
    private static string Money(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Pct(decimal rate) => (rate * 100m).ToString("0.###", CultureInfo.InvariantCulture) + "%";

    public static void Map(WebApplication app, Func<int?, Company> pick, Func<string, string, string> page, AppIni ini, BuildVersion build)
    {
        async Task<SqlConnection> Open(Company c)
        {
            var conn = new SqlConnection(ini.ConnectionString(c.CompanyDatabase));
            await conn.OpenAsync();
            return conn;
        }

        static async Task<List<object?[]>> Rows(SqlConnection conn, string sql, params (string, object)[] ps)
        {
            await using var cmd = new SqlCommand(sql, conn);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<object?[]>();
            while (await r.ReadAsync())
            {
                var row = new object?[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                list.Add(row);
            }
            return list;
        }

        IResult Html(string title, string body) => Results.Content(page(title, body), "text/html");

        app.MapGet("/customers", async (int? company) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var rows = await Rows(conn, "SELECT custno, name, ship_state, tax_exempt FROM dbo.customers ORDER BY custno");
            return Html($"Customers: {c.Name}", $"""
                <h1>Customers: {H(c.Name)}</h1>
                <table id="customers"><tr><th>Customer</th><th>Name</th><th>Ships to</th><th>Tax exempt</th></tr>
                {string.Join("", rows.Select(r => $"<tr><td>{H(r[0])}</td><td>{H(r[1])}</td><td>{H(r[2])}</td><td>{((bool)r[3]! ? "Yes" : "No")}</td></tr>"))}
                </table>
                """);
        });

        app.MapGet("/taxrates", async (int? company) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var rows = await Rows(conn, "SELECT state, rate, tax_shipping FROM dbo.taxrates ORDER BY state");
            return Html($"Tax rates: {c.Name}", $"""
                <h1>Sales tax rates: {H(c.Name)}</h1>
                <table id="taxrates"><tr><th>State</th><th>Rate</th><th>Shipping taxable</th></tr>
                {string.Join("", rows.Select(r => $"<tr><td>{H(r[0])}</td><td>{Pct((decimal)r[1]!)}</td><td>{((bool)r[2]! ? "Yes" : "No")}</td></tr>"))}
                </table>
                """);
        });

        app.MapGet("/orders", async (int? company) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var rows = await Rows(conn, """
                SELECT o.orderid, cu.custno, cu.name, o.ship_state, o.total, o.build, o.created
                FROM dbo.orders o JOIN dbo.customers cu ON cu.custid = o.custid ORDER BY o.orderid DESC
                """);
            return Html($"Orders: {c.Name}", $"""
                <h1>Sales orders: {H(c.Name)}</h1>
                <p><a href="/orders/new?company={c.Id}" id="new-order">New order</a></p>
                <table id="orders"><tr><th>Order</th><th>Customer</th><th>Ships to</th><th>Total</th><th>Entered on build</th><th>Created (UTC)</th></tr>
                {string.Join("", rows.Select(r => $"<tr><td><a href=\"/orders/{r[0]}?company={c.Id}\">{r[0]}</a></td><td>{H(r[1])} {H(r[2])}</td><td>{H(r[3])}</td><td>{Money((decimal)r[4]!)}</td><td>{H(r[5])}</td><td>{(DateTime)r[6]!:yyyy-MM-dd HH:mm}</td></tr>"))}
                </table>
                """);
        });

        app.MapGet("/orders/new", async (int? company, string? error) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var customers = await Rows(conn, "SELECT custid, custno, name, ship_state, tax_exempt FROM dbo.customers ORDER BY custno");
            var states = await Rows(conn, "SELECT state FROM dbo.taxrates ORDER BY state");
            var parts = await Rows(conn, "SELECT partid, partno, descr, price FROM dbo.parts ORDER BY partno");
            var custOptions = string.Join("", customers.Select(r =>
                $"<option value=\"{r[0]}\">{H(r[1])} {H(r[2])} ({H(r[3])}{((bool)r[4]! ? ", exempt" : "")})</option>"));
            var stateOptions = "<option value=\"\">Customer's state</option>" + string.Join("", states.Select(r => $"<option>{H(r[0])}</option>"));
            var partOptions = "<option value=\"\"></option>" + string.Join("", parts.Select(r => $"<option value=\"{r[0]}\">{H(r[1])}: {H(r[2])} ({Money((decimal)r[3]!)})</option>"));
            var lines = string.Join("", Enumerable.Range(1, LineRows).Select(i => $"""
                <tr><td>{i}</td><td><select name="part{i}" id="part{i}">{partOptions}</select></td>
                <td><input name="qty{i}" id="qty{i}" type="number" min="1" step="1" style="width:5rem"></td></tr>
                """));
            return Html($"New order: {c.Name}", $"""
                <h1>New sales order: {H(c.Name)}</h1>
                {(error is null ? "" : $"<p style=\"color:#b00\" id=\"error\">{H(error)}</p>")}
                <form method="post" action="/orders?company={c.Id}" id="order-form">
                  <p><label>Customer <select name="custid" id="custid" required>{custOptions}</select></label></p>
                  <p><label>Ship to <select name="ship_state" id="ship_state">{stateOptions}</select></label></p>
                  <table><tr><th>Line</th><th>Part</th><th>Quantity</th></tr>{lines}</table>
                  <p><label>Order discount % <input name="discount_pct" id="discount_pct" type="number" min="0" max="100" step="0.01" value="0"></label></p>
                  <p><label>Shipping <input name="shipping" id="shipping" type="number" min="0" step="0.01" value="0"></label></p>
                  <button type="submit" id="save-order">Save order</button>
                </form>
                """);
        });

        app.MapPost("/orders", async (int? company, HttpRequest req) =>
        {
            var c = pick(company);
            var form = await req.ReadFormAsync();
            string Fail(string msg) => $"/orders/new?company={c.Id}&error={Uri.EscapeDataString(msg)}";
            static decimal Dec(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

            if (!int.TryParse(form["custid"], out var custId)) return Results.Redirect(Fail("Pick a customer."));
            var discountPct = Dec(form["discount_pct"]);
            var shipping = Dec(form["shipping"]);
            if (discountPct is < 0 or > 100) return Results.Redirect(Fail("Discount must be between 0 and 100%."));
            if (shipping < 0) return Results.Redirect(Fail("Shipping can't be negative."));

            await using var conn = await Open(c);
            var cust = (await Rows(conn, "SELECT ship_state, tax_exempt FROM dbo.customers WHERE custid = @c", ("@c", custId))).FirstOrDefault();
            if (cust is null) return Results.Redirect(Fail("Unknown customer."));
            var state = string.IsNullOrWhiteSpace(form["ship_state"]) ? (string)cust[0]! : form["ship_state"].ToString();
            var ruleRow = (await Rows(conn, "SELECT state, rate, tax_shipping FROM dbo.taxrates WHERE state = @s", ("@s", state))).FirstOrDefault();
            if (ruleRow is null) return Results.Redirect(Fail($"No tax rate set up for {state}."));
            var rule = new TaxRule((string)ruleRow[0]!, (decimal)ruleRow[1]!, (bool)ruleRow[2]!);

            var lines = new List<OrderLineInput>();
            for (var i = 1; i <= LineRows; i++)
            {
                if (!int.TryParse(form[$"part{i}"], out var partId)) continue;
                if (!int.TryParse(form[$"qty{i}"], out var qty) || qty < 1) return Results.Redirect(Fail($"Line {i} needs a quantity of 1 or more."));
                var price = (await Rows(conn, "SELECT price FROM dbo.parts WHERE partid = @p", ("@p", partId))).FirstOrDefault();
                if (price is null) return Results.Redirect(Fail($"Line {i}: unknown part."));
                lines.Add(new OrderLineInput(partId, qty, (decimal)price[0]!));
            }
            if (lines.Count == 0) return Results.Redirect(Fail("Add at least one line."));

            var t = TaxCalculator.Calculate(lines, discountPct, shipping, rule, (bool)cust[1]!, build);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
            await using var ins = new SqlCommand("""
                INSERT dbo.orders (custid, ship_state, discount_pct, subtotal, discount, shipping, taxable, tax_rate, tax, total, build)
                OUTPUT inserted.orderid
                VALUES (@c, @s, @dp, @sub, @disc, @ship, @taxable, @rate, @tax, @total, @build)
                """, conn, tx);
            ins.Parameters.AddWithValue("@c", custId);
            ins.Parameters.AddWithValue("@s", state);
            ins.Parameters.AddWithValue("@dp", discountPct);
            ins.Parameters.AddWithValue("@sub", t.Subtotal);
            ins.Parameters.AddWithValue("@disc", t.Discount);
            ins.Parameters.AddWithValue("@ship", t.Shipping);
            ins.Parameters.AddWithValue("@taxable", t.Taxable);
            ins.Parameters.AddWithValue("@rate", t.Rate);
            ins.Parameters.AddWithValue("@tax", t.Tax);
            ins.Parameters.AddWithValue("@total", t.Total);
            ins.Parameters.AddWithValue("@build", build.ToString());
            var orderId = (int)(await ins.ExecuteScalarAsync())!;
            foreach (var l in lines)
            {
                await using var li = new SqlCommand("INSERT dbo.orderlines (orderid, partid, qty, price) VALUES (@o, @p, @q, @x)", conn, tx);
                li.Parameters.AddWithValue("@o", orderId);
                li.Parameters.AddWithValue("@p", l.PartId);
                li.Parameters.AddWithValue("@q", l.Qty);
                li.Parameters.AddWithValue("@x", l.Price);
                await li.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            return Results.Redirect($"/orders/{orderId}?company={c.Id}");
        }).DisableAntiforgery();

        // Read one order with what an invoice or a label needs.
        async Task<Printing.Invoice?> LoadInvoice(SqlConnection conn, Company c, int id)
        {
            var o = (await Rows(conn, """
                SELECT o.orderid, cu.custno + N' ' + cu.name, o.ship_state, o.discount_pct, o.subtotal, o.discount, o.shipping,
                       o.tax_rate, o.tax, o.total
                FROM dbo.orders o JOIN dbo.customers cu ON cu.custid = o.custid WHERE o.orderid = @id
                """, ("@id", id))).FirstOrDefault();
            if (o is null) return null;
            var lines = (await Rows(conn, """
                SELECT p.partno, p.descr, l.qty, l.price, l.qty * l.price
                FROM dbo.orderlines l JOIN dbo.parts p ON p.partid = l.partid WHERE l.orderid = @id ORDER BY l.lineid
                """, ("@id", id))).Select(l => new Printing.InvoiceLine((string)l[0]!, (string)l[1]!, (int)l[2]!, (decimal)l[3]!, (decimal)l[4]!)).ToList();
            return new Printing.Invoice((int)o[0]!, c.Name, (string)o[1]!, (string)o[2]!, lines, (decimal)o[4]!, (decimal)o[3]!, (decimal)o[5]!,
                (decimal)o[6]!, (decimal)o[7]!, (decimal)o[8]!, (decimal)o[9]!, build.ToString());
        }

        // Print the invoice to the user's default printer (settings.default_printer).
        app.MapPost("/orders/{id:int}/print", async (int id, int? company) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var inv = await LoadInvoice(conn, c, id);
            if (inv is null) return Results.NotFound($"No order {id}.");
            var printer = (string?)(await Rows(conn, "SELECT value FROM dbo.settings WHERE name = 'default_printer'")).FirstOrDefault()?[0];
            string msg;
            try
            {
                if (string.IsNullOrWhiteSpace(printer)) throw new InvalidOperationException("No default printer is set up.");
                Printing.PrintInvoice(printer, Printing.InvoiceText(inv, build >= BuildVersion.Parse("3.14.1")), ini["PRINTDIR"]);
                msg = $"Invoice sent to {printer}.";
            }
            catch (Exception e) { msg = $"Couldn't print the invoice: {e.Message}"; }
            return Results.Redirect($"/orders/{id}?company={c.Id}&message={Uri.EscapeDataString(msg)}");
        }).DisableAntiforgery();

        // Print a shipping label (raw ZPL) to the "Shipping labels" print destination (print_destinations).
        app.MapPost("/orders/{id:int}/label", async (int id, int? company) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var inv = await LoadInvoice(conn, c, id);
            if (inv is null) return Results.NotFound($"No order {id}.");
            var printer = (string?)(await Rows(conn, "SELECT TOP (1) printer FROM dbo.print_destinations WHERE dest_name = N'Shipping labels' ORDER BY dest_id")).FirstOrDefault()?[0];
            string msg;
            try
            {
                if (string.IsNullOrWhiteSpace(printer)) throw new InvalidOperationException("No label printer is set up.");
                Printing.PrintLabel(printer, Printing.LabelZpl(inv, inv.Lines.FirstOrDefault()?.PartNo ?? ""), ini["PRINTDIR"]);
                msg = $"Label sent to {printer}.";
            }
            catch (Exception e) { msg = $"Couldn't print the label: {e.Message}"; }
            return Results.Redirect($"/orders/{id}?company={c.Id}&message={Uri.EscapeDataString(msg)}");
        }).DisableAntiforgery();

        app.MapGet("/orders/{id:int}", async (int id, int? company, string? message) =>
        {
            var c = pick(company);
            await using var conn = await Open(c);
            var o = (await Rows(conn, """
                SELECT o.orderid, cu.custno, cu.name, cu.tax_exempt, o.ship_state, o.discount_pct, o.subtotal, o.discount,
                       o.shipping, o.taxable, o.tax_rate, o.tax, o.total, o.build, o.created
                FROM dbo.orders o JOIN dbo.customers cu ON cu.custid = o.custid WHERE o.orderid = @id
                """, ("@id", id))).FirstOrDefault();
            if (o is null) return Results.NotFound($"No order {id}.");
            var lines = await Rows(conn, """
                SELECT p.partno, p.descr, l.qty, l.price, l.qty * l.price
                FROM dbo.orderlines l JOIN dbo.parts p ON p.partid = l.partid WHERE l.orderid = @id ORDER BY l.lineid
                """, ("@id", id));
            string Row(string label, string key, string value) => $"<tr><th>{label}</th><td id=\"{key}\">{value}</td></tr>";
            return Html($"Order {id}", $"""
                <h1>Sales order <span id="order-id">{o[0]}</span></h1>
                <p>Customer <strong id="customer">{H(o[1])} {H(o[2])}</strong>{((bool)o[3]! ? " (tax exempt)" : "")},
                ships to <strong id="order-ship-state">{H(o[4])}</strong>. Entered on build {H(o[13])}, {(DateTime)o[14]!:yyyy-MM-dd HH:mm} UTC.</p>
                <table id="lines"><tr><th>Part</th><th>Description</th><th>Qty</th><th>Price</th><th>Amount</th></tr>
                {string.Join("", lines.Select(l => $"<tr><td>{H(l[0])}</td><td>{H(l[1])}</td><td>{l[2]}</td><td>{Money((decimal)l[3]!)}</td><td>{Money((decimal)l[4]!)}</td></tr>"))}
                </table>
                <h2>Totals</h2>
                <table id="totals">
                {Row("Subtotal", "subtotal", Money((decimal)o[6]!))}
                {Row($"Discount ({((decimal)o[5]!).ToString("0.##", CultureInfo.InvariantCulture)}%)", "discount", "-" + Money((decimal)o[7]!))}
                {Row("Shipping", "shipping", Money((decimal)o[8]!))}
                {Row("Taxable amount", "taxable", Money((decimal)o[9]!))}
                {Row("Tax rate", "tax-rate", Pct((decimal)o[10]!))}
                {Row("Sales tax", "tax", Money((decimal)o[11]!))}
                {Row("<strong>Total</strong>", "total", "<strong>" + Money((decimal)o[12]!) + "</strong>")}
                </table>
                {(message is null ? "" : $"<p id=\"print-message\" style=\"padding:.5rem .7rem;background:#eef3ff;border:1px solid #c9d6f5\">{H(message)}</p>")}
                <div style="display:flex;gap:.6rem;margin:1rem 0">
                  <form method="post" action="/orders/{o[0]}/print?company={c.Id}"><button type="submit" id="print-invoice">Print invoice</button></form>
                  <form method="post" action="/orders/{o[0]}/label?company={c.Id}"><button type="submit" id="print-label">Print shipping label</button></form>
                </div>
                <p><a href="/orders?company={c.Id}">All orders</a> &middot; <a href="/orders/new?company={c.Id}">New order</a></p>
                """);
        });
    }
}
