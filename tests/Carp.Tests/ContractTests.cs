// ABOUTME: Guards the parts of CARP that must never change: the zero, the teapot, and the gated crimes.
// ABOUTME: Runs with the settings CARP ships with, apart from the limits a long run would meet.
using System.Net.Http.Headers;
using System.Text.Json;

namespace Carp.Tests;

public sealed class ContractTests : IAsyncLifetime
{
    private Backend _backend = null!;
    private Precinct _carp = null!;

    public async Task InitializeAsync()
    {
        _backend = await Backend.StartAsync();
        _carp = Precinct.Open(_backend.Url, new() { ["Limits:RequestsPerMinute"] = "1000000" });
    }

    public async Task DisposeAsync()
    {
        await _backend.DisposeAsync();
        await _carp.DisposeAsync();
    }

    [Fact]
    public async Task No_time_has_been_spent_in_compliant_mode()
    {
        using var visitor = _carp.Visitor();

        using var honesty = JsonDocument.Parse(await visitor.GetStringAsync("/honesty"));

        Assert.Equal(0, honesty.RootElement.GetProperty("time_in_compliant_mode_seconds").GetInt32());
    }

    [Fact]
    public async Task Crimes_dangerous_to_a_backend_are_off_as_shipped()
    {
        using var visitor = _carp.Visitor();
        const string token = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJzYW0ifQ.c2lnbmF0dXJl";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/proxy/echo/headers");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var reply = await visitor.SendAsync(request);
        var received = await reply.Content.ReadAsStringAsync();

        Assert.Contains($"Authorization: Bearer {token}\n", received);
        Assert.DoesNotContain("X-Signature", received);
    }

    [Fact]
    public async Task The_actual_teapot_is_served_in_silence()
    {
        using var visitor = _carp.Visitor();

        for (var attempt = 0; attempt < 20_000; attempt++)
        {
            using var reply = await visitor.GetAsync("/418");
            Assert.Equal(418, (int)reply.StatusCode);
            if (reply.Headers.GetValues("X-Beverage-Available").Single() != "tea")
            {
                Assert.True(reply.Headers.Contains("X-Confession"));
                continue;
            }

            Assert.False(reply.Headers.Contains("X-Confession"));
            Assert.False(reply.Headers.Contains("X-Severity"));
            Assert.False(reply.Headers.Contains("X-Crime-Id"));
            Assert.DoesNotContain("actual_teapot\":\"true", await visitor.GetStringAsync("/ledger?n=500"));
            Assert.DoesNotContain(_carp.Log, line => line.Contains("Brown Betty"));
            return;
        }

        Assert.Fail("twenty thousand requests and no teapot");
    }
}
