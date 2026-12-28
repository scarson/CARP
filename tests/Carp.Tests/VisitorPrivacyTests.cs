// ABOUTME: Proves nothing one visitor sends can be read back by another.
// ABOUTME: Checks the ledger, the honesty endpoint, the live feed, error pages, and the log.
using System.Net.Http.Headers;

namespace Carp.Tests;

public sealed class VisitorPrivacyTests : IAsyncLifetime
{
    private const string Secret = "hunter2";
    private Backend _backend = null!;
    private Precinct _carp = null!;

    public async Task InitializeAsync()
    {
        _backend = await Backend.StartAsync();
        _carp = Precinct.Open(_backend.Url);
    }

    public async Task DisposeAsync()
    {
        await _backend.DisposeAsync();
        await _carp.DisposeAsync();
    }

    public static TheoryData<string> RequestsCarryingSecrets => new()
    {
        $"/proxy/sized?token={Secret}",
        $"/proxy/sized/basic-auth/sam/{Secret}",
        $"/probe/{Secret}?token={Secret}",
        $"/418?token={Secret}",
    };

    [Theory]
    [MemberData(nameof(RequestsCarryingSecrets))]
    public async Task What_a_visitor_sends_never_reaches_the_public_record(string path)
    {
        using var visitor = _carp.Visitor("198.51.100.1");
        using var onlooker = _carp.Visitor("203.0.113.7");
        await CommitCrime(visitor, path);

        var ledger = await onlooker.GetStringAsync("/ledger");
        var honesty = await onlooker.GetStringAsync("/honesty");
        var feed = await FirstEvent(onlooker);

        Assert.Contains("\"crimeId\"", ledger);
        Assert.Contains("\"crimeId\"", honesty);
        Assert.Contains("\"crimeId\"", feed);
        Assert.DoesNotContain(Secret, ledger);
        Assert.DoesNotContain(Secret, honesty);
        Assert.DoesNotContain(Secret, feed);
        Assert.Contains(_carp.Log, line => line.Contains("[CRIME]"));
        Assert.DoesNotContain(_carp.Log, line => line.Contains(Secret));
    }

    [Fact]
    public async Task What_a_failed_request_carried_stays_out_of_the_log()
    {
        await using var carp = Precinct.Open("http://127.0.0.1:1/");
        using var visitor = carp.Visitor();

        using var reply = await visitor.GetAsync($"/proxy/{Secret}?token={Secret}");

        Assert.Equal(502, (int)reply.StatusCode);
        Assert.DoesNotContain(carp.Log, line => line.Contains(Secret));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Request_headers_never_reach_the_public_record(string method)
    {
        using var visitor = _carp.Visitor();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/proxy/sized");
        request.Headers.Host = $"{Secret}.example";
        request.Headers.UserAgent.ParseAdd(Secret);
        request.Headers.Add("Cookie", $"session={Secret}");
        request.Headers.Add("X-Priority", Secret);
        using var reply = await visitor.SendAsync(request);
        Assert.True(reply.Headers.Contains("X-Crime-Id"));

        var ledger = await visitor.GetStringAsync("/ledger");

        Assert.Contains($"\"method\":\"{method}\"", ledger);
        Assert.DoesNotContain(Secret, ledger);
        Assert.DoesNotContain(_carp.Log, line => line.Contains(Secret));
    }

    [Fact]
    public async Task An_invented_method_is_not_published()
    {
        using var visitor = _carp.Visitor();
        using var request = new HttpRequestMessage(new HttpMethod($"X-{Secret}"), "/proxy/sized");
        using var reply = await visitor.SendAsync(request);
        Assert.True(reply.Headers.Contains("X-Crime-Id"));

        Assert.DoesNotContain(Secret, await visitor.GetStringAsync("/ledger"));
        Assert.DoesNotContain(_carp.Log, line => line.Contains(Secret));
    }

    [Fact]
    public async Task The_record_still_names_the_route_and_a_recognised_probe()
    {
        using var visitor = _carp.Visitor();
        await CommitCrime(visitor, "/probe/generate_204");
        await CommitCrime(visitor, "/proxy/sized");

        var ledger = await visitor.GetStringAsync("/ledger");

        Assert.Contains("Connectivity probe to /probe/generate_204 intercepted.", ledger);
        Assert.Contains("\"path\":\"/proxy/{**catch-all}\"", ledger);
    }

    [Fact]
    public async Task An_error_page_lists_the_crimes_of_its_own_request_only()
    {
        using var visitor = _carp.Visitor("198.51.100.1");
        using var onlooker = _carp.Visitor("203.0.113.7");
        var someoneElses = await CommitCrime(visitor, "/proxy/blank/503");

        using var reply = await onlooker.GetAsync("/proxy/blank/503");
        var page = await reply.Content.ReadAsStringAsync();

        Assert.DoesNotContain(someoneElses, page);
        Assert.Contains("transform.lie_about_status", page);
    }

    [Fact]
    public async Task The_ledger_does_not_publish_request_identifiers()
    {
        using var visitor = _carp.Visitor();
        await CommitCrime(visitor, "/proxy/sized");

        Assert.DoesNotContain("requestId", await visitor.GetStringAsync("/ledger"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sends the request until a crime is recorded, since one 418 in 500 commits none.</summary>
    private static async Task<string> CommitCrime(HttpClient visitor, string path)
    {
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
            using var reply = await visitor.SendAsync(request);
            if (reply.Headers.TryGetValues("X-Crime-Id", out var ids)) return ids.Single();
        }
    }

    private static async Task<string> FirstEvent(HttpClient onlooker)
    {
        using var feed = await onlooker.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));
        using var lines = new StreamReader(await feed.Content.ReadAsStreamAsync());
        await lines.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return await lines.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? "";
    }
}
