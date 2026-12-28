using Carp.Crimes;
using Carp.Ledger;
using Microsoft.AspNetCore.Http.Features;

namespace Carp.ErrorPages;

/// <summary>
/// Routes a status code to the appropriate ICrimeErrorPage and renders it.
/// </summary>
public sealed class ErrorPageRouter
{
    private readonly Dictionary<int, ICrimeErrorPage> _pages;
    private readonly CrimeLedger _ledger;

    public ErrorPageRouter(IEnumerable<ICrimeErrorPage> pages, CrimeLedger ledger)
    {
        _pages = pages.ToDictionary(p => p.StatusCode);
        _ledger = ledger;
    }

    public bool CanHandle(int statusCode) => _pages.ContainsKey(statusCode);

    public Task RenderAsync(int statusCode, HttpContext http, Dictionary<string, string>? detail = null)
    {
        if (!_pages.TryGetValue(statusCode, out var page))
            return Task.CompletedTask;

        // Only this request's own crimes. Someone else's belong to someone else.
        var related = _ledger.CommittedOn(http.TraceIdentifier);

        var ctx = new ErrorPageContext
        {
            Http = http,
            StatusCode = statusCode,
            CaseNumber = CrimeId.Generate(),
            At = DateTimeOffset.UtcNow,
            RelatedCrimes = related,
            Detail = detail ?? new Dictionary<string, string>()
        };
        return page.RenderAsync(ctx);
    }
}

/// <summary>
/// Catches non-2xx responses with empty bodies (the YARP default for proxy
/// errors) and replaces them with a rendered case file. This is the magic
/// that turns a 502 from a blank page into a monologue.
/// </summary>
public sealed class CrimeErrorPageMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ErrorPageRouter _router;

    public CrimeErrorPageMiddleware(RequestDelegate next, ErrorPageRouter router)
    {
        _next = next;
        _router = router;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Let the request flow normally first. We need to know what status the
        // proxy or downstream code chose, and whether anything was written.
        var originalBody = context.Response.Body;
        var body = new WatchedBody(originalBody, () => _router.CanHandle(context.Response.StatusCode));
        context.Response.Body = body;

        try
        {
            await _next(context);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        // Decision time. If the response body has content, the application or
        // upstream rendered something — leave it alone. If the body is empty
        // and the status is a "boring" error code we know how to handle, take over.
        var status = context.Response.StatusCode;

        if (!body.HasContent && _router.CanHandle(status) && !context.Response.HasStarted)
        {
            // Clear the suppressed (empty) body and any content-length carryover.
            context.Response.Headers.ContentLength = null;
            context.Response.Headers.Remove("Content-Type");
            await _router.RenderAsync(status, context, BuildDetail(context, status));
        }
    }

    private static Dictionary<string, string> BuildDetail(HttpContext http, int status)
    {
        var d = new Dictionary<string, string>();

        // YARP populates IForwarderErrorFeature when it fails to forward. We look it up
        // by name to avoid a hard compile-time dependency in this file — the project
        // references YARP, but the middleware can stand alone for non-proxy errors too.
        foreach (var feature in http.Features)
        {
            var typeName = feature.Key.FullName ?? "";
            if (typeName.Contains("IForwarderErrorFeature", StringComparison.Ordinal))
            {
                var f = feature.Value;
                if (f is not null)
                {
                    var errorProp = f.GetType().GetProperty("Error");
                    if (errorProp?.GetValue(f) is { } err)
                        d["error_kind"] = err.ToString() ?? "unknown";
                    var exProp = f.GetType().GetProperty("Exception");
                    if (exProp?.GetValue(f) is Exception ex)
                        d["exception"] = ex.GetType().Name;
                }
                break;
            }
        }

        if (http.Request.Headers.TryGetValue("Host", out var host))
            d["host"] = host.ToString();

        if (http.Request.ContentLength is { } sent
            && http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize is { } limit
            && sent > limit)
        {
            d["body_bytes"] = sent.ToString();
            d["limit_bytes"] = limit.ToString();
        }
        return d;
    }
}

/// <summary>
/// Passes a response straight through to the client and notes whether it had any
/// content. While a response is blank and has a case file waiting, flushes are
/// held back: a flush would send the blank response before the page could replace it.
/// </summary>
internal sealed class WatchedBody(Stream client, Func<bool> hasCaseFile) : Stream
{
    public bool HasContent { get; private set; }

    private bool HoldFlush => !HasContent && hasCaseFile();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return;
        HasContent = true;
        await client.WriteAsync(buffer, ct);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count == 0) return;
        HasContent = true;
        client.Write(buffer, offset, count);
    }

    public override Task FlushAsync(CancellationToken ct) => HoldFlush ? Task.CompletedTask : client.FlushAsync(ct);

    public override void Flush()
    {
        if (!HoldFlush) client.Flush();
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

public static class ErrorPageEndpoints
{
    /// <summary>
    /// Maps direct-access endpoints for each error page so you can curl them:
    /// /418, /502, /503, /504, /413, /421. Each accepts ?backend=&amp;waited_ms=
    /// query params to populate evidence.
    /// </summary>
    public static void MapErrorPageEndpoints(this IEndpointRouteBuilder app)
    {
        int[] codes = { 418, 502, 503, 504, 413, 421 };
        foreach (var code in codes)
        {
            var captured = code;
            app.MapGet($"/{captured}", async (HttpContext http, ErrorPageRouter router) =>
            {
                var detail = http.Request.Query
                    .ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
                await router.RenderAsync(captured, http, detail);
            });
        }
    }
}
