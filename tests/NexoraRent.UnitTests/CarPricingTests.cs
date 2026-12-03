using NexoraRent.Core.Cars;

namespace NexoraRent.UnitTests;

/// <summary>The storefront brand's price override on a car (ADR 11).</summary>
public class CarPricingTests
{
    private static CarSummary Car(bool hasBrandPrice, decimal? brandDay, decimal? brandWeek) => new()
    {
        Id = "car",
        Brand = "Skoda",
        Model = "Octavia",
        Slug = "skoda-octavia",
        Category = "compact",
        Fuel = "diesel",
        Transmission = "manual",
        PricePerDay = 30m,
        PricePerWeek = 180m,
        Image = "/uploads/octavia.webp",
        HasBrandPrice = hasBrandPrice,
        BrandPricePerDay = brandDay,
        BrandPricePerWeek = brandWeek,
    };

    [Fact]
    public void Without_an_override_the_cars_own_prices_stay()
    {
        var car = Car(hasBrandPrice: false, brandDay: null, brandWeek: null).WithBrandPrice();

        Assert.Equal(30m, car.PricePerDay);
        Assert.Equal(180m, car.PricePerWeek);
    }

    [Fact]
    public void An_override_replaces_both_prices_and_keeps_the_summary()
    {
        var car = Car(hasBrandPrice: true, brandDay: 45m, brandWeek: 270m).WithBrandPrice();

        Assert.IsType<CarSummary>(car);
        Assert.Equal(45m, car.PricePerDay);
        Assert.Equal(270m, car.PricePerWeek);
        Assert.Equal("/uploads/octavia.webp", car.Image);
    }

    [Fact]
    public void An_override_without_a_week_price_means_no_week_price()
    {
        var car = Car(hasBrandPrice: true, brandDay: 45m, brandWeek: null).WithBrandPrice();

        Assert.Equal(45m, car.PricePerDay);
        Assert.Null(car.PricePerWeek);
    }
}
