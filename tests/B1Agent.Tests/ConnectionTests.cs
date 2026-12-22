using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using B1Agent.Api;
using B1Agent.Core.Connections;
using B1Agent.Core.SapB1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace B1Agent.Tests;

public class ConnectionTests
{
    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.20.0.5", false)]
    [InlineData("192.168.18.21", false)]
    [InlineData("169.254.169.254", false)]   // cloud metadata endpoint
    [InlineData("100.70.155.122", false)]    // CGNAT / Tailscale
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::10.0.0.1", false)]        // deprecated IPv4-compatible
    [InlineData("64:ff9b::a00:1", false)]    // NAT64 of 10.0.0.1
    [InlineData("2002:a00:1::", false)]      // 6to4 of 10.0.0.1
    [InlineData("2001:0:a00:1::", false)]    // Teredo
    [InlineData("172.32.0.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("200.147.3.157", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Only_public_addresses_are_allowed(string address, bool expected) =>
        Assert.Equal(expected, NetworkGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("https://b1.example.com:50000", "https://b1.example.com:50000/b1s/v1/")]
    [InlineData("b1.example.com:50000/b1s/v1", "https://b1.example.com:50000/b1s/v1/")]
    [InlineData("https://b1.example.com:50000/b1s/v2/", "https://b1.example.com:50000/b1s/v2/")]
    public void Normalises_the_Service_Layer_address(string input, string expected) =>
        Assert.Equal(expected, ServiceLayerConnections.NormaliseBaseUrl(input).ToString());

    [Theory]
    [InlineData("http://b1.example.com:50000/b1s/v1")]
    [InlineData("https://user:pass@b1.example.com:50000/b1s/v1")]
    [InlineData("https://b1.example.com:50000/admin")]
    [InlineData("https://b1.example.com:50000/b1s/v1?x=1")]
    public void Rejects_addresses_that_are_not_a_Service_Layer_root(string input) =>
        Assert.Throws<ConnectionException>(() => ServiceLayerConnections.NormaliseBaseUrl(input));

    private static HttpClient Browser(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    [Fact]
    public async Task Connecting_to_a_private_address_is_refused_before_any_login()
    {
        await using var app = new TestApp();
        var response = await Browser(app).PostAsJsonAsync("/api/connection", new
        {
            baseUrl = "https://127.0.0.1:50000/b1s/v1", companyDB = "SBODEMOUS", userName = "manager", password = "x"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("private or reserved", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_new_session_starts_on_demo_data()
    {
        await using var app = new TestApp();
        var view = await Browser(app).GetFromJsonAsync<JsonElement>("/api/connection");

        Assert.Equal("Demo", view.GetProperty("kind").GetString());
        Assert.True(view.GetProperty("connectionsEnabled").GetBoolean());
    }

    [Fact]
    public async Task Session_cookie_is_HttpOnly_Secure_and_SameSite_strict()
    {
        await using var app = new TestApp();
        var response = await Browser(app).GetAsync("/api/health");

        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("b1agent.sid="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- lifetime of visitor connections

    private static readonly ConnectRequest Request = new("https://b1.example.com:50000", "SBODEMOUS", "manager", "secret");

    private static FakeServiceLayerHandler ServiceLayer(Task? loginGate = null) => new(r =>
    {
        if (r.RequestUri!.AbsolutePath.EndsWith("/Login")) loginGate?.Wait(TimeSpan.FromSeconds(10));
        return FakeServiceLayerHandler.Json("""{"value":[]}""");
    });

    private static int Logouts(FakeServiceLayerHandler handler) => handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/Logout"));

    private static ServiceLayerConnections Connections(FakeTimeProvider time, Func<HttpMessageHandler> handler, int max = 50) =>
        new(Options.Create(new ConnectionOptions { IdleMinutes = 30, MaxConnections = max }), Options.Create(new SapB1Options()), time, NullLoggerFactory.Instance)
        {
            HttpClientFactory = settings => new HttpClient(handler()) { BaseAddress = new Uri(settings.BaseUrl!) }
        };

    [Fact]
    public async Task An_idle_connection_is_logged_out_even_if_nobody_else_connects()
    {
        var time = new FakeTimeProvider(Demo.Now);
        var sap = ServiceLayer();
        await using var connections = Connections(time, () => sap);
        await connections.ConnectAsync("browser-1", Request);

        time.Advance(TimeSpan.FromMinutes(20));
        Assert.NotNull(connections.Get("browser-1")); // using it restarts the idle period
        time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(0, Logouts(sap));

        time.Advance(TimeSpan.FromMinutes(12));

        Assert.Equal(1, Logouts(sap));
        Assert.Null(connections.Get("browser-1"));
    }

    [Fact]
    public async Task Two_simultaneous_connects_from_one_browser_leave_one_session_open()
    {
        var gate = new TaskCompletionSource();
        var handlers = new ConcurrentBag<FakeServiceLayerHandler>();
        await using var connections = Connections(new FakeTimeProvider(Demo.Now), () =>
        {
            var handler = ServiceLayer(gate.Task);
            handlers.Add(handler);
            return handler;
        });

        var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() => connections.ConnectAsync("browser-1", Request))).ToArray();
        SpinWait.SpinUntil(() => handlers.Count == 2, TimeSpan.FromSeconds(5));
        gate.SetResult();
        await Task.WhenAll(attempts);

        Assert.Equal(2, handlers.Count);
        Assert.Equal(1, handlers.Sum(Logouts));
    }

    [Fact]
    public async Task Simultaneous_connects_cannot_exceed_the_connection_limit()
    {
        var gate = new TaskCompletionSource();
        var started = 0;
        await using var connections = Connections(new FakeTimeProvider(Demo.Now), () =>
        {
            Interlocked.Increment(ref started);
            return ServiceLayer(gate.Task);
        }, max: 1);

        var attempts = Enumerable.Range(0, 2).Select(i => Task.Run(() => connections.ConnectAsync($"browser-{i}", Request))).ToArray();
        SpinWait.SpinUntil(() => Volatile.Read(ref started) == 2, TimeSpan.FromSeconds(5));
        gate.SetResult();
        await Assert.ThrowsAsync<ConnectionException>(() => Task.WhenAll(attempts));

        Assert.True(attempts[0].IsCompletedSuccessfully != attempts[1].IsCompletedSuccessfully);
    }

    [Fact]
    public async Task After_the_idle_time_a_visitor_is_told_and_never_sees_demo_data_as_their_own()
    {
        var time = new FakeTimeProvider(Demo.Now);
        await using var app = new TestApp().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(time);
            s.AddSingleton(_ => Connections(time, () => ServiceLayer()));
        }));
        var browser = Browser(app);
        (await browser.PostAsJsonAsync("/api/connection", Request)).EnsureSuccessStatusCode();
        (await browser.GetAsync("/api/brief")).EnsureSuccessStatusCode();

        time.Advance(TimeSpan.FromMinutes(45));

        var brief = await browser.GetAsync("/api/brief");
        Assert.Equal(HttpStatusCode.BadGateway, brief.StatusCode);
        Assert.Contains("SBODEMOUS was closed", await brief.Content.ReadAsStringAsync());
        var view = await browser.GetFromJsonAsync<JsonElement>("/api/connection");
        Assert.Equal("Customer", view.GetProperty("kind").GetString());
        Assert.True(view.GetProperty("closed").GetBoolean());

        await browser.DeleteAsync("/api/connection");
        Assert.Equal("Demo", (await browser.GetFromJsonAsync<JsonElement>("/api/connection")).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task The_page_issues_the_session_so_that_its_parallel_calls_share_it()
    {
        await using var app = new TestApp();
        var browser = Browser(app);

        var page = await browser.GetAsync("/");
        var api = await browser.GetAsync("/api/health");

        Assert.Contains("path=/;", page.Headers.GetValues("Set-Cookie").Single());
        Assert.False(api.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Pages_carry_a_policy_that_blocks_injected_script_and_framing()
    {
        await using var app = new TestApp();
        var policy = (await Browser(app).GetAsync("/")).Headers.GetValues("Content-Security-Policy").Single();

        Assert.Contains("script-src 'self';", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
    }

    // ---------------------------------------------------------------- rate limiting

    [Theory]
    [InlineData("127.0.0.1", HttpStatusCode.BadRequest)]            // cloudflared: every visitor has their own limit
    [InlineData("203.0.113.9", HttpStatusCode.TooManyRequests)]     // a direct caller cannot invent addresses
    public async Task The_visitor_address_header_is_believed_only_from_the_local_tunnel(string peer, HttpStatusCode expected)
    {
        await using var app = new TestApp().WithWebHostBuilder(b =>
        {
            b.UseSetting("RateLimits:ConnectPerMinute", "1");
            b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter>(new PeerAddress(IPAddress.Parse(peer))));
        });
        var browser = Browser(app);

        var last = HttpStatusCode.OK;
        foreach (var visitor in new[] { "198.51.100.1", "198.51.100.2" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/connection") { Content = JsonContent.Create(new { baseUrl = "" }) };
            request.Headers.Add("CF-Connecting-IP", visitor);
            last = (await browser.SendAsync(request)).StatusCode;
        }

        Assert.Equal(expected, last);
    }

    [Fact]
    public void An_IPv6_visitor_cannot_get_a_new_limit_by_changing_address_within_their_network()
    {
        static string Of(string address) => ClientAddress.PartitionOf(IPAddress.Parse(address));

        Assert.Equal(Of("2606:4700:1:2::1"), Of("2606:4700:1:2:ffff::9"));
        Assert.NotEqual(Of("2606:4700:1:2::1"), Of("2606:4700:1:3::1"));
        Assert.Equal("8.8.8.8", Of("::ffff:8.8.8.8"));
    }

    /// <summary>TestServer has no sockets, so this sets the address the connection appears to come from.</summary>
    private sealed class PeerAddress(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = address;
                return following(context);
            });
            next(app);
        };
    }
}
