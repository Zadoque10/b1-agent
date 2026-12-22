using B1Agent.Core.SapB1;

namespace B1Agent.Core.Connections;

/// <summary>
/// Stands in for a visitor's Service Layer after its idle connection was closed. Every call explains what happened.
/// Falling back to the demo company instead would show its figures as if they were the visitor's own.
/// </summary>
internal sealed class ClosedSapClient(ConnectionInfo info) : ISapB1Client, ISapB1Writer
{
    private Task<T> Closed<T>() => Task.FromException<T>(new ServiceLayerException(
        $"The connection to {info.CompanyDB} was closed after a period without use. Disconnect and connect again to continue."));

    public Task<IReadOnlyList<BusinessPartnerSummary>> SearchBusinessPartnersAsync(string query, int top, CancellationToken ct = default) => Closed<IReadOnlyList<BusinessPartnerSummary>>();
    public Task<BusinessPartnerDetail?> GetBusinessPartnerAsync(string cardCode, CancellationToken ct = default) => Closed<BusinessPartnerDetail?>();
    public Task<IReadOnlyList<ItemSummary>> SearchItemsAsync(string query, int top, CancellationToken ct = default) => Closed<IReadOnlyList<ItemSummary>>();
    public Task<ItemStock?> GetItemStockAsync(string itemCode, CancellationToken ct = default) => Closed<ItemStock?>();
    public Task<IReadOnlyList<DocumentSummary>> GetOpenSalesOrdersAsync(string? cardCode, int top, CancellationToken ct = default) => Closed<IReadOnlyList<DocumentSummary>>();
    public Task<IReadOnlyList<DocumentSummary>> GetOpenInvoicesAsync(string? cardCode, int top, CancellationToken ct = default) => Closed<IReadOnlyList<DocumentSummary>>();
    public Task<IReadOnlyList<DocumentSummary>> GetAllOpenInvoicesAsync(string? cardCode, CancellationToken ct = default) => Closed<IReadOnlyList<DocumentSummary>>();
    public Task<IReadOnlyList<DocumentSummary>> GetLateSalesOrdersAsync(int top, CancellationToken ct = default) => Closed<IReadOnlyList<DocumentSummary>>();
    public Task<IReadOnlyList<DocumentSummary>> GetAllLateSalesOrdersAsync(CancellationToken ct = default) => Closed<IReadOnlyList<DocumentSummary>>();
    public Task<IReadOnlyList<IncomingSupply>> GetIncomingSupplyAsync(string itemCode, CancellationToken ct = default) => Closed<IReadOnlyList<IncomingSupply>>();
    public Task<IReadOnlyList<ItemStockLevel>> GetStockLevelsAsync(CancellationToken ct = default) => Closed<IReadOnlyList<ItemStockLevel>>();
    public Task<ItemPricing?> GetItemPricingAsync(string itemCode, CancellationToken ct = default) => Closed<ItemPricing?>();
    public Task<IReadOnlyList<BusinessPartnerDetail>> GetCustomersWithExposureAsync(CancellationToken ct = default) => Closed<IReadOnlyList<BusinessPartnerDetail>>();
    public Task<CreatedDocument> CreateSalesQuotationAsync(QuotationDraft draft, CancellationToken ct = default) => Closed<CreatedDocument>();
    public Task<CreatedDocument> CreateSalesOrderAsync(SalesOrderDraft draft, CancellationToken ct = default) => Closed<CreatedDocument>();
}
