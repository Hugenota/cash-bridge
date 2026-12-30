extern alias DeviceSimulator;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>A device without a connection is still healthy: it shows that it is out of service.</summary>
public sealed class DeviceHealthTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("atm-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("/health/live", "Production", HttpStatusCode.OK)]
    [InlineData("/health/ready", "Production", HttpStatusCode.OK)]
    [InlineData("/service", "Development", HttpStatusCode.OK)]
    [InlineData("/service", "Production", HttpStatusCode.NotFound)]
    public async Task Address_called_answersOnlyWhereItShould(string path, string environment, HttpStatusCode status)
    {
        await using var device = Device(environment);
        using var client = device.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(status);
    }

    [Theory]
    [InlineData("CashBridge:BaseAddress", "")]
    [InlineData("CashBridge:BaseAddress", "http://cashbridge.test")]
    [InlineData("Device:DataDirectory", "")]
    [InlineData("Device:Cassettes:abc", "5")]
    [InlineData("Device:Cassettes:10000", "-1")]
    public async Task WrongSetting_inProduction_stopsTheStartAndIsNamed(string name, string value)
    {
        await using var device = Device("Production", (name, value));

        var failure = Should.Throw<InvalidOperationException>(() => device.CreateClient());

        failure.Message.ShouldContain(string.Join(':', name.Split(':').Take(2)));
    }

    private WebApplicationFactory<DeviceSimulator::Program> Device(string environment, params (string Name, string Value)[] settings) =>
        new WebApplicationFactory<DeviceSimulator::Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("environment", environment);
            host.UseSetting("CashBridge:BaseAddress", "https://cashbridge.invalid");
            host.UseSetting("Device:DataDirectory", _directory);
            foreach (var (name, value) in settings)
            {
                host.UseSetting(name, value);
            }
        });
}
