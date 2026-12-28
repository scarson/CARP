// ABOUTME: A real HTTP server on a real port that CARP proxies to during tests.
// ABOUTME: Offers blank errors, sized replies, and replies held open until the test releases them.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Carp.Tests;

public sealed class Backend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Backend(WebApplication app) => _app = app;

    public string Url => _app.Urls.Single() + "/";

    /// <summary>Lets every held reply finish.</summary>
    public void Release() => _released.TrySetResult();

    public static async Task<Backend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var backend = new Backend(app);

        app.Map("/blank/{status:int}", (HttpContext http, int status) =>
        {
            http.Response.StatusCode = status;
            return Task.CompletedTask;
        });

        app.Map("/worded/{status:int}", async (HttpContext http, int status) =>
        {
            http.Response.StatusCode = status;
            await http.Response.WriteAsync("the backend's own words");
        });

        app.Map("/sized/{**path}", async (HttpContext http) =>
        {
            http.Response.ContentLength = 5;
            await http.Response.WriteAsync("sized");
        });

        app.Map("/held", async (HttpContext http) =>
        {
            await http.Response.WriteAsync("first");
            await http.Response.Body.FlushAsync();
            await backend._released.Task.WaitAsync(http.RequestAborted);
            await http.Response.WriteAsync("last");
        });

        app.Map("/echo/headers", (HttpContext http) => http.Response.WriteAsync(
            string.Concat(http.Request.Headers.Select(header => $"{header.Key}: {header.Value}\n"))));

        app.MapPost("/upload", async (HttpContext http) =>
        {
            await http.Request.Body.CopyToAsync(Stream.Null);
            await http.Response.WriteAsync("received");
        });

        await app.StartAsync();
        return backend;
    }

    public async ValueTask DisposeAsync()
    {
        Release();
        await _app.DisposeAsync();
    }
}
