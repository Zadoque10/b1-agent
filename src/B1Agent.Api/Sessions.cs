using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using B1Agent.Core.Connections;
using Microsoft.AspNetCore.HttpOverrides;

namespace B1Agent.Api;

/// <summary>
/// An anonymous browser session: a random id in an HttpOnly cookie. It scopes customer Service Layer connections
/// and quotation proposals to the browser that created them. It is not authentication.
/// </summary>
public sealed class CookieSessionKey(IHttpContextAccessor accessor) : ISapSessionKey
{
    public const string CookieName = "b1agent.sid";
    private const string ItemKey = "b1agent.sid";

    public string? Current => accessor.HttpContext?.Items[ItemKey] as string;

    /// <summary>
    /// Reads the session cookie, or issues one. The page itself issues it: the page calls several endpoints at once,
    /// and if each of them answered with a new id, the last answer would replace a session already in use.
    /// </summary>
    public static async Task Middleware(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.Value is "/" or "/index.html")
        {
            var id = context.Request.Cookies[CookieName];
            if (id is not { Length: 43 })
            {
                id = Base64Url(RandomNumberGenerator.GetBytes(32));
                context.Response.Cookies.Append(CookieName, id, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.Strict,
                    IsEssential = true,
                    Path = "/"
                });
            }
            context.Items[ItemKey] = id;
        }
        await next();
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public static class ClientAddress
{
    /// <summary>
    /// Behind the Cloudflare tunnel the socket peer is cloudflared on this machine, and the visitor's address is in
    /// CF-Connecting-IP. The header is believed only when it comes from loopback (the middleware's default): from
    /// anyone else it would let a visitor choose their own rate limit partition.
    /// </summary>
    public static readonly ForwardedHeadersOptions TunnelHeaders = new()
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor,
        ForwardedForHeaderName = "CF-Connecting-IP"
    };

    /// <summary>One rate limit partition per visitor. An IPv6 customer gets a whole /64, so that counts as one.</summary>
    public static string PartitionOf(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8))
            : address.ToString();
    }
}
