using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using B1Agent.Api.Llm;
using Microsoft.Extensions.AI;

namespace B1Agent.Tests;

public class GeminiTests
{
    private const string Gemini = "https://generativelanguage.googleapis.com/v1beta/openai/";

    private const string SignedCall =
        """{"id":"call_1","index":0,"type":"function","extra_content":{"google":{"thought_signature":"sig-é-1"}},"function":{"name":"lookup","arguments":"{}"}}""";

    private static string Whole(string message, string finish) =>
        $$"""{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"finish_reason":"{{finish}}","message":{{message}}}]}""";

    private static string Chunk(string delta, string finish) =>
        "data: " + $$"""{"id":"x","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"finish_reason":"{{finish}}","delta":{{delta}}}]}""" + "\n\ndata: [DONE]\n\n";

    private static IChatClient Client(ScriptedGemini server, string endpoint = Gemini) =>
        LlmSetup.CreateClient(
                new LlmOptions { Endpoint = endpoint, Model = "m", ApiKey = "k" },
                new HttpClientPipelineTransport(new HttpClient(server)))
            .AsBuilder().UseFunctionInvocation().Build();

    private static ChatOptions Tools => new() { Tools = [AIFunctionFactory.Create(() => "42", "lookup")] };

    private static JsonNode SentCall(ScriptedGemini server, int index = 0) =>
        server.Requests[1]["messages"]!.AsArray().Single(m => m!["tool_calls"] is not null)!["tool_calls"]![index]!;

    private static string? SignatureOf(JsonNode call) => call["extra_content"]?["google"]?["thought_signature"]?.GetValue<string>();

    [Fact]
    public async Task The_signature_of_a_tool_call_goes_back_with_its_result()
    {
        var server = new ScriptedGemini(
            Whole($$"""{"role":"assistant","tool_calls":[{{SignedCall}}]}""", "tool_calls"),
            Whole("""{"role":"assistant","content":"done"}""", "stop"));

        var reply = await Client(server).GetResponseAsync("hi", Tools);

        Assert.Equal("done", reply.Text);
        Assert.Equal("sig-é-1", SignatureOf(SentCall(server)));
    }

    [Fact]
    public async Task The_signature_is_also_kept_when_the_answer_is_streamed()
    {
        var server = new ScriptedGemini(
            Chunk($$"""{"role":"assistant","tool_calls":[{{SignedCall}}]}""", "tool_calls"),
            Chunk("""{"role":"assistant","content":"done"}""", "stop"));

        var text = "";
        await foreach (var update in Client(server).GetStreamingResponseAsync("hi", Tools)) text += update.Text;

        Assert.Equal("done", text);
        Assert.Equal("sig-é-1", SignatureOf(SentCall(server)));
    }

    [Fact]
    public async Task Of_parallel_calls_only_the_signed_one_gets_a_signature()
    {
        const string second = """{"id":"call_2","index":1,"type":"function","function":{"name":"lookup","arguments":"{}"}}""";
        var server = new ScriptedGemini(
            Whole($$"""{"role":"assistant","tool_calls":[{{SignedCall}},{{second}}]}""", "tool_calls"),
            Whole("""{"role":"assistant","content":"done"}""", "stop"));

        await Client(server).GetResponseAsync("hi", Tools);

        Assert.Equal("sig-é-1", SignatureOf(SentCall(server)));
        Assert.Null(SignatureOf(SentCall(server, 1)));
    }

    [Theory]
    [InlineData(Gemini, GeminiThoughtSignatures.Unknown)]
    [InlineData("http://localhost:11434/v1", null)]
    public async Task An_unsigned_call_gets_the_stand_in_for_Gemini_and_nothing_for_other_providers(string endpoint, string? expected)
    {
        var server = new ScriptedGemini(
            Whole("""{"role":"assistant","tool_calls":[{"id":"call_9","type":"function","function":{"name":"lookup","arguments":"{}"}}]}""", "tool_calls"),
            Whole("""{"role":"assistant","content":"done"}""", "stop"));

        await Client(server, endpoint).GetResponseAsync("hi", Tools);

        Assert.Equal(expected, SignatureOf(SentCall(server)));
    }

    [Fact]
    public async Task An_answer_the_provider_cuts_off_is_an_error_and_not_a_short_answer()
    {
        const string cut = """data: {"id":"x","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"The sales quotation for"}}]}""" + "\n\n";
        await using var app = TestChat.AppWith(Client(new ScriptedGemini(cut)));

        var events = await (await TestChat.Browser(app).PostAsJsonAsync("/api/chat/stream", TestChat.Ask("Quote it"))).Content.ReadAsStringAsync();

        Assert.Contains("\"reason\":\"unavailable\"", events);
        Assert.DoesNotContain("event: done", events);
    }

    [Fact]
    public async Task A_used_up_quota_is_reported_as_such()
    {
        await using var app = TestChat.AppWith(Client(new ScriptedGemini()));
        var browser = TestChat.Browser(app);

        var streamed = await (await browser.PostAsJsonAsync("/api/chat/stream", TestChat.Ask("Who is overdue?"))).Content.ReadAsStringAsync();
        var whole = await browser.PostAsJsonAsync("/api/chat", TestChat.Ask("Who is overdue?"));

        Assert.Contains("event: error", streamed);
        Assert.Contains("\"reason\":\"quota\"", streamed);
        Assert.Equal(HttpStatusCode.BadGateway, whole.StatusCode);
        Assert.Contains("usage limit", await whole.Content.ReadAsStringAsync());
    }

    /// <summary>Answers with each reply in turn, then 429 for everything after.</summary>
    private sealed class ScriptedGemini(params string[] replies) : HttpMessageHandler
    {
        public List<JsonNode> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            if (Requests.Count > replies.Length)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("""[{"error":{"code":429}}]""") };

            var reply = replies[Requests.Count - 1];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, reply.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json")
            };
        }
    }
}
