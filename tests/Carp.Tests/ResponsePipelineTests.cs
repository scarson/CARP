// ABOUTME: Proves proxied replies pass through as they arrive instead of being held in memory.
// ABOUTME: Proves blank errors still become case files and worded errors are left alone.
using System.Net;

namespace Carp.Tests;

public sealed class ResponsePipelineTests : IAsyncLifetime
{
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

    [Fact]
    public async Task A_reply_reaches_the_visitor_while_the_backend_is_still_sending()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/held", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await using var body = await reply.Content.ReadAsStreamAsync();
        var first = new byte[5];
        await body.ReadExactlyAsync(first).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("first"u8.ToArray(), first);

        _backend.Release();
        Assert.Equal("last", await new StreamReader(body).ReadToEndAsync());
    }

    [Theory]
    [InlineData(502)]
    [InlineData(504)]
    [InlineData(413)]
    public async Task A_blank_error_from_the_backend_becomes_a_case_file(int status)
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync($"/proxy/blank/{status}");

        Assert.Equal(status, (int)reply.StatusCode);
        Assert.Equal("text/html", reply.Content.Headers.ContentType?.MediaType);
        var page = await reply.Content.ReadAsStringAsync();
        Assert.Contains($"<title>{status} ", page);
        Assert.EndsWith("</html>", page.TrimEnd());
    }

    [Fact]
    public async Task A_blank_503_from_the_backend_is_answered_with_an_appliance()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/blank/503");

        Assert.Equal(418, (int)reply.StatusCode);
        Assert.True(reply.Headers.Contains("X-Appliance"));
        Assert.Contains("<title>418 ", await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unreachable_backend_becomes_a_502_case_file()
    {
        await using var carp = Precinct.Open("http://127.0.0.1:1/");
        using var visitor = carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/anything");

        Assert.Equal(HttpStatusCode.BadGateway, reply.StatusCode);
        Assert.Contains("<title>502 ", await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_error_the_backend_put_into_words_is_left_alone()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/worded/502");

        Assert.Equal(HttpStatusCode.BadGateway, reply.StatusCode);
        Assert.Equal("the backend's own words", await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_blank_404_is_reported_as_a_blank_200()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/blank/404");

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("", await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_error_with_no_case_file_stays_blank()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/proxy/blank/409");

        Assert.Equal(HttpStatusCode.Conflict, reply.StatusCode);
        Assert.Equal("", await reply.Content.ReadAsStringAsync());
    }
}
