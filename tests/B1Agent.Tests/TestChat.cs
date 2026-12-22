using B1Agent.Core.Agent;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace B1Agent.Tests;

/// <summary>The app with a scripted model, driven the way the page drives it.</summary>
internal static class TestChat
{
    public static WebApplicationFactory<Program> AppWith(IChatClient llm) =>
        new TestApp().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddChatClient(llm).UseFunctionInvocation();
            s.AddScoped<B1ChatAgent>();
        }));

    // The session cookie is Secure, so the test client talks https.
    public static HttpClient Browser(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    public static object Ask(string question) => new { messages = new[] { new { role = "user", content = question } } };

    public static ScriptedChatClient QuoteFor(string card) => new(
        ScriptedChatClient.ToolCall(B1Tools.PrepareQuotationTool, new()
        {
            ["cardCode"] = card,
            ["lines"] = new[] { new { itemCode = "C00007", quantity = 10 } }
        }),
        ScriptedChatClient.Text("Ready for your review."));
}
