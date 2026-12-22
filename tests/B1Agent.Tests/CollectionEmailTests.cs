using B1Agent.Core.Agent;
using B1Agent.Core.Insights;
using B1Agent.Core.SapB1;
using Microsoft.Extensions.AI;

namespace B1Agent.Tests;

public class CollectionEmailTests
{
    private static readonly BusinessPartnerDetail Customer = new("C1", "Contoso", "Customer", 0, 0, 0, null, null, "ap@contoso.example", 1);

    private static DocumentSummary Invoice(int num, int daysOverdue, decimal open, string currency = "USD") =>
        new(num, num, "C1", "Contoso", Demo.Today.AddDays(-daysOverdue - 30), Demo.Today.AddDays(-daysOverdue), open, open, currency, daysOverdue);

    [Fact]
    public void Lists_only_overdue_invoices_with_their_exact_figures()
    {
        var email = CollectionEmails.Draft(Customer, [Invoice(10, 5, 1_234.5m), Invoice(11, 1, 100m), Invoice(12, -3, 999m)], new PolicyOptions())!;

        Assert.Equal("ap@contoso.example", email.To);
        Assert.Equal("2 overdue invoices: USD 1,334.50", email.Subject);
        Assert.Contains("- Invoice 10, due October 3, 2026 (5 days overdue): USD 1,234.50", email.Body);
        Assert.Contains("(1 day overdue)", email.Body);
        Assert.DoesNotContain("999", email.Body);
    }

    [Theory]
    [InlineData(30, "Friendly")]
    [InlineData(31, "Firm")]
    [InlineData(60, "Firm")]
    [InlineData(61, "Final")]
    public void Gets_firmer_at_the_same_thresholds_as_the_credit_check(int daysOverdue, string tone) =>
        Assert.Equal(tone, CollectionEmails.Draft(Customer, [Invoice(1, daysOverdue, 50m)], new PolicyOptions())!.Tone);

    [Fact]
    public void Does_not_add_up_different_currencies() =>
        Assert.Contains("Total overdue: USD 100.00 + EUR 40.00",
            CollectionEmails.Draft(Customer, [Invoice(1, 9, 100m), Invoice(2, 8, 40m, "EUR")], new PolicyOptions())!.Body);

    [Fact]
    public void Nothing_overdue_means_no_email() =>
        Assert.Null(CollectionEmails.Draft(Customer, [Invoice(1, 0, 100m), Invoice(2, 5, 0m)], new PolicyOptions()));

    [Fact]
    public async Task Agent_returns_the_draft_from_the_tool_not_from_the_model()
    {
        var demo = new Demo();
        var llm = new ScriptedChatClient(
            ScriptedChatClient.ToolCall(B1Tools.CollectionEmailTool, new() { ["cardCode"] = "C30000" }),
            ScriptedChatClient.Text("The draft for Microchips is on the card, for USD 1."));
        var agent = new B1ChatAgent(new ChatClientBuilder(llm).UseFunctionInvocation().Build(), demo.Tools, demo.Insights, demo.Quotations);

        var reply = await agent.AskAsync([new ChatTurn("user", "Write a reminder to Microchips")]);

        var expected = (await demo.Insights.DraftCollectionEmailAsync("C30000")).Email;
        Assert.NotNull(expected);
        Assert.Equal(expected, Assert.Single(reply.EmailDrafts));
        Assert.Empty(reply.PendingActions);
    }

    [Fact]
    public async Task Agent_shows_no_card_when_there_is_nothing_to_collect()
    {
        var demo = new Demo();
        var llm = new ScriptedChatClient(
            ScriptedChatClient.ToolCall(B1Tools.CollectionEmailTool, new() { ["cardCode"] = "NOPE" }),
            ScriptedChatClient.Text("I could not find that customer."));
        var agent = new B1ChatAgent(new ChatClientBuilder(llm).UseFunctionInvocation().Build(), demo.Tools, demo.Insights, demo.Quotations);

        Assert.Empty((await agent.AskAsync([new ChatTurn("user", "Remind NOPE")])).EmailDrafts);
    }
}
