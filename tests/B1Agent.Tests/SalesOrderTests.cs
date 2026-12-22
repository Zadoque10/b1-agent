using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using B1Agent.Core.Actions;
using B1Agent.Core.SapB1;

namespace B1Agent.Tests;

public class SalesOrderTests
{
    // Pacific Northwest Logistics passes the credit check for a small order.
    private const string GoodCustomer = "C51000";

    private static async Task<(QuotationProposal Quotation, CreatedDocument Created)> CreatedQuotationAsync(Demo demo, string item = "A00001", decimal quantity = 3, string card = GoodCustomer)
    {
        var quotation = await demo.Quotations.PrepareAsync(card, [new(item, quantity)]);
        return (quotation, await demo.Quotations.ConfirmAsync(quotation.ActionId));
    }

    [Fact]
    public async Task An_order_needs_its_own_confirmation_and_refers_to_the_quotation()
    {
        var demo = new Demo();
        var (quotation, created) = await CreatedQuotationAsync(demo);

        var order = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);

        Assert.Equal(ProposalKind.SalesOrder, order.Kind);
        Assert.Equal(created, order.BasedOn);
        Assert.Equal(quotation.Total, order.Total);
        Assert.Equal(Demo.Today, order.DeliveryDate);
        Assert.Empty(demo.Sap.CreatedOrders);

        var orderCreated = await demo.Quotations.ConfirmAsync(order.ActionId);

        var draft = demo.Sap.CreatedOrders[orderCreated.DocNum];
        Assert.Equal(created.DocEntry, draft.QuotationDocEntry);
        Assert.Equal([new SalesOrderDraftLine(0, 3)], draft.Lines);
        Assert.Contains(order.ActionId, draft.Comments);
        Assert.Single(demo.Sap.CreatedQuotations);
    }

    [Fact]
    public async Task One_quotation_becomes_at_most_one_order()
    {
        var demo = new Demo();
        var (quotation, _) = await CreatedQuotationAsync(demo);

        var first = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);
        var second = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);
        Assert.Equal(first.ActionId, second.ActionId);

        await demo.Quotations.ConfirmAsync(first.ActionId);
        var ex = await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(quotation.ActionId));
        Assert.Contains("already created", ex.Message);
        Assert.Single(demo.Sap.CreatedOrders);
    }

    [Fact]
    public async Task A_discarded_order_can_be_prepared_again()
    {
        var demo = new Demo();
        var (quotation, _) = await CreatedQuotationAsync(demo);

        var first = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);
        demo.Quotations.Cancel(first.ActionId);

        Assert.NotEqual(first.ActionId, (await demo.Quotations.PrepareOrderAsync(quotation.ActionId)).ActionId);
    }

    [Fact]
    public async Task When_SAP_does_not_answer_no_second_order_is_offered()
    {
        var demo = new Demo();
        var (quotation, _) = await CreatedQuotationAsync(demo);
        var order = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);
        var silent = demo.As("browser-1", writer: new SilentWriter());

        var confirm = await Assert.ThrowsAsync<ActionException>(() => silent.ConfirmAsync(order.ActionId));
        var again = await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(quotation.ActionId));

        Assert.Contains($"ref {order.ActionId}\" in the sales order remarks", confirm.Message);
        Assert.Equal(confirm.Message, again.Message);
    }

    [Fact]
    public async Task Only_a_created_quotation_can_become_an_order()
    {
        var demo = new Demo();
        var pending = await demo.Quotations.PrepareAsync(GoodCustomer, [new("A00001", 1)]);
        await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(pending.ActionId));

        var (quotation, _) = await CreatedQuotationAsync(demo);
        var order = await demo.Quotations.PrepareOrderAsync(quotation.ActionId);
        await demo.Quotations.ConfirmAsync(order.ActionId);
        await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(order.ActionId));
    }

    [Fact]
    public async Task Another_session_or_company_cannot_order_from_the_quotation()
    {
        var demo = new Demo();
        var (quotation, _) = await CreatedQuotationAsync(demo);

        await Assert.ThrowsAsync<ActionException>(() => demo.As("browser-2").PrepareOrderAsync(quotation.ActionId));
        await Assert.ThrowsAsync<ActionException>(() => demo.As("browser-1", sourceId: "conn:other").PrepareOrderAsync(quotation.ActionId));
    }

    [Fact]
    public async Task A_customer_blocked_by_the_credit_check_can_be_quoted_but_not_ordered_for()
    {
        var demo = new Demo();
        var (quotation, _) = await CreatedQuotationAsync(demo, card: "C30000"); // over its limit

        var ex = await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(quotation.ActionId));
        Assert.Contains("Credit check: Block.", ex.Message);
    }

    [Fact]
    public async Task The_delivery_date_waits_for_incoming_stock_and_is_never_invented()
    {
        var demo = new Demo();
        var (arriving, _) = await CreatedQuotationAsync(demo, "A00005", 5);    // none available, 20 on a purchase order
        var (uncovered, _) = await CreatedQuotationAsync(demo, "A00005", 21); // one more than stock and purchase orders

        var order = await demo.Quotations.PrepareOrderAsync(arriving.ActionId);
        Assert.True(order.DeliveryDate > Demo.Today);

        var ex = await Assert.ThrowsAsync<ActionException>(() => demo.Quotations.PrepareOrderAsync(uncovered.ActionId));
        Assert.Contains("no delivery date", ex.Message);
    }

    [Fact]
    public async Task Order_endpoint_prepares_and_a_second_click_on_confirm_is_refused()
    {
        await using var app = TestChat.AppWith(TestChat.QuoteFor(GoodCustomer));
        var browser = TestChat.Browser(app);
        var chat = await browser.PostAsJsonAsync("/api/chat", TestChat.Ask("Quote 10 C00007"));
        var quotation = (await chat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingActions")[0].GetProperty("actionId").GetString();

        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/api/actions/{quotation}/order", null)).StatusCode); // not created yet
        (await browser.PostAsync($"/api/actions/{quotation}/confirm", null)).EnsureSuccessStatusCode();

        var order = await (await browser.PostAsync($"/api/actions/{quotation}/order", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("SalesOrder", order.GetProperty("kind").GetString());
        var id = order.GetProperty("actionId").GetString();

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/api/actions/{id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/api/actions/{id}/confirm", null)).StatusCode);
    }

    private sealed class SilentWriter : ISapB1Writer
    {
        public Task<CreatedDocument> CreateSalesQuotationAsync(QuotationDraft draft, CancellationToken ct = default) => throw new WriteOutcomeUnknownException("timeout");
        public Task<CreatedDocument> CreateSalesOrderAsync(SalesOrderDraft draft, CancellationToken ct = default) => throw new WriteOutcomeUnknownException("timeout");
    }
}
