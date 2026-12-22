using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using B1Agent.Api.Llm;
using B1Agent.Core.Agent;
using Microsoft.Extensions.AI;

namespace B1Agent.Api;

public sealed record ChatRequest(List<ChatTurn> Messages);

/// <summary>
/// The two ways to ask: one JSON answer, or the answer as server-sent events while the model writes it
/// (<c>text</c> and <c>tool</c> events, then a single <c>done</c> with the complete reply, or <c>error</c>).
/// </summary>
internal static class ChatEndpoints
{
    private const string ModelUnavailable = "The language model is not available right now. Try again in a moment.";
    private const string QuotaExceeded = "The language model has reached its usage limit. Try again later.";

    public static void MapChat(this RouteGroupBuilder api)
    {
        api.MapPost("/chat", (ChatRequest request, IServiceProvider services, ILogger<Program> logger, CancellationToken ct) =>
            AnswerAsync(request, services, async agent =>
            {
                try
                {
                    return Results.Ok(await agent.AskAsync(request.Messages, ct));
                }
                catch (Exception ex) when (LlmSetup.IsProviderFailure(ex, ct))
                {
                    logger.LogError(ex, "The language model call failed");
                    return Results.Problem(LlmSetup.IsQuotaExceeded(ex) ? QuotaExceeded : ModelUnavailable, statusCode: StatusCodes.Status502BadGateway);
                }
            })).RequireRateLimiting("chat");

        api.MapPost("/chat/stream", (ChatRequest request, IServiceProvider services, ILogger<Program> logger, CancellationToken ct) =>
            AnswerAsync(request, services, agent =>
                Task.FromResult<IResult>(TypedResults.ServerSentEvents(EventsAsync(agent.AskStreamingAsync(request.Messages, ct), logger, ct)))))
            .RequireRateLimiting("chat");
    }

    private static async Task<IResult> AnswerAsync(ChatRequest request, IServiceProvider services, Func<B1ChatAgent, Task<IResult>> answer)
    {
        if (request.Messages is not { Count: > 0 } || request.Messages.Any(m => m is not { Role: not null, Content: not null }) ||
            !string.Equals(request.Messages[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
            return Results.Problem("Send at least one message, and the last one must have role 'user'.", statusCode: StatusCodes.Status400BadRequest);

        // The agent needs an IChatClient, which is only registered once an LLM is configured.
        if (services.GetService<IChatClient>() is null)
            return Results.Problem(
                "No LLM configured. Set Llm:ApiKey (OpenAI) or Llm:Endpoint (e.g. Ollama at http://localhost:11434/v1). See README.",
                statusCode: StatusCodes.Status503ServiceUnavailable);

        try
        {
            return await answer(services.GetRequiredService<B1ChatAgent>());
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    // Once streaming has begun the status code is already sent, so a failure has to travel as an event.
    private static async IAsyncEnumerable<SseItem<object>> EventsAsync(
        IAsyncEnumerable<AgentUpdate> updates, ILogger logger, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var source = updates.GetAsyncEnumerator(ct);
        while (true)
        {
            object? failure = null;
            try
            {
                if (!await source.MoveNextAsync()) yield break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The answer stopped half way");
                failure = LlmSetup.IsQuotaExceeded(ex)
                    ? new { detail = QuotaExceeded, reason = "quota" }
                    : new { detail = ModelUnavailable, reason = "unavailable" };
            }

            if (failure is not null)
            {
                yield return new SseItem<object>(failure, "error");
                yield break;
            }

            yield return source.Current switch
            {
                { Text: { } text } => new SseItem<object>(new { text }, "text"),
                { ToolCall: { } call } => new SseItem<object>(call, "tool"),
                var last => new SseItem<object>(last.Done!, "done")
            };
        }
    }
}
