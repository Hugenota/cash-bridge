using CashBridge.Providers;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;

namespace CashBridge.UnitTests.Providers;

public sealed class ProviderGatewayRegistryTests
{
    private static readonly ParticipantId Bank = ParticipantId.New();

    [Fact]
    public void ConfiguredProvider_found_reportsItsCapabilities()
    {
        using var services = Build(Settings());

        var gateway = services.GetRequiredService<IProviderGatewayRegistry>().Find(Bank);

        gateway.Value.Capabilities.CanCredit.ShouldBeTrue();
    }

    [Fact]
    public void ProviderWithoutConfiguration_searched_isRefused()
    {
        using var services = Build(Settings());

        var gateway = services.GetRequiredService<IProviderGatewayRegistry>().Find(ParticipantId.New());

        gateway.Error.Code.ShouldBe("provider_not_configured");
    }

    [Theory]
    [InlineData("Adapter", null)]
    [InlineData("Adapter", "Unheard")]
    [InlineData("Adapter", "7")]
    [InlineData("BaseAddress", null)]
    [InlineData("BaseAddress", "bank.test")]
    [InlineData("BaseAddress", "ftp://bank.test")]
    [InlineData("ApiKey", null)]
    [InlineData("ApiKey", " ")]
    [InlineData("ApiKey", "test-key\n")]
    [InlineData("ApiKey", "test key")]
    [InlineData("ApiKey", "test-key\u0142")]
    public void InvalidSetting_registered_stopsTheStartAndNamesTheSetting(string setting, string? value)
    {
        var settings = Settings();
        settings[$"Providers:{Bank.Value}:{setting}"] = value;

        var error = Should.Throw<InvalidOperationException>(() => Build(settings));

        error.ToString().ShouldContain(setting);
        error.ToString().ShouldNotContain("test-key");
    }

    [Fact]
    public void ProviderIdThatIsNotAnIdentifier_registered_stopsTheStart()
    {
        var settings = new Dictionary<string, string?> { ["Providers:bank-a:Adapter"] = "DemoBank" };

        Should.Throw<InvalidOperationException>(() => Build(settings)).Message.ShouldContain("bank-a");
    }

    [Fact]
    public void ProviderConfiguredTwice_registered_stopsTheStart()
    {
        var settings = Settings();
        settings[$"Providers:{Bank.Value:N}:Adapter"] = "DemoBank";
        settings[$"Providers:{Bank.Value:N}:BaseAddress"] = "http://other.test";
        settings[$"Providers:{Bank.Value:N}:ApiKey"] = "test-key";

        Should.Throw<InvalidOperationException>(() => Build(settings)).Message.ShouldContain(Bank.Value.ToString());
    }

    [Theory]
    [InlineData("Production", "http://bank.test", false)]
    [InlineData("Staging", "http://bank.test", false)]
    [InlineData("Production", "https://bank.test", true)]
    [InlineData("Development", "http://bank.test", true)]
    public void PlainHttp_registered_isAcceptedOnlyInDevelopment(string environment, string address, bool accepted)
    {
        var settings = Settings();
        settings[$"Providers:{Bank.Value}:BaseAddress"] = address;

        if (accepted)
        {
            Should.NotThrow(() => Build(settings, environment));
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => Build(settings, environment)).Message.ShouldContain("BaseAddress");
        }
    }

    [Fact]
    public async Task Redirect_received_isNotFollowed()
    {
        var redirectedCalls = 0;
        await using var bank = WebApplication.CreateSlimBuilder().Build();
        bank.Urls.Add("http://127.0.0.1:0");
        bank.Map("/v1/operations/{id}", () => Results.Redirect("/elsewhere", preserveMethod: true));
        bank.Map("/elsewhere", () => Interlocked.Increment(ref redirectedCalls));
        await bank.StartAsync(TestContext.Current.CancellationToken);
        var settings = Settings();
        settings[$"Providers:{Bank.Value}:BaseAddress"] = bank.Urls.Single();
        await using var services = Build(settings);

        var result = await services.GetRequiredService<IProviderGatewayRegistry>().Find(Bank).Value
            .ReleaseAsync(Guid.CreateVersion7(), "hold-1", TestContext.Current.CancellationToken);

        result.ShouldBe(ProviderOperationResult.Unknown.Instance);
        redirectedCalls.ShouldBe(0);
    }

    private static Dictionary<string, string?> Settings() => new()
    {
        [$"Providers:{Bank.Value}:Adapter"] = "DemoBank",
        [$"Providers:{Bank.Value}:BaseAddress"] = "http://bank.test",
        [$"Providers:{Bank.Value}:ApiKey"] = "test-key",
    };

    private static ServiceProvider Build(Dictionary<string, string?> settings, string environment = "Development") => new ServiceCollection()
        .AddLogging()
        .AddSingleton(TimeProvider.System)
        .AddProvidersModule(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new HostingEnvironment { EnvironmentName = environment })
        .BuildServiceProvider();
}
