using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

namespace B1Agent.Api.Llm;

/// <summary>
/// Gemini signs its tool calls and answers 400 when the signature does not come back with the tool's result.
/// The OpenAI client drops fields it does not know, so this policy remembers each signature as the response
/// goes by and puts it back on the next request.
/// </summary>
public sealed class GeminiThoughtSignatures : PipelinePolicy
{
    /// <summary>Google's documented stand-in for a call whose signature is not available.</summary>
    public const string Unknown = "skip_thought_signature_validator";

    // A signature is only needed until its question is answered.
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly MemoryCache _signatures = new(new MemoryCacheOptions());

    public static bool IsNeededFor(Uri? endpoint) => endpoint?.Host == "generativelanguage.googleapis.com";

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        if (message.Request.Content is { } content)
        {
            using var body = new MemoryStream();
            content.WriteTo(body, message.CancellationToken);
            message.Request.Content = Sign(body);
        }
        ProcessNext(message, pipeline, currentIndex);
        Watch(message);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        if (message.Request.Content is { } content)
        {
            using var body = new MemoryStream();
            await content.WriteToAsync(body, message.CancellationToken);
            message.Request.Content = Sign(body);
        }
        await ProcessNextAsync(message, pipeline, currentIndex);
        Watch(message);
    }

    private BinaryContent Sign(MemoryStream body)
    {
        var request = JsonNode.Parse(body.ToArray())!;
        foreach (var message in request["messages"]?.AsArray() ?? [])
        {
            if (message?["tool_calls"] is not JsonArray { Count: > 0 } calls) continue;

            var signed = false;
            foreach (var call in calls)
                if (call?["id"]?.GetValue<string>() is { } id && _signatures.TryGetValue(id, out string? signature))
                {
                    Attach(call, signature!);
                    signed = true;
                }

            // With parallel calls only the first one carries a signature.
            if (!signed) Attach(calls[0]!, Unknown);
        }
        return BinaryContent.Create(BinaryData.FromString(request.ToJsonString()));
    }

    private static void Attach(JsonNode call, string signature) =>
        call["extra_content"] = new JsonObject { ["google"] = new JsonObject { ["thought_signature"] = signature } };

    private void Watch(PipelineMessage message)
    {
        if (message.Response is not { IsError: false } response) return;
        if (message.BufferResponse) Remember(response.Content.ToString());
        else if (response.ContentStream is { } stream) response.ContentStream = new LineWatcher(stream, line =>
        {
            if (line.StartsWith("data:", StringComparison.Ordinal)) Remember(line[5..]);
        });
    }

    private void Remember(string json)
    {
        if (!json.Contains("thought_signature", StringComparison.Ordinal)) return;
        try
        {
            foreach (var choice in JsonNode.Parse(json)?["choices"]?.AsArray() ?? [])
                foreach (var call in (choice?["delta"] ?? choice?["message"])?["tool_calls"]?.AsArray() ?? [])
                    if (call?["id"]?.GetValue<string>() is { } id &&
                        call["extra_content"]?["google"]?["thought_signature"]?.GetValue<string>() is { } signature)
                        _signatures.Set(id, signature, Lifetime);
        }
        catch (JsonException)
        {
            // Not ours to report: the OpenAI client reads the same bytes and fails with a better message.
        }
    }

    /// <summary>Passes a stream through untouched and reports each complete line of it.</summary>
    private sealed class LineWatcher(Stream inner, Action<string> onLine) : Stream
    {
        private readonly List<byte> _line = [];

        private int Seen(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                if (b != (byte)'\n') { _line.Add(b); continue; }
                onLine(Encoding.UTF8.GetString([.. _line]));
                _line.Clear();
            }
            return bytes.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Seen(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            return Seen(buffer.Span[..read]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
