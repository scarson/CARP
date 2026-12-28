// ABOUTME: Runs CARP itself on a real port, with settings a test chooses and its log captured.
// ABOUTME: Requests carry CF-Connecting-IP, as they do when they arrive through a Cloudflare Tunnel.
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Carp.Tests;

public sealed class Precinct : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string> _settings;
    private readonly IPAddress? _peer;

    public ConcurrentQueue<string> Log { get; } = new();

    private Precinct(Dictionary<string, string> settings, IPAddress? peer)
    {
        _settings = settings;
        _peer = peer;
    }

    /// <param name="backendUrl">Where /proxy forwards to.</param>
    /// <param name="settings">Configuration overrides, by colon-separated key.</param>
    /// <param name="peer">Address every connection appears to come from, when not loopback.</param>
    public static Precinct Open(string backendUrl, Dictionary<string, string>? settings = null, IPAddress? peer = null)
    {
        var all = new Dictionary<string, string>(settings ?? [])
        {
            ["ReverseProxy:Clusters:demoCluster:Destinations:destination1:Address"] = backendUrl
        };
        var precinct = new Precinct(all, peer);
        precinct.UseKestrel(0);
        precinct.StartServer();
        return precinct;
    }

    /// <summary>A client whose requests arrive as the visitor at <paramref name="address"/>.</summary>
    public HttpClient Visitor(string address = "198.51.100.1")
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = ClientOptions.BaseAddress
        };
        client.DefaultRequestHeaders.Add("CF-Connecting-IP", address);
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings) builder.UseSetting(key, value);

        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddProvider(new CapturedLog(Log));
        });

        if (_peer is not null)
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new ConnectFrom(_peer)));
    }

    private sealed class ConnectFrom(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, rest) =>
            {
                http.Connection.RemoteIpAddress = peer;
                return rest(http);
            });
            next(app);
        };
    }

    private sealed class CapturedLog(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            lines.Enqueue($"{level}: {format(state, error)} {error}");
        public void Dispose() { }
    }
}
