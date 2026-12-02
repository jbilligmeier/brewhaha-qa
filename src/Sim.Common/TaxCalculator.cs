namespace Sim.Common;

public sealed record OrderLineInput(int PartId, int Qty, decimal Price);

/// <summary>A ship-to state's sales tax rule, from the company database's taxrates table.</summary>
public sealed record TaxRule(string State, decimal Rate, bool TaxShipping);

public sealed record OrderTotals(decimal Subtotal, decimal Discount, decimal Shipping, decimal Taxable, decimal Rate, decimal Tax, decimal Total);

/// <summary>
/// Order totals. Correct rule: discount comes off the merchandise; tax is charged on the discounted merchandise,
/// plus shipping where the ship-to state taxes shipping; exempt customers pay no tax.
///
/// The seeded bug (builds before 3.14.1): when the state taxes shipping, the taxable amount is built from the
/// pre-discount subtotal, so any order with a discount is over-taxed. Orders without a discount, to states that
/// don't tax shipping, or for exempt customers come out right, which is what makes it easy to miss.
/// </summary>
public static class TaxCalculator
{
    public static readonly BuildVersion FixedIn = BuildVersion.Parse("3.14.1");

    public static OrderTotals Calculate(IReadOnlyCollection<OrderLineInput> lines, decimal discountPct, decimal shipping,
        TaxRule? rule, bool customerExempt, BuildVersion build)
    {
        var subtotal = lines.Sum(l => l.Qty * l.Price);
        var discount = Round(subtotal * discountPct / 100m);
        var merchandise = subtotal - discount;

        decimal taxable;
        if (customerExempt || rule is null || rule.Rate == 0) taxable = 0;
        else if (rule.TaxShipping)
            taxable = (build >= FixedIn ? merchandise : subtotal) + shipping;
        else taxable = merchandise;

        var rate = taxable == 0 ? 0 : rule!.Rate;
        var tax = Round(taxable * rate);
        return new OrderTotals(subtotal, discount, shipping, taxable, rate, tax, merchandise + shipping + tax);
    }

    private static decimal Round(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);
}
