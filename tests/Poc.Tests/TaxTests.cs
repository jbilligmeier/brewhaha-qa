using Sim.Common;

public class TaxTests
{
    private static readonly BuildVersion Old = BuildVersion.Parse("3.14.0");
    private static readonly BuildVersion Fixed = BuildVersion.Parse("3.14.1");
    private static readonly TaxRule Texas = new("TX", 0.0825m, TaxShipping: true);
    private static readonly TaxRule California = new("CA", 0.0725m, TaxShipping: false);
    private static readonly OrderLineInput[] Lines = [new(1, 10, 15.25m), new(2, 4, 22.50m)]; // 152.50 + 90.00 = 242.50

    [Fact]
    public void Fixed_build_taxes_discounted_merchandise_plus_shipping_where_shipping_is_taxable()
    {
        var t = TaxCalculator.Calculate(Lines, 10m, 40m, Texas, false, Fixed);
        Assert.Equal(242.50m, t.Subtotal);
        Assert.Equal(24.25m, t.Discount);
        Assert.Equal(258.25m, t.Taxable);      // 218.25 + 40
        Assert.Equal(21.31m, t.Tax);           // 258.25 * 8.25% = 21.305625
        Assert.Equal(279.56m, t.Total);        // 218.25 + 40 + 21.31
    }

    [Fact]
    public void Old_build_over_taxes_a_discounted_order_when_shipping_is_taxable()
    {
        var t = TaxCalculator.Calculate(Lines, 10m, 40m, Texas, false, Old);
        Assert.Equal(282.50m, t.Taxable);      // the bug: 242.50 (no discount) + 40
        Assert.Equal(23.31m, t.Tax);
        Assert.Equal(2.00m, t.Tax - TaxCalculator.Calculate(Lines, 10m, 40m, Texas, false, Fixed).Tax);
    }

    [Theory]
    [InlineData(0, true)]    // no discount
    [InlineData(10, false)]  // shipping not taxable
    public void Old_and_fixed_builds_agree_outside_the_bug(int discount, bool texas)
    {
        var rule = texas ? Texas : California;
        Assert.Equal(TaxCalculator.Calculate(Lines, discount, 40m, rule, false, Fixed),
                     TaxCalculator.Calculate(Lines, discount, 40m, rule, false, Old));
    }

    [Fact]
    public void Exempt_customers_pay_no_tax_on_any_build()
    {
        Assert.Equal(0m, TaxCalculator.Calculate(Lines, 10m, 40m, Texas, true, Old).Tax);
        Assert.Equal(0m, TaxCalculator.Calculate(Lines, 10m, 40m, Texas, true, Fixed).Tax);
    }

    [Fact]
    public void Shipping_is_not_taxed_where_the_state_does_not_tax_it()
    {
        var t = TaxCalculator.Calculate(Lines, 0m, 40m, California, false, Fixed);
        Assert.Equal(242.50m, t.Taxable);
        Assert.Equal(17.58m, t.Tax);           // 242.50 * 7.25% = 17.58125
    }
}
