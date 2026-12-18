using dotnetApp.Domain.Common;

namespace dotnetApp.Tests;

/// <summary>CSE charges drive every stock P/L figure in the app, so the arithmetic is pinned here.</summary>
public class CseFeesTests
{
    [Fact]
    public void Buy_charges_are_added_to_the_trade_price()
    {
        Assert.Equal(101.12m, CseFees.CostPerShare(100m));
        Assert.Equal(1011.2m, CseFees.CostWithBuyFees(1000m));
    }

    [Fact]
    public void Sell_charges_come_off_the_proceeds()
    {
        Assert.Equal(98.88m, CseFees.NetOfSale(100m));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(37.5)]
    [InlineData(1234.56)]
    public void Selling_at_the_break_even_price_returns_exactly_the_total_cost(double average)
    {
        var avg = (decimal)average;
        const decimal quantity = 250m;

        var proceeds = CseFees.NetOfSale(CseFees.BreakEvenPrice(avg) * quantity);
        var cost = CseFees.CostWithBuyFees(avg * quantity);

        Assert.True(Math.Abs(proceeds - cost) < 0.000001m, $"proceeds {proceeds} vs cost {cost}");
    }

    [Fact]
    public void Break_even_is_above_cost_per_share()
    {
        Assert.True(CseFees.BreakEvenPrice(100m) > CseFees.CostPerShare(100m));
    }
}
