// ABOUTME: Covers the pages a visitor lands on: the front door, the dashboard, and the captive portal.
// ABOUTME: Proves links on those pages work and point at the public https address.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Carp.Tests;

public sealed class FrontDeskTests : IAsyncLifetime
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
    public async Task The_front_door_leads_to_the_dashboard()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/");

        Assert.Equal(HttpStatusCode.Found, reply.StatusCode);
        Assert.Equal("/crimes", reply.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_dashboard_is_served_when_running_from_source()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.GetAsync("/crimes");

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("text/html", reply.Content.Headers.ContentType?.MediaType);
        Assert.Contains("new EventSource('/crimes/stream')", await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Every_link_on_the_captive_portal_page_answers()
    {
        using var visitor = _carp.Visitor();
        var page = await visitor.GetStringAsync("/captive/portal");
        var links = Regex.Matches(page, "<a [^>]*href=\"(/[^\"]*)\"").Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.Contains("/captive/api/end", links);
        foreach (var link in links)
        {
            using var reply = await visitor.GetAsync(link);
            Assert.True(reply.IsSuccessStatusCode, $"{link} answered {(int)reply.StatusCode}");
        }
    }

    [Fact]
    public async Task A_device_can_end_its_captive_session()
    {
        using var visitor = _carp.Visitor();

        using var reply = await visitor.PostAsync("/captive/api/end", null);

        Assert.Equal(HttpStatusCode.NoContent, reply.StatusCode);
    }

    [Fact]
    public async Task The_captive_api_gives_the_public_https_address()
    {
        using var visitor = _carp.Visitor();
        visitor.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        visitor.DefaultRequestHeaders.Host = "carp.example";

        using var session = JsonDocument.Parse(await visitor.GetStringAsync("/captive/api/session"));

        Assert.Equal("https://carp.example/captive/portal", session.RootElement.GetProperty("user-portal-url").GetString());
    }
}
