using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace B1Agent.Api.Llm;

/// <summary>
/// A provider that drops the connection half way leaves a stream that ends normally but never says it finished.
/// Without this check, "The sales quotation for" would be shown as the whole answer.
/// </summary>
public sealed class CompleteAnswersOnly(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var finished = false;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            finished |= update.FinishReason is not null;
            yield return update;
        }

        if (!finished) throw new HttpRequestException("The language model stopped before finishing its answer.");
    }
}
