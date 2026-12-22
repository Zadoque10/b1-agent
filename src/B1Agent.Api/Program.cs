using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using B1Agent.Api;
using B1Agent.Api.Llm;
using B1Agent.Core;
using B1Agent.Core.Actions;
using B1Agent.Core.Agent;
using B1Agent.Core.Connections;
using B1Agent.Core.Insights;
using B1Agent.Core.SapB1;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ISapSessionKey, CookieSessionKey>();
builder.Services.AddB1Agent(builder.Configuration);
builder.Services.AddLlm(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// A public deployment pays for every LLM call and opens outbound connections on request, so both are rate limited per visitor.
var limits = builder.Configuration.GetSection("RateLimits");
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("chat", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientAddress.PartitionOf(ctx.Connection.RemoteIpAddress), _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = limits.GetValue("ChatPerMinute", 15), Window = TimeSpan.FromMinutes(1)
    }));
    o.AddPolicy("connect", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientAddress.PartitionOf(ctx.Connection.RemoteIpAddress), _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = limits.GetValue("ConnectPerMinute", 5), Window = TimeSpan.FromMinutes(1)
    }));
});

// A conversation is a few kilobytes. Kestrel's default would accept 30 MB from anyone.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1024 * 1024);

var app = builder.Build();

app.UseExceptionHandler();
app.UseForwardedHeaders(ClientAddress.TunnelHeaders);
app.Use(SecurityHeaders.Middleware);
app.Use(CookieSessionKey.Middleware);
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();

var api = app.MapGroup("/api");

api.MapGet("/health", (SapDataSource source, LlmOptions llm) => Results.Ok(new
{
    status = "ok",
    sapMode = source.Kind,
    sapLabel = source.Label,
    llmConfigured = llm.IsConfigured,
    model = llm.IsConfigured ? llm.Model : null
}));

api.MapGet("/tools", (B1Tools tools) =>
    tools.AsAITools().Select(t => new { t.Name, t.Description }));

api.MapPost("/chat", async (ChatRequest request, IServiceProvider services, ILogger<Program> logger, CancellationToken ct) =>
{
    if (request.Messages is not { Count: > 0 } || request.Messages.Any(m => m is not { Role: not null, Content: not null }) || !string.Equals(request.Messages[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
        return Results.Problem("Send at least one message, and the last one must have role 'user'.", statusCode: 400);

    // The agent needs an IChatClient, which is only registered once an LLM is configured.
    if (services.GetService<IChatClient>() is null)
        return Results.Problem(
            "No LLM configured. Set Llm:ApiKey (OpenAI) or Llm:Endpoint (e.g. Ollama at http://localhost:11434/v1). See README.",
            statusCode: 503);

    try
    {
        var agent = services.GetRequiredService<B1ChatAgent>();
        return Results.Ok(await agent.AskAsync(request.Messages, ct));
    }
    catch (ArgumentException ex)
    {
        return Results.Problem(ex.Message, statusCode: 400);
    }
    catch (Exception ex) when (LlmSetup.IsProviderFailure(ex, ct))
    {
        logger.LogError(ex, "The language model call failed");
        return Results.Problem("The language model is not available right now. Try again in a moment.", statusCode: 502);
    }
}).RequireRateLimiting("chat");

// Deterministic overview: no LLM involved, so it works even before a model is configured.
api.MapGet("/brief", (B1Insights insights, CancellationToken ct) =>
    SapResults.From(async () => Results.Ok(await insights.GetDailyBriefAsync(ct))));

// ---- The session's data source: demo data by default, or the visitor's own Service Layer.
var connection = api.MapGroup("/connection");

connection.MapGet("", (SapDataSource source, ServiceLayerConnections connections) => DataSourceView.Of(source, connections.Enabled));

connection.MapPost("", async (ConnectRequest request, ISapSessionKey session, ServiceLayerConnections connections, CancellationToken ct) =>
{
    try
    {
        var info = await connections.ConnectAsync(session.Current!, request, ct);
        return Results.Ok(new DataSourceView("Customer", $"{info.CompanyDB} on {info.Host}", info.WritesAllowed, info.Host, info.CompanyDB, true));
    }
    catch (ConnectionException ex)
    {
        return Results.Problem(ex.Message, statusCode: 400);
    }
}).RequireRateLimiting("connect");

connection.MapDelete("", async (ISapSessionKey session, ServiceLayerConnections connections) =>
{
    await connections.DisconnectAsync(session.Current!);
    return Results.NoContent();
});

// ---- Human confirmation for proposals the agent prepared. These are the only endpoints that write to SAP,
// ---- and no LLM tool can call them: a person has to click Confirm in the UI.
var actions = api.MapGroup("/actions");

actions.MapGet("/{id}", (string id, QuotationService quotations) =>
    quotations.Get(id) is { } state ? Results.Ok(state) : Results.NotFound());

actions.MapPost("/{id}/confirm", (string id, QuotationService quotations, CancellationToken ct) => SapResults.From(async () =>
{
    var created = await quotations.ConfirmAsync(id, ct);
    return Results.Ok(new { status = "Confirmed", created.DocEntry, created.DocNum });
}));

actions.MapPost("/{id}/cancel", (string id, QuotationService quotations) =>
    SapResults.From(() => Task.FromResult(Results.Ok(quotations.Cancel(id)))));

app.Run();

public sealed record ChatRequest(List<ChatTurn> Messages);

public sealed record DataSourceView(string Kind, string Label, bool WritesAllowed, string? Host, string? CompanyDB, bool ConnectionsEnabled, bool Closed = false)
{
    public static DataSourceView Of(SapDataSource s, bool enabled) =>
        new(s.Kind, s.Label, s.WritesAllowed, s.Connection?.Host, s.Connection?.CompanyDB, enabled, s.IsClosed);
}

// Exposed for WebApplicationFactory in integration tests.
public partial class Program;
