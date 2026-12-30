using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CashBridge.ComponentTests;

public sealed class CultureTests
{
    [Fact]
    public async Task Calendar_inTheOnlyCulture_startsTheWeekOnMonday()
    {
        await using var services = new ServiceCollection().AddCashBridgeUi().BuildServiceProvider();

        var culture = services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value.DefaultRequestCulture.Culture;

        culture.Name.ShouldBe("en");
        culture.DateTimeFormat.FirstDayOfWeek.ShouldBe(DayOfWeek.Monday);
        1234.5m.ToString("N2", culture).ShouldBe("1,234.50");
    }
}
