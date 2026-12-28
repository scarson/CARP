// ABOUTME: Tells visitors apart by network address, for limits and per-visitor state.
// ABOUTME: Restores the visitor's own address when a trusted proxy such as cloudflared reports it.
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;

namespace Carp.Limits;

public static class Visitor
{
    /// <summary>
    /// One key per IPv4 address or IPv6 /64. A household is handed at least a whole
    /// /64, so counting single IPv6 addresses would let one visitor pose as many.
    /// </summary>
    public static string KeyFor(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }

    /// <summary>
    /// Trusts CF-Connecting-IP and X-Forwarded-Proto from loopback and from the
    /// networks listed under "TrustedProxies". Anyone else could simply claim an address.
    /// </summary>
    public static void AddVisitorAddresses(this IServiceCollection services, IConfiguration configuration) =>
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardedForHeaderName = "CF-Connecting-IP";
            foreach (var network in configuration.GetSection("TrustedProxies").Get<string[]>() ?? [])
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        });
}
