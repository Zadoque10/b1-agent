using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace B1Agent.Core.SapB1;

/// <summary>
/// SAP Business One Service Layer client.
///
/// Session handling: Service Layer authenticates with POST /Login and then tracks the session through the
/// B1SESSION (and, behind the load balancer, ROUTEID) cookies. The HttpClient passed in must therefore use a
/// handler with a CookieContainer, and this class must be a singleton so the session is reused across requests.
/// When a session expires (HTTP 401) the client logs in again once and retries the request.
/// </summary>
public sealed class ServiceLayerClient : ISapB1Client, ISapB1Writer, IAsyncDisposable
{
    // Reading is case-insensitive. Writing keeps .NET's PascalCase, because Service Layer property names
    // (CardCode, DocumentLines, CompanyDB...) are case-sensitive.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.General) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly HttpClient _http;
    private readonly SapB1Options _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ServiceLayerClient> _logger;
    private readonly SemaphoreSlim _loginLock = new(1, 1);

    private const string PartnerDetailFields =
        "CardCode,CardName,CardType,CurrentAccountBalance,CreditLimit,OpenOrdersBalance,Phone1,EmailAddress,PriceListNum";
    private const string DocumentFields = "DocEntry,DocNum,CardCode,CardName,DocDate,DocDueDate,DocTotal,PaidToDate,DocCurrency";
    private const int ScanPageSize = 100;

    // Incremented on every successful login. Lets concurrent requests that all hit a 401 trigger only one re-login.
    private int _sessionVersion;

    private readonly bool _ownsHttpClient;

    public ServiceLayerClient(HttpClient http, IOptions<SapB1Options> options, TimeProvider time, ILogger<ServiceLayerClient> logger, bool ownsHttpClient = false)
    {
        _http = http;
        _ownsHttpClient = ownsHttpClient;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<IReadOnlyList<BusinessPartnerSummary>> SearchBusinessPartnersAsync(string query, int top, CancellationToken ct = default)
    {
        var term = ODataQuery.Literal(query.Trim());
        var url = ODataQuery.Build("BusinessPartners",
            select: "CardCode,CardName,CardType",
            filter: $"contains(CardName,{term}) or contains(CardCode,{term})",
            orderBy: "CardName",
            top: Clamp(top));

        var result = await GetAsync<SlCollection<SlBusinessPartner>>(url, ct);
        return result!.Value.Select(SlMapper.ToSummary).ToList();
    }

    public async Task<BusinessPartnerDetail?> GetBusinessPartnerAsync(string cardCode, CancellationToken ct = default)
    {
        var url = ODataQuery.Key("BusinessPartners", cardCode.Trim()) +
                  "?$select=" + PartnerDetailFields;

        var bp = await GetAsync<SlBusinessPartner>(url, ct, notFoundIsNull: true);
        return bp is null ? null : SlMapper.ToDetail(bp);
    }

    public async Task<IReadOnlyList<ItemSummary>> SearchItemsAsync(string query, int top, CancellationToken ct = default)
    {
        var term = ODataQuery.Literal(query.Trim());
        var url = ODataQuery.Build("Items",
            select: "ItemCode,ItemName,QuantityOnStock",
            filter: $"contains(ItemName,{term}) or contains(ItemCode,{term})",
            orderBy: "ItemCode",
            top: Clamp(top));

        var result = await GetAsync<SlCollection<SlItem>>(url, ct);
        return result!.Value.Select(i => new ItemSummary(i.ItemCode, i.ItemName, i.QuantityOnStock ?? 0m)).ToList();
    }

    public async Task<ItemStock?> GetItemStockAsync(string itemCode, CancellationToken ct = default)
    {
        var url = ODataQuery.Key("Items", itemCode.Trim()) + "?$select=ItemCode,ItemName,ItemWarehouseInfoCollection";

        var item = await GetAsync<SlItem>(url, ct, notFoundIsNull: true);
        return item is null ? null : SlMapper.ToStock(item);
    }

    public Task<IReadOnlyList<DocumentSummary>> GetOpenSalesOrdersAsync(string? cardCode, int top, CancellationToken ct = default) =>
        GetOpenDocumentsAsync("Orders", cardCode, top, ct);

    public Task<IReadOnlyList<DocumentSummary>> GetOpenInvoicesAsync(string? cardCode, int top, CancellationToken ct = default) =>
        GetOpenDocumentsAsync("Invoices", cardCode, top, ct);

    private async Task<IReadOnlyList<DocumentSummary>> GetOpenDocumentsAsync(string resource, string? cardCode, int top, CancellationToken ct)
    {
        var filter = "DocumentStatus eq 'bost_Open'";
        if (!string.IsNullOrWhiteSpace(cardCode))
            filter += " and CardCode eq " + ODataQuery.Literal(cardCode.Trim());

        var url = ODataQuery.Build(resource,
            select: DocumentFields,
            filter: filter,
            orderBy: "DocDueDate asc",
            top: Clamp(top));

        var today = Today();
        var result = await GetAsync<SlCollection<SlDocument>>(url, ct);
        return result!.Value.Select(d => SlMapper.ToDocument(d, today)).ToList();
    }


    // ---------------------------------------------------------------- scans used by the insights

    public async Task<IReadOnlyList<DocumentSummary>> GetAllOpenInvoicesAsync(string? cardCode, CancellationToken ct = default)
    {
        var filter = "DocumentStatus eq 'bost_Open'";
        if (!string.IsNullOrWhiteSpace(cardCode))
            filter += " and CardCode eq " + ODataQuery.Literal(cardCode.Trim());

        var url = ODataQuery.Build("Invoices", select: DocumentFields, filter: filter, orderBy: "DocDueDate asc");
        var today = Today();
        return (await ScanAsync<SlDocument>(url, ct)).Select(d => SlMapper.ToDocument(d, today)).ToList();
    }

    public async Task<IReadOnlyList<DocumentSummary>> GetLateSalesOrdersAsync(int top, CancellationToken ct = default)
    {
        var today = Today();
        var result = await GetAsync<SlCollection<SlDocument>>(LateOrdersUrl(today, Clamp(top)), ct);
        return result!.Value.Select(d => SlMapper.ToDocument(d, today)).ToList();
    }

    public async Task<IReadOnlyList<DocumentSummary>> GetAllLateSalesOrdersAsync(CancellationToken ct = default)
    {
        var today = Today();
        return (await ScanAsync<SlDocument>(LateOrdersUrl(today, top: null), ct)).Select(d => SlMapper.ToDocument(d, today)).ToList();
    }

    private static string LateOrdersUrl(DateOnly today, int? top) => ODataQuery.Build("Orders",
        select: DocumentFields,
        filter: $"DocumentStatus eq 'bost_Open' and DocDueDate lt {ODataQuery.Literal(SlMapper.FormatDate(today))}",
        orderBy: "DocDueDate asc",
        top: top);

    // Header and lines in one round trip with $crossjoin, so we read only the open lines for this item.
    public async Task<IReadOnlyList<IncomingSupply>> GetIncomingSupplyAsync(string itemCode, CancellationToken ct = default)
    {
        var expand = "PurchaseOrders($select=DocNum,CardName,DocDueDate)," +
                     "PurchaseOrders/DocumentLines($select=DocEntry,ItemCode,RemainingOpenQuantity,ShipDate,WarehouseCode)";
        var filter = "PurchaseOrders/DocEntry eq PurchaseOrders/DocumentLines/DocEntry" +
                     " and PurchaseOrders/DocumentStatus eq 'bost_Open'" +
                     " and PurchaseOrders/DocumentLines/LineStatus eq 'bost_Open'" +
                     " and PurchaseOrders/DocumentLines/ItemCode eq " + ODataQuery.Literal(itemCode.Trim());

        var url = "$crossjoin(PurchaseOrders,PurchaseOrders/DocumentLines)" +
                  "?$expand=" + Uri.EscapeDataString(expand) + "&$filter=" + Uri.EscapeDataString(filter);

        return (await ScanAsync<SlPurchaseOrderLineRow>(url, ct))
            .Select(SlMapper.ToSupply)
            .Where(s => s.Quantity > 0)
            .OrderBy(s => s.ExpectedDate)
            .ToList();
    }

    public async Task<IReadOnlyList<ItemStockLevel>> GetStockLevelsAsync(CancellationToken ct = default)
    {
        var url = ODataQuery.Build("Items",
            select: "ItemCode,ItemName,ItemWarehouseInfoCollection",
            filter: "InventoryItem eq 'tYES' and Valid eq 'tYES'",
            orderBy: "ItemCode");

        return (await ScanAsync<SlItem>(url, ct)).SelectMany(SlMapper.ToStockLevels).ToList();
    }

    public async Task<ItemPricing?> GetItemPricingAsync(string itemCode, CancellationToken ct = default)
    {
        var url = ODataQuery.Key("Items", itemCode.Trim()) + "?$select=ItemCode,ItemName,ItemPrices";
        var item = await GetAsync<SlItem>(url, ct, notFoundIsNull: true);
        return item is null ? null : SlMapper.ToPricing(item);
    }

    public async Task<IReadOnlyList<BusinessPartnerDetail>> GetCustomersWithExposureAsync(CancellationToken ct = default)
    {
        var url = ODataQuery.Build("BusinessPartners",
            select: PartnerDetailFields,
            filter: "CardType eq 'cCustomer' and (CurrentAccountBalance gt 0 or OpenOrdersBalance gt 0)",
            orderBy: "CardCode");

        return (await ScanAsync<SlBusinessPartner>(url, ct)).Select(SlMapper.ToDetail).ToList();
    }

    // ---------------------------------------------------------------- the one write

    public Task<CreatedDocument> CreateSalesQuotationAsync(QuotationDraft draft, CancellationToken ct = default) =>
        CreateDocumentAsync("Quotations", "sales quotation", draft.CardCode, new
        {
            draft.CardCode,
            DocDueDate = SlMapper.FormatDate(draft.ValidUntil),
            draft.Comments,
            // Without its currency, SAP would read the price in the customer's default one.
            DocumentLines = draft.Lines.Select(l => new { l.ItemCode, l.Quantity, l.UnitPrice, Currency = string.IsNullOrEmpty(l.Currency) ? null : l.Currency }).ToList()
        }, ct);

    public Task<CreatedDocument> CreateSalesOrderAsync(SalesOrderDraft draft, CancellationToken ct = default) =>
        CreateDocumentAsync("Orders", "sales order", draft.CardCode, new
        {
            draft.CardCode,
            DocDueDate = SlMapper.FormatDate(draft.DeliveryDate),
            draft.Comments,
            // Referring to the quotation lines makes SAP copy item, price and currency from them and close the quotation,
            // the same as "Copy To > Sales Order" in the B1 client.
            DocumentLines = draft.Lines.Select(l => new { BaseType = QuotationObjectType, BaseEntry = draft.QuotationDocEntry, BaseLine = l.QuotationLine, l.Quantity }).ToList()
        }, ct);

    /// <summary>SAP's object code for sales quotations, used when a document is based on one.</summary>
    private const int QuotationObjectType = 23;

    private async Task<CreatedDocument> CreateDocumentAsync(string resource, string kind, string cardCode, object body, CancellationToken ct)
    {
        // Log in first, so that a login problem is reported as what it is: nothing was sent yet.
        await EnsureSessionAsync(ct);

        SlCreated created;
        try
        {
            created = (await SendAsync<SlCreated>(() => new HttpRequestMessage(HttpMethod.Post, resource)
            {
                Content = JsonContent.Create(body, options: WriteJson)
            }, $"POST {resource}", notFoundIsNull: false, ct))!;
        }
        catch (Exception ex) when (!IsRefusal(ex))
        {
            _logger.LogError(ex, "No usable answer to POST {Resource} for {CardCode}; the {Kind} may exist", resource, cardCode, kind);
            throw new WriteOutcomeUnknownException($"SAP Business One did not confirm whether the {kind} was created.", ex);
        }

        _logger.LogInformation("Created {Kind} {DocNum} for {CardCode}", kind, created.DocNum, cardCode);
        return new CreatedDocument(created.DocEntry, created.DocNum);
    }

    /// <summary>True when the failure proves SAP did not create the document: it said no, or was never reached.</summary>
    private static bool IsRefusal(Exception ex) => ex switch
    {
        ServiceLayerException { StatusCode: >= 400 and < 500 } => true,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError } => true,
        _ => false
    };

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    // ---------------------------------------------------------------- connection lifecycle

    /// <summary>Logs in and reads one business partner, proving the credentials and read authorizations work.</summary>
    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        await RenewSessionAsync(Volatile.Read(ref _sessionVersion), ct);
        await GetAsync<SlCollection<SlBusinessPartner>>("BusinessPartners?$select=CardCode&$top=1", ct);
    }

    /// <summary>Ends the Service Layer session (frees the B1 license) and releases the HTTP connection.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _sessionVersion) > 0)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var _ = await _http.PostAsync("Logout", content: null, cts.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "Service Layer logout failed; the session will time out on its own");
            }
        }
        if (_ownsHttpClient) _http.Dispose();
    }

    private int Clamp(int top) => Math.Clamp(top, 1, _options.MaxRows);

    // ---------------------------------------------------------------- HTTP + session

    private Task<T?> GetAsync<T>(string relativeUrl, CancellationToken ct, bool notFoundIsNull = false, int? pageSize = null) where T : class =>
        SendAsync<T>(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
            // Without this, Service Layer pages at 20 rows regardless of $top.
            request.Headers.TryAddWithoutValidation("Prefer", $"odata.maxpagesize={pageSize ?? _options.MaxRows}");
            return request;
        }, "GET " + relativeUrl.Split('?')[0], notFoundIsNull, ct); // the query is noise in an error message

    /// <summary>Follows nextLink pages until the collection ends or MaxScanRows is reached.</summary>
    private async Task<List<T>> ScanAsync<T>(string relativeUrl, CancellationToken ct)
    {
        var rows = new List<T>();
        string? next = relativeUrl;
        while (next is not null && rows.Count < _options.MaxScanRows)
        {
            var page = await GetAsync<SlCollection<T>>(next, ct, pageSize: ScanPageSize);
            rows.AddRange(page!.Value);
            // An empty page ends the scan even if it links to another one, or a faulty server could keep us here forever.
            next = page.Value.Count == 0 ? null : page.NextLink;
        }

        if (next is not null)
            _logger.LogWarning("Stopped reading {Url} at {Rows} rows (SapB1:MaxScanRows)", relativeUrl, rows.Count);

        return rows.Count > _options.MaxScanRows ? rows[.._options.MaxScanRows] : rows;
    }

    // Requests are built by a factory because an HttpRequestMessage cannot be sent twice (we may retry after re-login).
    private async Task<T?> SendAsync<T>(Func<HttpRequestMessage> createRequest, string operation, bool notFoundIsNull, CancellationToken ct) where T : class
    {
        var version = await EnsureSessionAsync(ct);

        using (var first = await SendOnceAsync(createRequest(), ct))
        {
            if (first.StatusCode != HttpStatusCode.Unauthorized)
                return await ReadAsync<T>(first, operation, notFoundIsNull, ct);
        }

        _logger.LogInformation("Service Layer session expired, logging in again");
        await RenewSessionAsync(version, ct);

        using var retry = await SendOnceAsync(createRequest(), ct);
        return await ReadAsync<T>(retry, operation, notFoundIsNull, ct);
    }

    // HttpClient reports its own timeout as a cancellation, which callers would mistake for the user leaving.
    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceLayerException("Service Layer did not answer in time.", inner: ex);
        }
    }

    // Not JSON, or in an encoding we cannot read: typically a proxy or login page instead of Service Layer.
    private static bool IsUnreadable(Exception ex) => ex is JsonException or NotSupportedException or InvalidOperationException;

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, string operation, bool notFoundIsNull, CancellationToken ct) where T : class
    {
        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
            throw await ToExceptionAsync(response, operation, ct);

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                   ?? throw new ServiceLayerException($"Empty response from Service Layer for {operation}");
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw new ServiceLayerException($"The response to {operation} is not valid Service Layer JSON.", inner: ex);
        }
    }

    private async Task<int> EnsureSessionAsync(CancellationToken ct)
    {
        var version = Volatile.Read(ref _sessionVersion);
        if (version > 0) return version;

        await RenewSessionAsync(0, ct);
        return Volatile.Read(ref _sessionVersion);
    }

    private async Task RenewSessionAsync(int expiredVersion, CancellationToken ct)
    {
        await _loginLock.WaitAsync(ct);
        try
        {
            // Another request already logged in again while we were waiting.
            if (_sessionVersion != expiredVersion) return;

            var body = new { _options.CompanyDB, _options.UserName, _options.Password };
            using var response = await SendOnceAsync(
                new HttpRequestMessage(HttpMethod.Post, "Login") { Content = JsonContent.Create(body, options: WriteJson) }, ct);
            if (!response.IsSuccessStatusCode)
                throw await ToExceptionAsync(response, "Login", ct);

            _sessionVersion++;
            _logger.LogInformation("Logged in to Service Layer company {CompanyDB}", _options.CompanyDB);
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private static async Task<ServiceLayerException> ToExceptionAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        string? detail = null;
        try
        {
            var error = await response.Content.ReadFromJsonAsync<SlError>(Json, ct);
            detail = error?.Error?.Text;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            // Not a Service Layer error body (proxy page, empty body...). Fall back to the status code.
        }

        var message = $"Service Layer {operation} failed with {(int)response.StatusCode} {response.ReasonPhrase}";
        if (!string.IsNullOrWhiteSpace(detail)) message += $": {detail}";
        return new ServiceLayerException(message, (int)response.StatusCode);
    }
}
