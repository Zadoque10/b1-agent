using System.Net;
using B1Agent.Core.SapB1;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace B1Agent.Tests;

public class ServiceLayerClientTests
{
    private const string LoginOk = """{"SessionId":"abc","Version":"1000190","SessionTimeout":30}""";
    private const string OnePartner = """{"value":[{"CardCode":"C20000","CardName":"Norm Thompson","CardType":"cCustomer"}]}""";

    private static (ServiceLayerClient Client, FakeServiceLayerHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeServiceLayerHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://b1:50000/b1s/v1/") };
        var options = Options.Create(new SapB1Options
        {
            Mode = SapB1Mode.ServiceLayer, BaseUrl = "https://b1:50000/b1s/v1/",
            CompanyDB = "SBODEMOUS", UserName = "manager", Password = "secret", MaxRows = 20
        });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        return (new ServiceLayerClient(http, options, time, NullLogger<ServiceLayerClient>.Instance), handler);
    }

    [Fact]
    public async Task Sends_login_credentials_with_Service_Layer_property_names()
    {
        string? login = null;
        var (client, _) = Create(r =>
        {
            if (r.Method == HttpMethod.Post) { login = r.Content!.ReadAsStringAsync().Result; return FakeServiceLayerHandler.Json(LoginOk); }
            return FakeServiceLayerHandler.Json(OnePartner);
        });

        await client.SearchBusinessPartnersAsync("norm", 5);

        Assert.Equal("""{"CompanyDB":"SBODEMOUS","UserName":"manager","Password":"secret"}""", login);
    }

    [Fact]
    public async Task Logs_in_once_and_reuses_the_session()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json(OnePartner));

        await client.SearchBusinessPartnersAsync("norm", 5);
        await client.SearchBusinessPartnersAsync("norm", 5);

        Assert.Equal(1, handler.Logins);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Logs_in_again_when_the_session_expires_and_retries_the_request()
    {
        var gets = 0;
        var (client, handler) = Create(r =>
        {
            if (r.Method == HttpMethod.Post) return FakeServiceLayerHandler.Json(LoginOk);
            return ++gets == 1
                ? FakeServiceLayerHandler.Json("""{"error":{"code":301,"message":{"value":"Invalid session."}}}""", HttpStatusCode.Unauthorized)
                : FakeServiceLayerHandler.Json(OnePartner);
        });

        var result = await client.SearchBusinessPartnersAsync("norm", 5);

        Assert.Single(result);
        Assert.Equal(2, handler.Logins);
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task Escapes_quotes_so_user_text_cannot_break_out_of_the_OData_filter()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json("""{"value":[]}"""));

        await client.SearchBusinessPartnersAsync("O'Brien') or (1 eq 1", 5);

        var query = Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.Query);
        Assert.Contains("contains(CardName,'O''Brien'') or (1 eq 1')", query);
    }

    [Fact]
    public async Task Caps_row_count_and_asks_Service_Layer_for_a_matching_page_size()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json("""{"value":[]}"""));

        await client.GetOpenInvoicesAsync(null, 500);

        var request = handler.Requests.Last();
        Assert.Contains("$top=20", request.RequestUri!.Query);
        Assert.Equal("odata.maxpagesize=20", string.Join(",", request.Headers.GetValues("Prefer")));
    }

    [Fact]
    public async Task Returns_null_for_unknown_codes()
    {
        var (client, _) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json("""{"error":{"code":-2028,"message":{"value":"No matching records found"}}}""", HttpStatusCode.NotFound));

        Assert.Null(await client.GetBusinessPartnerAsync("NOPE"));
        Assert.Null(await client.GetItemStockAsync("NOPE"));
    }

    [Fact]
    public async Task Surfaces_the_Service_Layer_error_message()
    {
        var (client, _) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json("""{"error":{"code":-304,"message":{"value":"Fail to get DB Credentials from SLD"}}}""", HttpStatusCode.Unauthorized)
            : FakeServiceLayerHandler.Json(OnePartner));

        var ex = await Assert.ThrowsAsync<ServiceLayerException>(() => client.SearchBusinessPartnersAsync("x", 5));
        Assert.Contains("Fail to get DB Credentials from SLD", ex.Message);
        Assert.Equal(401, ex.StatusCode);
    }

    [Fact]
    public async Task Maps_open_invoices_with_balance_and_days_overdue()
    {
        const string invoices = """
            {"value":[{"DocEntry":839,"DocNum":296,"CardCode":"C30000","CardName":"Microchips",
                       "DocDate":"2026-07-05","DocDueDate":"2026-09-28","DocTotal":14200.0,"PaidToDate":2000.0,"DocCurrency":"USD"}]}
            """;
        var (client, handler) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json(invoices));

        var doc = Assert.Single(await client.GetOpenInvoicesAsync("C30000", 10));

        Assert.Equal(12_200m, doc.OpenBalance);
        Assert.Equal(10, doc.DaysOverdue);
        Assert.Contains("CardCode eq 'C30000'", Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.Query));
    }

    [Fact]
    public async Task Scans_follow_nextLink_pages()
    {
        var (client, handler) = Create(r =>
        {
            if (r.Method == HttpMethod.Post) return FakeServiceLayerHandler.Json(LoginOk);
            return r.RequestUri!.Query.Contains("skip=100")
                ? FakeServiceLayerHandler.Json("""{"value":[{"DocEntry":2,"DocNum":2,"CardCode":"C1","CardName":"A","DocDueDate":"2026-10-01","DocTotal":5}]}""")
                : FakeServiceLayerHandler.Json("""{"value":[{"DocEntry":1,"DocNum":1,"CardCode":"C1","CardName":"A","DocDueDate":"2026-10-01","DocTotal":5}],"odata.nextLink":"Invoices?$skip=100"}""");
        });

        var invoices = await client.GetAllOpenInvoicesAsync(null);

        Assert.Equal([1, 2], invoices.Select(i => i.DocNum));
        Assert.Equal("odata.maxpagesize=100", string.Join(",", handler.Requests.Last().Headers.GetValues("Prefer")));
    }

    [Fact]
    public async Task Reads_incoming_supply_with_a_crossjoin_on_open_purchase_order_lines()
    {
        const string rows = """
            {"value":[
              {"PurchaseOrders":{"DocNum":78,"CardName":"Far East","DocDueDate":"2026-10-20"},
               "PurchaseOrders/DocumentLines":{"DocEntry":5,"ItemCode":"A00001","RemainingOpenQuantity":20,"ShipDate":"2026-10-17","WarehouseCode":"01"}},
              {"PurchaseOrders":{"DocNum":77,"CardName":"Acme","DocDueDate":"2026-10-12"},
               "PurchaseOrders/DocumentLines":{"DocEntry":4,"ItemCode":"A00001","RemainingOpenQuantity":40,"ShipDate":"2026-10-13","WarehouseCode":"01"}}
            ]}
            """;
        var (client, handler) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json(rows));

        var supply = await client.GetIncomingSupplyAsync("A00001");

        Assert.Equal([77, 78], supply.Select(s => s.DocNum));
        Assert.Equal(new DateOnly(2026, 10, 13), supply[0].ExpectedDate);
        var url = Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.ToString());
        Assert.Contains("$crossjoin(PurchaseOrders,PurchaseOrders/DocumentLines)", url);
        Assert.Contains("PurchaseOrders/DocumentLines/ItemCode eq 'A00001'", url);
        Assert.Contains("PurchaseOrders/DocumentLines/LineStatus eq 'bost_Open'", url);
    }

    [Fact]
    public async Task Late_orders_filter_on_due_date_before_today()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json("""{"value":[]}"""));

        await client.GetLateSalesOrdersAsync(10);

        Assert.Contains("DocDueDate lt '2026-10-08'", Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.Query));
    }

    [Fact]
    public async Task Creates_a_sales_quotation_with_the_confirmed_prices()
    {
        string? body = null;
        var (client, handler) = Create(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/Login")) return FakeServiceLayerHandler.Json(LoginOk);
            body = r.Content!.ReadAsStringAsync().Result;
            return FakeServiceLayerHandler.Json("""{"DocEntry":901,"DocNum":2045}""", HttpStatusCode.Created);
        });

        var created = await client.CreateSalesQuotationAsync(new QuotationDraft(
            "C20000", new DateOnly(2026, 10, 23), [new QuotationDraftLine("A00001", 3, 450m, "USD")], "ref abc"));

        Assert.Equal(2045, created.DocNum);
        Assert.EndsWith("/Quotations", handler.Requests.Last().RequestUri!.AbsolutePath);
        // Service Layer property names are case-sensitive.
        Assert.Contains("\"DocDueDate\":\"2026-10-23\"", body);
        Assert.Contains("\"DocumentLines\":[{\"ItemCode\":\"A00001\",\"Quantity\":3,\"UnitPrice\":450,\"Currency\":\"USD\"}]", body);
    }

    [Fact]
    public async Task Sales_order_is_posted_as_a_copy_of_the_quotation_lines()
    {
        string? body = null;
        var (client, handler) = Create(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/Login")) return FakeServiceLayerHandler.Json(LoginOk);
            body = r.Content!.ReadAsStringAsync().Result;
            return FakeServiceLayerHandler.Json("""{"DocEntry":91,"DocNum":3001}""", HttpStatusCode.Created);
        });

        var created = await client.CreateSalesOrderAsync(new SalesOrderDraft("C20000", 77, new DateOnly(2026, 10, 23), [new SalesOrderDraftLine(0, 3)], "ref abc"));

        Assert.Equal(3001, created.DocNum);
        Assert.EndsWith("/Orders", handler.Requests.Last().RequestUri!.AbsolutePath);
        Assert.Contains("\"DocDueDate\":\"2026-10-23\"", body);
        Assert.Contains("\"DocumentLines\":[{\"BaseType\":23,\"BaseEntry\":77,\"BaseLine\":0,\"Quantity\":3}]", body);
    }

    private static readonly QuotationDraft Draft = new("C20000", new DateOnly(2026, 10, 23), [new QuotationDraftLine("A00001", 3, 450m, "USD")], "ref abc");

    public static TheoryData<string> AmbiguousAnswers => ["timeout", "dropped", "gateway", "garbage"];

    [Theory, MemberData(nameof(AmbiguousAnswers))]
    public async Task A_quotation_without_a_clear_answer_is_reported_as_unknown_not_as_failed(string answer)
    {
        var (client, _) = Create(r => r.RequestUri!.AbsolutePath.EndsWith("/Login") ? FakeServiceLayerHandler.Json(LoginOk) : answer switch
        {
            "timeout" => throw new TaskCanceledException("timeout"),
            "dropped" => throw new HttpRequestException(HttpRequestError.ResponseEnded),
            "gateway" => FakeServiceLayerHandler.Json("<html>Bad gateway</html>", HttpStatusCode.BadGateway),
            _ => FakeServiceLayerHandler.Json("<html>", HttpStatusCode.Created)
        });

        await Assert.ThrowsAsync<WriteOutcomeUnknownException>(() => client.CreateSalesQuotationAsync(Draft));
    }

    [Fact]
    public async Task A_quotation_SAP_rejects_or_never_received_is_a_plain_failure()
    {
        var (rejecting, _) = Create(r => r.RequestUri!.AbsolutePath.EndsWith("/Login")
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json("""{"error":{"code":-10,"message":{"value":"Item is inactive"}}}""", HttpStatusCode.BadRequest));
        var (unreachable, _) = Create(r => r.RequestUri!.AbsolutePath.EndsWith("/Login")
            ? FakeServiceLayerHandler.Json(LoginOk)
            : throw new HttpRequestException(HttpRequestError.ConnectionError));

        Assert.Equal(400, (await Assert.ThrowsAsync<ServiceLayerException>(() => rejecting.CreateSalesQuotationAsync(Draft))).StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(() => unreachable.CreateSalesQuotationAsync(Draft));
    }

    [Theory]
    [InlineData("""{"error":{"code":-5002,"message":{"lang":"en-us","value":"No permission"}}}""")] // v1
    [InlineData("""{"error":{"code":"-5002","message":"No permission"}}""")]                         // v2 (OData 4)
    public async Task Reads_the_error_text_of_both_API_versions_and_leaves_the_query_out(string body)
    {
        var (client, _) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json(body, HttpStatusCode.Forbidden));

        var ex = await Assert.ThrowsAsync<ServiceLayerException>(() => client.SearchItemsAsync("printer", 5));

        Assert.Equal("Service Layer GET Items failed with 403 Forbidden: No permission", ex.Message);
    }

    [Fact]
    public async Task Timeouts_and_pages_that_are_not_JSON_become_Service_Layer_errors()
    {
        var (slow, _) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : throw new TaskCanceledException());
        var (proxy, _) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json("<html>Sign in</html>"));

        await Assert.ThrowsAsync<ServiceLayerException>(() => slow.SearchItemsAsync("x", 5));
        await Assert.ThrowsAsync<ServiceLayerException>(() => proxy.SearchItemsAsync("x", 5));
    }

    [Fact]
    public async Task Scans_stop_at_an_empty_page_that_links_to_itself()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post
            ? FakeServiceLayerHandler.Json(LoginOk)
            : FakeServiceLayerHandler.Json("""{"value":[],"odata.nextLink":"Invoices?$skip=100"}"""));

        Assert.Empty(await client.GetAllOpenInvoicesAsync(null));
        Assert.Equal(2, handler.Requests.Count); // login + one page
    }

    [Fact]
    public async Task Late_orders_for_the_brief_are_paged_instead_of_capped()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json("""{"value":[]}"""));

        await client.GetAllLateSalesOrdersAsync();

        var query = Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.Query);
        Assert.Contains("DocDueDate lt '2026-10-08'", query);
        Assert.DoesNotContain("$top", query);
    }

    [Fact]
    public async Task Credit_monitoring_includes_customers_with_open_orders_and_no_balance()
    {
        var (client, handler) = Create(r => r.Method == HttpMethod.Post ? FakeServiceLayerHandler.Json(LoginOk) : FakeServiceLayerHandler.Json("""{"value":[]}"""));

        await client.GetCustomersWithExposureAsync();

        Assert.Contains("CardType eq 'cCustomer' and (CurrentAccountBalance gt 0 or OpenOrdersBalance gt 0)",
            Uri.UnescapeDataString(handler.Requests.Last().RequestUri!.Query));
    }
}
