// ABOUTME: Proves one visitor cannot use up the proxy, its live feeds, or its memory.
// ABOUTME: Proves visitors are told apart by the address Cloudflare reports, and only when it is trusted.
using System.Net;
using Carp.Endpoints;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Carp.Tests;

public sealed class TrafficLimitTests : IAsyncLifetime
{
    private Backend _backend = null!;

    public async Task InitializeAsync() => _backend = await Backend.StartAsync();
    public async Task DisposeAsync() => await _backend.DisposeAsync();

    [Fact]
    public async Task A_visitor_over_the_request_limit_is_refused_while_others_are_served()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:RequestsPerMinute"] = "3" });
        using var busy = carp.Visitor("198.51.100.1");
        using var other = carp.Visitor("203.0.113.7");

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, await StatusOf(busy, "/honesty"));

        using var refused = await busy.GetAsync("/honesty");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        Assert.Equal(HttpStatusCode.OK, await StatusOf(other, "/honesty"));
    }

    [Fact]
    public async Task The_request_limit_holds_when_requests_arrive_together()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:RequestsPerMinute"] = "5" });
        using var busy = carp.Visitor();

        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => StatusOf(busy, "/honesty")));

        Assert.Equal(5, answers.Count(status => status == HttpStatusCode.OK));
        Assert.Equal(35, answers.Count(status => status == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Proxied_requests_have_a_tighter_limit_of_their_own()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:ProxiedRequestsPerMinute"] = "2" });
        using var visitor = carp.Visitor();

        Assert.Equal(HttpStatusCode.OK, await StatusOf(visitor, "/proxy/sized"));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(visitor, "/proxy/sized"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(visitor, "/proxy/sized"));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(visitor, "/honesty"));
    }

    [Fact]
    public async Task Proxied_requests_in_flight_are_capped_across_all_visitors()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:ProxiedRequestsInFlight"] = "1" });
        using var first = carp.Visitor("198.51.100.1");
        using var second = carp.Visitor("203.0.113.7");

        using var held = await first.GetAsync("/proxy/held", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(second, "/proxy/sized"));

        _backend.Release();
        await held.Content.ReadAsStringAsync();
        await Eventually(async () => await StatusOf(second, "/proxy/sized") == HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_visitor_cannot_take_every_place_at_the_backend()
    {
        await using var carp = Precinct.Open(_backend.Url, new()
        {
            ["Limits:ProxiedRequestsInFlightPerVisitor"] = "1",
            ["Limits:ProxiedRequestsInFlight"] = "2"
        });
        using var greedy = carp.Visitor("198.51.100.1");
        using var other = carp.Visitor("203.0.113.7");

        using var held = await greedy.GetAsync("/proxy/held", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(greedy, "/proxy/sized"));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(other, "/proxy/sized"));
    }

    [Theory]
    [InlineData("Limits:RequestsInFlightPerVisitor", HttpStatusCode.OK)]
    [InlineData("Limits:RequestsInFlight", HttpStatusCode.TooManyRequests)]
    public async Task Requests_of_every_kind_are_capped_at_one_time(string limit, HttpStatusCode forOthers)
    {
        await using var carp = Precinct.Open(_backend.Url, new() { [limit] = "1" });
        using var visitor = carp.Visitor("198.51.100.1");
        using var other = carp.Visitor("203.0.113.7");

        using var held = await visitor.GetAsync("/proxy/held", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(visitor, "/honesty"));
        Assert.Equal(forOthers, await StatusOf(other, "/honesty"));
    }

    /// <summary>
    /// An endpoint that never reads its request leaves the body waiting in memory,
    /// one megabyte per connection unless the transport is told otherwise.
    /// </summary>
    [Fact]
    public async Task An_unread_body_is_allowed_little_memory()
    {
        await using var carp = Precinct.Open(_backend.Url);

        var transport = carp.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value;

        Assert.InRange(transport.MaxReadBufferSize!.Value, 1, 64 * 1024);
    }

    [Theory]
    [InlineData("/crimes/stream")]
    [InlineData("/Crimes/Stream/")]
    public async Task Live_feeds_are_capped_per_visitor_and_the_place_is_returned(string path)
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:LiveFeedsPerVisitor"] = "1" });
        using var visitor = carp.Visitor("198.51.100.1");
        using var other = carp.Visitor("203.0.113.7");

        using (await OpenFeed(visitor, path))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(visitor, path));
            using var others = await OpenFeed(other, path);
            Assert.Equal(HttpStatusCode.OK, others.StatusCode);
        }

        await Eventually(async () => await StatusOf(visitor, path) == HttpStatusCode.OK);
    }

    [Fact]
    public async Task Live_feeds_are_capped_across_all_visitors()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:LiveFeeds"] = "1" });
        using var first = carp.Visitor("198.51.100.1");
        using var second = carp.Visitor("203.0.113.7");

        using var feed = await OpenFeed(first, "/crimes/stream");

        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(second, "/crimes/stream"));
    }

    [Fact]
    public async Task An_oversized_upload_becomes_a_413_case_file()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:RequestBodyBytes"] = "1000" });
        using var visitor = carp.Visitor();

        using var accepted = await visitor.PostAsync("/proxy/upload", new ByteArrayContent(new byte[1000]));
        using var refused = await visitor.PostAsync("/proxy/upload", new ByteArrayContent(new byte[1001]));

        Assert.Equal("received", await accepted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        var page = await refused.Content.ReadAsStringAsync();
        Assert.Contains("<title>413 ", page);
        Assert.Contains("was <code>1001</code> bytes", page);
        Assert.Contains("limit is <code>1000</code> bytes", page);
    }

    [Fact]
    public async Task A_visitor_cannot_claim_an_address_without_coming_through_a_trusted_proxy()
    {
        await using var carp = Precinct.Open(_backend.Url,
            new() { ["Limits:RequestsPerMinute"] = "1" }, peer: IPAddress.Parse("192.0.2.50"));
        using var honest = carp.Visitor("198.51.100.1");
        using var spoofed = carp.Visitor("203.0.113.7");

        Assert.Equal(HttpStatusCode.OK, await StatusOf(honest, "/honesty"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(spoofed, "/honesty"));
    }

    [Fact]
    public async Task A_configured_proxy_network_is_trusted()
    {
        await using var carp = Precinct.Open(_backend.Url, new()
        {
            ["Limits:RequestsPerMinute"] = "1",
            ["TrustedProxies:0"] = "192.0.2.0/24"
        }, peer: IPAddress.Parse("192.0.2.50"));
        using var one = carp.Visitor("198.51.100.1");
        using var another = carp.Visitor("203.0.113.7");

        Assert.Equal(HttpStatusCode.OK, await StatusOf(one, "/honesty"));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(another, "/honesty"));
    }

    [Fact]
    public async Task Addresses_from_one_household_count_as_one_visitor()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:RequestsPerMinute"] = "1" });
        using var laptop = carp.Visitor("2001:db8:1:2::a");
        using var phone = carp.Visitor("2001:db8:1:2:ffff::b");
        using var neighbour = carp.Visitor("2001:db8:1:3::a");

        Assert.Equal(HttpStatusCode.OK, await StatusOf(laptop, "/honesty"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusOf(phone, "/honesty"));
        Assert.Equal(HttpStatusCode.OK, await StatusOf(neighbour, "/honesty"));
    }

    [Theory]
    [InlineData("Limits:RequestsPerMinute", "0")]
    [InlineData("Limits:RequestBodyBytes", "-1")]
    [InlineData("Limits:LiveFeedKeepAlive", "00:05:00")]
    [InlineData("Limits:LiveFeeds", "plenty")]
    public void A_limit_that_makes_no_sense_stops_the_proxy_from_starting(string key, string value)
    {
        var refusal = Record.Exception(() => Precinct.Open(_backend.Url, new() { [key] = value }).Dispose());

        Assert.NotNull(refusal);
        Assert.Contains(key.Split(':')[1], refusal.ToString());
    }

    [Fact]
    public void Captive_sessions_are_remembered_for_a_limited_number_of_visitors()
    {
        var sessions = new CaptivePortalEndpoints.CaptiveSessions(capacity: 100);

        var first = sessions.For("198.51.100.1");
        Assert.Same(first, sessions.For("198.51.100.1"));
        for (var i = 0; i < 5000; i++) sessions.For($"visitor {i}");

        Assert.InRange(sessions.Count, 1, 100);
    }

    private static async Task<HttpStatusCode> StatusOf(HttpClient visitor, string path)
    {
        using var reply = await visitor.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        return reply.StatusCode;
    }

    private static Task<HttpResponseMessage> OpenFeed(HttpClient visitor, string path) =>
        visitor.GetAsync(path, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task Eventually(Func<Task<bool>> holds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!await holds())
        {
            Assert.True(DateTime.UtcNow < deadline, "still not so after five seconds");
            await Task.Delay(50);
        }
    }
}
