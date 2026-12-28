// ABOUTME: Proves the live feed at /crimes/stream delivers events the moment they happen.
// ABOUTME: Covers a quiet precinct, keep-alives on an idle line, and prompt closing at shutdown.
namespace Carp.Tests;

public sealed class LiveFeedTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private Backend _backend = null!;

    public async Task InitializeAsync() => _backend = await Backend.StartAsync();
    public async Task DisposeAsync() => await _backend.DisposeAsync();

    [Fact]
    public async Task The_feed_opens_before_any_crime_has_been_committed()
    {
        await using var carp = Precinct.Open(_backend.Url);
        using var visitor = carp.Visitor();

        using var feed = await visitor.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience);

        Assert.Equal("text/event-stream", feed.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_crime_appears_on_an_open_feed_as_it_is_committed()
    {
        await using var carp = Precinct.Open(_backend.Url);
        using var visitor = carp.Visitor();
        using var feed = await visitor.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience);
        using var lines = new StreamReader(await feed.Content.ReadAsStreamAsync());

        using var crime = await visitor.GetAsync("/probe/generate_204");
        var id = crime.Headers.GetValues("X-Crime-Id").Single();

        Assert.Equal("event: crime", await NextWritten(lines));
        Assert.Contains(id, await NextWritten(lines));
    }

    [Fact]
    public async Task A_feed_opened_later_begins_with_the_recent_backlog()
    {
        await using var carp = Precinct.Open(_backend.Url);
        using var visitor = carp.Visitor();
        using var crime = await visitor.GetAsync("/probe/generate_204");
        var id = crime.Headers.GetValues("X-Crime-Id").Single();

        using var feed = await visitor.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience);
        using var lines = new StreamReader(await feed.Content.ReadAsStreamAsync());

        Assert.Equal("event: crime", await NextWritten(lines));
        Assert.Contains(id, await NextWritten(lines));
    }

    [Fact]
    public async Task An_idle_feed_sends_keep_alives_and_still_carries_the_next_crime()
    {
        await using var carp = Precinct.Open(_backend.Url, new() { ["Limits:LiveFeedKeepAlive"] = "00:00:00.2" });
        using var visitor = carp.Visitor();
        using var feed = await visitor.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience);
        using var lines = new StreamReader(await feed.Content.ReadAsStreamAsync());

        Assert.Equal(":", await NextWritten(lines));
        Assert.Equal(":", await NextWritten(lines));

        using var crime = await visitor.GetAsync("/probe/generate_204");
        string line;
        do line = await NextWritten(lines); while (line == ":");
        Assert.Equal("event: crime", line);
    }

    [Fact]
    public async Task An_open_feed_does_not_hold_up_a_shutdown()
    {
        var carp = Precinct.Open(_backend.Url);
        using var visitor = carp.Visitor();
        using var feed = await visitor.GetAsync("/crimes/stream", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience);

        await carp.DisposeAsync().AsTask().WaitAsync(Patience);
    }

    private static async Task<string> NextWritten(StreamReader lines)
    {
        while (true)
        {
            var line = await lines.ReadLineAsync().WaitAsync(Patience)
                ?? throw new EndOfStreamException("the feed closed");
            if (line.Length > 0) return line;
        }
    }
}
