using System.Net;
using System.Net.WebSockets;
using System.Text;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>The hub over a real WebSocket and a real server, read without the client library, so nothing sent is hidden.</summary>
public sealed class DeviceWebSocketTests(PostgresFixture postgres) : CommandTest(postgres)
{
    private const char End = '\u001e';

    [Fact]
    public async Task Command_ordered_ringsOverWebSocketWithItsIdentifierOnly()
    {
        await using var server = Listening();
        using var socket = await ConnectAsync(server, Token);
        await GreetAsync(socket);

        var order = NewOrder();
        await using var scope = server.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDispenseCommands>().OrderAsync(order, CancellationToken);

        (await NextMessageAsync(socket)).ShouldBe($$"""{"type":1,"target":"CommandAvailable","arguments":["{{order.CommandId}}"]}""" + End);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("retire")]
    public async Task Device_stopped_losesTheWebSocketWithinTenSeconds(string how)
    {
        await using var server = Listening();
        using var socket = await ConnectAsync(server, Token);
        await GreetAsync(socket);
        await AdminDoesAsync(Device, how);

        Api.Clock.Advance(TimeSpan.FromSeconds(10));

        var end = await UntilClosedAsync(socket).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);
        end.ShouldBeTrue();
    }

    [Theory]
    [InlineData("no token", HttpStatusCode.Unauthorized)]
    [InlineData("in the address", HttpStatusCode.Unauthorized)]
    [InlineData("suspended", HttpStatusCode.Forbidden)]
    public async Task WebSocketWithoutRight_opened_isRefused(string who, HttpStatusCode status)
    {
        await using var server = Listening();
        if (who == "suspended")
        {
            await AdminDoesAsync(Device, "suspend");
        }

        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (who == "suspended")
        {
            socket.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
        }

        await Should.ThrowAsync<WebSocketException>(() => socket.ConnectAsync(
            Address(server, who == "in the address" ? $"?access_token={Token}" : ""), CancellationToken));

        socket.HttpStatusCode.ShouldBe(status);
    }

    [Fact]
    public async Task Device_callingTheHub_canDoNothing()
    {
        await using var server = Listening();
        using var socket = await ConnectAsync(server, Token);
        await GreetAsync(socket);

        foreach (var method in new[] { "OnConnectedAsync", "CommandAvailable", "Dispose" })
        {
            await SendAsync(socket, $$"""{"type":1,"invocationId":"1","target":"{{method}}","arguments":[]}""");
            (await NextMessageAsync(socket)).ShouldContain("\"error\":");
        }
    }

    private WebApplicationFactory<Program> Listening()
    {
        var server = Host();
        server.UseKestrel(0);
        server.StartServer();

        return server;
    }

    private static Uri Address(WebApplicationFactory<Program> server, string query = "")
    {
        using var client = server.CreateClient();

        return new UriBuilder(new Uri(client.BaseAddress!, "/hubs/device")) { Scheme = "ws", Query = query }.Uri;
    }

    private static async Task<ClientWebSocket> ConnectAsync(WebApplicationFactory<Program> server, string token)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(Address(server), CancellationToken);

        return socket;
    }

    /// <summary>Returns when the device is in its group, see <see cref="CommandTest.HubProbe"/>.</summary>
    private static async Task GreetAsync(ClientWebSocket socket)
    {
        await SendAsync(socket, "{\"protocol\":\"json\",\"version\":1}");
        (await ReceiveAsync(socket)).ShouldBe("{}" + End);
        await SendAsync(socket, HubProbe.TrimEnd(End));
        (await NextMessageAsync(socket)).ShouldContain("\"invocationId\":\"probe\"");
    }

    private static Task SendAsync(ClientWebSocket socket, string message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message + End), WebSocketMessageType.Text, endOfMessage: true, CancellationToken);

    private static async Task<string> ReceiveAsync(ClientWebSocket socket)
    {
        var buffer = new byte[4096];
        var received = await socket.ReceiveAsync(buffer, CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), CancellationToken);

        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    /// <summary>Skips the pings that keep the connection open.</summary>
    private static async Task<string> NextMessageAsync(ClientWebSocket socket)
    {
        string message;
        do
        {
            message = await ReceiveAsync(socket);
        }
        while (message == "{\"type\":6}" + End);

        return message;
    }

    private static async Task<bool> UntilClosedAsync(ClientWebSocket socket)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                await ReceiveAsync(socket);
            }
        }
        catch (WebSocketException)
        {
            // The server ended the connection without saying goodbye.
        }

        return socket.State != WebSocketState.Open;
    }
}
