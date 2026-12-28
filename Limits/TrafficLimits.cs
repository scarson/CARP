// ABOUTME: Caps on what one visitor, and all visitors together, can ask of the proxy.
// ABOUTME: Read from the "Limits" section of configuration; a refused request gets a 429.
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Model;
using Carp.Endpoints;

namespace Carp.Limits;

public sealed class TrafficLimits
{
    /// <summary>All requests from one visitor.</summary>
    [Range(1, int.MaxValue)] public int RequestsPerMinute { get; set; } = 240;

    [Range(1, int.MaxValue)] public int RequestsInFlightPerVisitor { get; set; } = 20;

    /// <summary>Requests being answered at one time, across all visitors.</summary>
    [Range(1, int.MaxValue)] public int RequestsInFlight { get; set; } = 400;

    /// <summary>Requests from one visitor that go on to a backend.</summary>
    [Range(1, int.MaxValue)] public int ProxiedRequestsPerMinute { get; set; } = 30;

    [Range(1, int.MaxValue)] public int ProxiedRequestsInFlightPerVisitor { get; set; } = 4;

    /// <summary>Requests at a backend at one time, across all visitors.</summary>
    [Range(1, int.MaxValue)] public int ProxiedRequestsInFlight { get; set; } = 32;

    [Range(1, int.MaxValue)] public int LiveFeedsPerVisitor { get; set; } = 4;

    /// <summary>Live feeds open at one time, across all visitors.</summary>
    [Range(1, int.MaxValue)] public int LiveFeeds { get; set; } = 200;

    /// <summary>
    /// How often an idle live feed sends a comment line. Cloudflare closes a
    /// connection that stays silent for about two minutes.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:00.1", "00:01:40", ConvertValueInInvariantCulture = true, ParseLimitsInInvariantCulture = true)]
    public TimeSpan LiveFeedKeepAlive { get; set; } = TimeSpan.FromSeconds(20);

    [Range(1, long.MaxValue)] public long RequestBodyBytes { get; set; } = 1024 * 1024;
}

public static class TrafficLimitsSetup
{
    private const string Everyone = "everyone";
    private const string Exempt = "exempt";

    public static void AddTrafficLimits(this IServiceCollection services)
    {
        services.AddOptions<TrafficLimits>()
            .BindConfiguration("Limits")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<KestrelServerOptions>()
            .Configure<IOptions<TrafficLimits>>((kestrel, limits) =>
                kestrel.Limits.MaxRequestBodySize = limits.Value.RequestBodyBytes);

        // The body limit applies only when an endpoint reads the body. Most here never
        // do, and an unread body waits in memory for as long as the request is open.
        services.Configure<SocketTransportOptions>(transport => transport.MaxReadBufferSize = 64 * 1024);

        services.AddRateLimiter();
        services.AddOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>()
            .Configure<IOptions<TrafficLimits>>((limiter, limits) =>
            {
                limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                limiter.OnRejected = (rejected, _) =>
                {
                    if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
                        rejected.HttpContext.Response.Headers.RetryAfter =
                            Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                    return ValueTask.CompletedTask;
                };
                limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                    PerMinute(_ => true, limits.Value.RequestsPerMinute),
                    AtOnce(_ => true, Visitor.KeyFor, limits.Value.RequestsInFlightPerVisitor),
                    AtOnce(_ => true, _ => Everyone, limits.Value.RequestsInFlight),
                    PerMinute(IsProxied, limits.Value.ProxiedRequestsPerMinute),
                    AtOnce(IsProxied, Visitor.KeyFor, limits.Value.ProxiedRequestsInFlightPerVisitor),
                    AtOnce(IsProxied, _ => Everyone, limits.Value.ProxiedRequestsInFlight),
                    AtOnce(IsLiveFeed, Visitor.KeyFor, limits.Value.LiveFeedsPerVisitor),
                    AtOnce(IsLiveFeed, _ => Everyone, limits.Value.LiveFeeds));
            });
    }

    private static bool IsProxied(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<RouteModel>() is not null;

    private static bool IsLiveFeed(HttpContext http) =>
        http.Request.Path.StartsWithSegments(CrimeEndpoints.LiveFeedPath);

    private static PartitionedRateLimiter<HttpContext> PerMinute(Func<HttpContext, bool> applies, int permits) =>
        PartitionedRateLimiter.Create<HttpContext, string>(http => applies(http)
            ? RateLimitPartition.GetFixedWindowLimiter(Visitor.KeyFor(http), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1)
            })
            : RateLimitPartition.GetNoLimiter(Exempt));

    private static PartitionedRateLimiter<HttpContext> AtOnce(
        Func<HttpContext, bool> applies, Func<HttpContext, string> partition, int permits) =>
        PartitionedRateLimiter.Create<HttpContext, string>(http => applies(http)
            ? RateLimitPartition.GetConcurrencyLimiter(partition(http), _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = permits
            })
            : RateLimitPartition.GetNoLimiter(Exempt));
}
