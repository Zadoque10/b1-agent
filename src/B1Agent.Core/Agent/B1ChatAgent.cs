using System.Runtime.CompilerServices;
using System.Text.Json;
using B1Agent.Core.Actions;
using B1Agent.Core.Insights;
using Microsoft.Extensions.AI;

namespace B1Agent.Core.Agent;

public sealed record ChatTurn(string Role, string Content);

public sealed record ToolCallInfo(string Name, string Arguments);

/// <param name="PendingActions">Proposals waiting for the user's confirmation (e.g. a sales quotation). Taken from
/// the server-side store, not from the model's text, so the UI always shows exactly what would be created.</param>
public sealed record AgentReply(string Reply, IReadOnlyList<ToolCallInfo> ToolCalls, IReadOnlyList<QuotationProposal> PendingActions)
{
    /// <summary>E-mail drafts, also taken from the tool results rather than the model's text.</summary>
    public IReadOnlyList<CollectionEmail> EmailDrafts { get; init; } = [];
}

/// <summary>One step of an answer while it is being written. Exactly one property is set.</summary>
/// <param name="Text">The next piece of the answer.</param>
/// <param name="ToolCall">A tool the model has just called.</param>
/// <param name="Done">The complete answer, always last.</param>
public sealed record AgentUpdate(string? Text = null, ToolCallInfo? ToolCall = null, AgentReply? Done = null);

/// <summary>
/// One question in, one answer out. The conversation history lives on the client and is sent with every
/// request, so the API stays stateless and can scale horizontally.
///
/// The injected <see cref="IChatClient"/> must have function invocation enabled (see DependencyInjection):
/// it runs the tool-calling loop (model asks for a tool, we run it, the result goes back to the model)
/// until the model produces a final answer.
/// </summary>
public sealed class B1ChatAgent(IChatClient chatClient, B1Tools tools, B1Insights insights, QuotationService quotations)
{
    public const int MaxHistoryTurns = 20;
    public const int MaxMessageLength = 4_000;

    private readonly IList<AITool> _tools = tools.AsAITools();

    public async Task<AgentReply> AskAsync(IReadOnlyList<ChatTurn> history, CancellationToken ct = default)
    {
        var response = await chatClient.GetResponseAsync(Conversation(history), Options, ct);
        return ToReply(response);
    }

    /// <summary>The same answer as <see cref="AskAsync"/>, reported piece by piece while the model writes it.</summary>
    /// <exception cref="ArgumentException">Thrown by this call, before anything is streamed, when the history is invalid.</exception>
    public IAsyncEnumerable<AgentUpdate> AskStreamingAsync(IReadOnlyList<ChatTurn> history, CancellationToken ct = default) =>
        StreamAsync(Conversation(history), ct);

    private async IAsyncEnumerable<AgentUpdate> StreamAsync(List<ChatMessage> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chatClient.GetStreamingResponseAsync(messages, Options, ct))
        {
            updates.Add(update);
            foreach (var content in update.Contents)
            {
                if (content is TextContent { Text.Length: > 0 } text) yield return new AgentUpdate(Text: text.Text);
                else if (content is FunctionCallContent call) yield return new AgentUpdate(ToolCall: Describe(call));
            }
        }

        yield return new AgentUpdate(Done: ToReply(updates.ToChatResponse()));
    }

    private ChatOptions Options => new() { Tools = _tools };

    private List<ChatMessage> Conversation(IReadOnlyList<ChatTurn> history) =>
        [new(ChatRole.System, SystemPrompt.Build(insights.Today)), .. history.TakeLast(MaxHistoryTurns).Select(ToChatMessage)];

    private AgentReply ToReply(ChatResponse response)
    {
        var contents = response.Messages.SelectMany(m => m.Contents).ToList();
        return new AgentReply(response.Text, contents.OfType<FunctionCallContent>().Select(Describe).ToList(), FindProposals(contents))
        {
            EmailDrafts = ResultsOf(B1Tools.CollectionEmailTool, contents).Select(ReadEmail).OfType<CollectionEmail>().ToList()
        };
    }

    private static ToolCallInfo Describe(FunctionCallContent call) =>
        new(call.Name, JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()));

    private IReadOnlyList<QuotationProposal> FindProposals(IReadOnlyList<AIContent> contents) =>
        ResultsOf(B1Tools.PrepareQuotationTool, contents)
            .Select(ReadActionId)
            .OfType<string>()
            .Select(id => quotations.Get(id))
            .Where(state => state is { Status: ActionStatus.Pending })
            .Select(state => state!.Proposal)
            .ToList();

    /// <summary>What a tool returned, for each time it was called and returned data rather than a message.</summary>
    private static IEnumerable<JsonElement> ResultsOf(string tool, IReadOnlyList<AIContent> contents)
    {
        var calls = contents.OfType<FunctionCallContent>().Where(c => c.Name == tool).Select(c => c.CallId).ToHashSet();

        // The result may come back as the original object or as JSON, depending on the pipeline.
        return contents.OfType<FunctionResultContent>()
            .Where(r => calls.Contains(r.CallId) && r.Result is not null)
            .Select(r => r.Result is JsonElement element ? element : JsonSerializer.SerializeToElement(r.Result, JsonSerializerOptions.Web))
            .Where(json => json.ValueKind == JsonValueKind.Object);
    }

    private static CollectionEmail? ReadEmail(JsonElement json) => json.Deserialize<CollectionEmail>(JsonSerializerOptions.Web);

    private static string? ReadActionId(JsonElement json)
    {
        foreach (var property in json.EnumerateObject())
            if (property.Name.Equals("actionId", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        return null;
    }

    // Only user and assistant turns are accepted from the caller. The system prompt is ours alone.
    private static ChatMessage ToChatMessage(ChatTurn turn)
    {
        var role = turn.Role.ToLowerInvariant() switch
        {
            "user" => ChatRole.User,
            "assistant" => ChatRole.Assistant,
            _ => throw new ArgumentException($"Unsupported role '{turn.Role}'. Use 'user' or 'assistant'.")
        };

        var content = turn.Content.Length > MaxMessageLength ? turn.Content[..MaxMessageLength] : turn.Content;
        return new ChatMessage(role, content);
    }
}
