using System.Collections.Concurrent;
using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>The hub only rings a bell. Losing it must never matter, see <see cref="CommandClaimTests"/>.</summary>
public sealed class DeviceHubTests(PostgresFixture postgres) : CommandTest(postgres)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Command_ordered_ringsOnlyAtItsDevice()
    {
        using var otherKey = NewKey();
        var other = await RegisteredDeviceAsync(otherKey);
        await using var mine = await ConnectAsync(Token);
        await using var theirs = await ConnectAsync(await DeviceTokenAsync(other, otherKey));

        var order = await OrderAsync();
        var foreign = await OrderAsync(other);

        (await mine.NextAsync()).ShouldBe(order.CommandId);
        (await theirs.NextAsync()).ShouldBe(foreign.CommandId);
        mine.Rings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_ordered_sendsNothingButItsIdentifier()
    {
        // The raw text of the connection, because a typed client would hide additional data.
        using var negotiate = await SendAsync(HttpMethod.Post, "/hubs/device/negotiate?negotiateVersion=1", null, Token);
        var id = (await JsonAsync(negotiate)).GetProperty("connectionToken").GetString();
        var address = $"/hubs/device?id={id}";
        await SendTextAsync("{\"protocol\":\"json\",\"version\":1}\u001e");
        (await SendAsync(HttpMethod.Get, address, null, Token)).Dispose();
        (await SendAsync(HttpMethod.Get, address, null, Token)).Dispose();
        await SendTextAsync(HubProbe);
        using (var refusal = await SendAsync(HttpMethod.Get, address, null, Token))
        {
            (await refusal.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("\"invocationId\":\"probe\"");
        }

        var order = await OrderAsync();
        using var message = await SendAsync(HttpMethod.Get, address, null, Token);

        (await message.Content.ReadAsStringAsync(CancellationToken))
            .ShouldBe($$"""{"type":1,"target":"CommandAvailable","arguments":["{{order.CommandId}}"]}""" + "\u001e");

        async Task SendTextAsync(string text)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(text) };
            request.Headers.Authorization = new("Bearer", Token);
            (await Caller.SendAsync(request, CancellationToken)).EnsureSuccessStatusCode().Dispose();
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("query")]
    [InlineData("partner")]
    [InlineData("suspended")]
    public async Task ConnectionWithoutRight_requested_isRefused(string who)
    {
        if (who == "suspended")
        {
            await AdminDoesAsync(Device, "suspend");
        }

        var token = who switch
        {
            "suspended" => Token,
            "partner" => await TokenAsync(Caller, TestIdentity.BankClientId, TestIdentity.BankSecret),
            _ => null,
        };
        var query = who == "query" ? $"&access_token={Token}" : "";

        using var response = await SendAsync(HttpMethod.Post, $"/hubs/device/negotiate?negotiateVersion=1{query}", null, token);

        response.StatusCode.ShouldBe(token is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("revoke-key")]
    [InlineData("operator")]
    public async Task Device_stopped_losesTheConnection(string how)
    {
        await using var connection = await ConnectAsync(Token);
        var order = await OrderAsync();
        (await connection.NextAsync()).ShouldBe(order.CommandId);

        if (how == "operator")
        {
            (await AdminAsync(HttpMethod.Post, $"/admin/participants/{Operator.Value}/suspend")).Dispose();
        }
        else
        {
            await AdminDoesAsync(Device, how);
        }

        await PassTimeUntilAsync(connection.Closed, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Token_ended_closesTheConnection()
    {
        await using var connection = await ConnectAsync(Token);

        Api.Clock.Advance(TimeSpan.FromMinutes(9));
        await Task.Delay(200, CancellationToken);
        connection.Closed.IsCompleted.ShouldBeFalse();

        await PassTimeUntilAsync(connection.Closed, TimeSpan.FromMinutes(2));
    }

    private async Task PassTimeUntilAsync(Task closed, TimeSpan limit)
    {
        // Steps of the check itself, so the time that passes stays within the limit that the documentation gives.
        for (var passed = TimeSpan.Zero; passed < limit && !closed.IsCompleted; passed += TimeSpan.FromSeconds(10))
        {
            Api.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.WhenAny(closed, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken));
        }

        closed.IsCompleted.ShouldBeTrue();
    }

    private async Task<Bell> ConnectAsync(string token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(Caller.BaseAddress!, "/hubs/device"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => Server.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var bell = new Bell(connection);
        await connection.StartAsync(CancellationToken);
        // See HubProbe.
        await Should.ThrowAsync<HubException>(() => connection.InvokeAsync("Probe", CancellationToken));

        return bell;
    }

    private sealed class Bell : IAsyncDisposable
    {
        private readonly HubConnection _connection;
        private readonly SemaphoreSlim _rang = new(0);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Bell(HubConnection connection)
        {
            _connection = connection;
            connection.On<Guid>("CommandAvailable", id =>
            {
                Rings.Enqueue(id);
                _rang.Release();
            });
            connection.Closed += _ =>
            {
                _closed.TrySetResult();

                return Task.CompletedTask;
            };
        }

        public ConcurrentQueue<Guid> Rings { get; } = [];

        public Task Closed => _closed.Task;

        public async Task<Guid> NextAsync()
        {
            (await _rang.WaitAsync(Patience, TestContext.Current.CancellationToken)).ShouldBeTrue("the bell did not ring");

            return Rings.TryDequeue(out var id) ? id : throw new InvalidOperationException();
        }

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            _rang.Dispose();
        }
    }
}
