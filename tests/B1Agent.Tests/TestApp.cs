using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace B1Agent.Tests;

/// <summary>
/// The app on demo data with no LLM, whatever this machine is configured for. Outside Development it does not read
/// user secrets, so the tests can never reach a developer's own SAP company or paid API key.
/// </summary>
public sealed class TestApp : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("SapB1:Mode", "Demo");
        builder.UseSetting("Llm:ApiKey", "");
        builder.UseSetting("Llm:Endpoint", "");
    }
}
