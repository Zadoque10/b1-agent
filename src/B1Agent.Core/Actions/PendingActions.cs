using System.Collections.Concurrent;
using B1Agent.Core.Connections;
using B1Agent.Core.Insights;
using B1Agent.Core.SapB1;
using Microsoft.Extensions.Options;

namespace B1Agent.Core.Actions;

public sealed record QuotationProposalLine(
    string ItemCode,
    string ItemName,
    decimal Quantity,
    decimal UnitPrice,
    string Currency,
    decimal LineTotal,
    int PriceList,
    decimal AvailableNow,
    bool CanShipNow,
    DateOnly? FullQuantityDate);

public enum ProposalKind { SalesQuotation, SalesOrder }

/// <summary>
/// A sales document that was prepared but not created: a quotation the agent proposed, or the order that follows a
/// created quotation. It only reaches SAP when a person confirms it through the API; the model has no tool for that.
/// </summary>
/// <param name="BasedOn">For an order: the quotation it is copied from.</param>
/// <param name="DeliveryDate">For an order: the first date on which every line can ship.</param>
public sealed record QuotationProposal(
    string ActionId,
    string CardCode,
    string CardName,
    DateOnly ValidUntil,
    IReadOnlyList<QuotationProposalLine> Lines,
    decimal Total,
    string Currency,
    string CreditVerdict,
    IReadOnlyList<string> CreditReasons,
    DateTimeOffset ExpiresAt,
    string Target,
    bool WritesAllowed,
    ProposalKind Kind = ProposalKind.SalesQuotation,
    CreatedDocument? BasedOn = null,
    DateOnly? DeliveryDate = null);

/// <summary><c>Unknown</c>: it was sent to SAP but no answer came back, so it may exist and must not be sent again.</summary>
public enum ActionStatus { Pending, Confirmed, Cancelled, Expired, Unknown }

public sealed record ActionState(QuotationProposal Proposal, ActionStatus Status, CreatedDocument? Created)
{
    /// <summary>The browser session that prepared it. Only that session can confirm or cancel it.</summary>
    internal string Owner { get; init; } = "";

    /// <summary>The SAP company it was priced against. It can only be created in that same company.</summary>
    internal string SourceId { get; init; } = "";

    /// <summary>For a created quotation: the order proposal prepared from it.</summary>
    internal string? OrderActionId { get; init; }
}

public sealed class ActionException(string message) : Exception(message);

/// <summary>
/// In-memory store of proposals waiting for confirmation. Good enough for a single instance; a deployment with
/// several instances would keep these in Redis or a database table.
/// </summary>
public sealed class PendingActionStore(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, ActionState> _actions = new();
    private readonly Lock _gate = new();

    public void Add(QuotationProposal proposal, string owner, string sourceId)
    {
        PurgeExpired();
        _actions[proposal.ActionId] = new ActionState(proposal, ActionStatus.Pending, null) { Owner = owner, SourceId = sourceId };
    }

    /// <summary>
    /// Stores an order proposal, allowing a single live one per quotation: a second click returns the first proposal,
    /// and a quotation that already became an order cannot become another.
    /// </summary>
    public QuotationProposal AddOrder(string quotationActionId, QuotationProposal order, string owner, string sourceId)
    {
        lock (_gate)
        {
            var quotation = Get(quotationActionId, owner) ?? throw new ActionException("This quotation is no longer available here. Create the order from it in SAP B1.");
            if (quotation.OrderActionId is { } existingId && Get(existingId, owner) is { } existing)
            {
                if (existing.Status == ActionStatus.Pending) return existing.Proposal;
                if (existing.Status == ActionStatus.Unknown) throw new ActionException(QuotationService.CheckSapFirst(existing.Proposal));
                if (existing.Status == ActionStatus.Confirmed) throw new ActionException("A sales order was already created from this quotation.");
            }

            Add(order, owner, sourceId);
            _actions[quotationActionId] = quotation with { OrderActionId = order.ActionId };
            return order;
        }
    }

    /// <returns>The proposal, or null when it does not exist or belongs to another session.</returns>
    public ActionState? Get(string actionId, string owner)
    {
        if (!_actions.TryGetValue(actionId, out var state) || state.Owner != owner) return null;
        return state.Status == ActionStatus.Pending && state.Proposal.ExpiresAt <= time.GetUtcNow()
            ? state with { Status = ActionStatus.Expired }
            : state;
    }

    /// <summary>
    /// Moves a pending proposal to "in progress" exactly once, so a double click cannot create two documents.
    /// The caller must then call <see cref="Complete"/>, <see cref="Release"/> or <see cref="MarkUnknown"/>.
    /// </summary>
    public QuotationProposal Claim(string actionId, string owner, string sourceId)
    {
        lock (_gate)
        {
            var state = Get(actionId, owner) ?? throw new ActionException("This proposal does not exist. Ask the assistant to prepare it again.");
            if (state.SourceId != sourceId)
                throw new ActionException("This proposal was prepared against a different SAP company. Ask the assistant to prepare it again.");
            EnsurePending(state);

            _actions[actionId] = state with { Status = ActionStatus.Confirmed };
            return state.Proposal;
        }
    }

    public void Complete(string actionId, CreatedDocument created) =>
        _actions.AddOrUpdate(actionId, _ => throw new ActionException("Unknown proposal."), (_, s) => s with { Created = created });

    /// <summary>Puts a claimed proposal back to pending, e.g. when SAP rejected the document.</summary>
    public void Release(string actionId) =>
        _actions.AddOrUpdate(actionId, _ => throw new ActionException("Unknown proposal."), (_, s) => s with { Status = ActionStatus.Pending });

    /// <summary>Closes a claimed proposal whose write got no answer, so it cannot be sent a second time.</summary>
    public void MarkUnknown(string actionId) =>
        _actions.AddOrUpdate(actionId, _ => throw new ActionException("Unknown proposal."), (_, s) => s with { Status = ActionStatus.Unknown });

    public ActionState Cancel(string actionId, string owner)
    {
        lock (_gate)
        {
            var state = Get(actionId, owner) ?? throw new ActionException("This proposal does not exist.");
            EnsurePending(state);
            return _actions[actionId] = state with { Status = ActionStatus.Cancelled };
        }
    }

    private static void EnsurePending(ActionState state)
    {
        if (state.Status == ActionStatus.Pending) return;
        throw new ActionException(state.Status == ActionStatus.Unknown
            ? QuotationService.CheckSapFirst(state.Proposal)
            : $"This proposal is already {state.Status.ToString().ToLowerInvariant()}.");
    }

    private void PurgeExpired()
    {
        var cutoff = time.GetUtcNow().AddHours(-6);
        foreach (var (id, state) in _actions)
            if (state.Proposal.ExpiresAt < cutoff) _actions.TryRemove(id, out _);
    }
}

public sealed record QuotationLineRequest(string ItemCode, decimal Quantity);

/// <summary>Builds quotation and order proposals (read-only) and, on human confirmation, creates them in SAP.</summary>
public sealed class QuotationService(
    SapDataSource source,
    B1Insights insights,
    PendingActionStore store,
    ISapSessionKey session,
    IOptions<PolicyOptions> policy,
    TimeProvider time)
{
    public const int MaxLines = 20;

    private string Owner => session.Current ?? "default";

    public async Task<QuotationProposal> PrepareAsync(string cardCode, IReadOnlyList<QuotationLineRequest> requested, CancellationToken ct = default)
    {
        if (requested.Count == 0) throw new ActionException("A quotation needs at least one item.");
        if (requested.Count > MaxLines) throw new ActionException($"A quotation can have at most {MaxLines} lines here.");
        if (requested.Any(l => l.Quantity <= 0)) throw new ActionException("Quantities must be greater than zero.");

        var bp = await source.Reader.GetBusinessPartnerAsync(cardCode, ct)
                 ?? throw new ActionException($"No business partner with code '{cardCode}'.");
        if (bp.Type == "Supplier")
            throw new ActionException($"{bp.CardName} is a supplier. Sales quotations are for customers and leads.");

        var lines = new List<QuotationProposalLine>();
        foreach (var r in requested)
        {
            var price = await insights.GetPriceAsync(r.ItemCode, bp.CardCode, ct)
                        ?? throw new ActionException($"Item '{r.ItemCode}' does not exist or has no price.");
            // Two lines for the same item share its stock.
            var promised = lines.Where(l => l.ItemCode == price.ItemCode).Sum(l => l.Quantity);
            var availability = await insights.CheckAvailabilityAsync(price.ItemCode, promised + r.Quantity, null, ct);

            lines.Add(new QuotationProposalLine(
                price.ItemCode, price.ItemName, r.Quantity, price.Price, price.Currency,
                Math.Round(price.Price * r.Quantity, 2, MidpointRounding.AwayFromZero), price.PriceList,
                availability?.AvailableNow ?? 0, availability?.CanShipNow ?? false, availability?.FullQuantityDate));
        }

        var currencies = lines.Select(l => l.Currency).Distinct().ToList();
        if (currencies.Count > 1)
            throw new ActionException($"These items are priced in different currencies ({string.Join(", ", currencies)}). Prepare one quotation per currency.");

        var total = lines.Sum(l => l.LineTotal);
        var credit = await insights.CheckCreditAsync(bp.CardCode, total, ct);

        var proposal = new QuotationProposal(
            ActionId: NewActionId(),
            bp.CardCode, bp.CardName,
            insights.Today.AddDays(policy.Value.QuotationValidityDays),
            lines, total, lines[0].Currency,
            credit?.Verdict ?? "Unknown", credit?.Reasons ?? [],
            time.GetUtcNow().AddMinutes(policy.Value.ProposalLifetimeMinutes),
            source.Label,
            source.WritesAllowed);

        store.Add(proposal, Owner, source.Id);
        return proposal;
    }

    /// <summary>
    /// Prepares the sales order for a quotation created here. Stock and credit are checked again, because an order
    /// commits both and either may have changed. Called by the API when a person asks for it; creates nothing.
    /// </summary>
    public async Task<QuotationProposal> PrepareOrderAsync(string quotationActionId, CancellationToken ct = default)
    {
        var state = store.Get(quotationActionId, Owner)
                    ?? throw new ActionException("This quotation is no longer available here. Create the order from it in SAP B1.");
        if (state.SourceId != source.Id)
            throw new ActionException("This quotation belongs to a different SAP company.");
        var quotation = state.Proposal;
        if (quotation.Kind != ProposalKind.SalesQuotation || state.Status != ActionStatus.Confirmed || state.Created is not { } created)
            throw new ActionException("Only a quotation that was created in SAP can become a sales order.");

        var credit = await insights.CheckCreditAsync(quotation.CardCode, quotation.Total, ct);
        if (credit?.Verdict == nameof(CreditVerdict.Block))
            throw new ActionException($"Credit check: Block. {string.Join(" ", credit.Reasons)} Release the customer's credit in SAP B1 before ordering.");

        var lines = new List<QuotationProposalLine>();
        foreach (var line in quotation.Lines)
        {
            var promised = lines.Where(l => l.ItemCode == line.ItemCode).Sum(l => l.Quantity);
            var availability = await insights.CheckAvailabilityAsync(line.ItemCode, promised + line.Quantity, null, ct);
            if (availability is not { FullQuantityDate: not null })
                throw new ActionException($"{line.ItemName} ({line.ItemCode}): stock and open purchase orders do not cover {promised + line.Quantity:0.##} units, so there is no delivery date to promise. Order more stock first.");
            lines.Add(line with { AvailableNow = availability.AvailableNow, CanShipNow = availability.CanShipNow, FullQuantityDate = availability.FullQuantityDate });
        }

        var order = quotation with
        {
            ActionId = NewActionId(),
            Kind = ProposalKind.SalesOrder,
            BasedOn = created,
            DeliveryDate = lines.Max(l => l.FullQuantityDate),
            Lines = lines,
            CreditVerdict = credit?.Verdict ?? "Unknown",
            CreditReasons = credit?.Reasons ?? [],
            ExpiresAt = time.GetUtcNow().AddMinutes(policy.Value.ProposalLifetimeMinutes),
            WritesAllowed = source.WritesAllowed
        };
        return store.AddOrder(quotationActionId, order, Owner, source.Id);
    }

    /// <summary>Called by the API when a person clicks Confirm. Never exposed as an LLM tool.</summary>
    public async Task<CreatedDocument> ConfirmAsync(string actionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!source.WritesAllowed)
            throw new ActionException($"This connection to {source.Label} is read-only. Reconnect with \"Allow creating quotations\" ticked to create it.");

        var proposal = store.Claim(actionId, Owner, source.Id);
        try
        {
            var created = await CreateAsync(proposal);
            store.Complete(actionId, created);
            return created;
        }
        catch (WriteOutcomeUnknownException)
        {
            store.MarkUnknown(actionId);
            throw new ActionException(CheckSapFirst(proposal));
        }
        catch
        {
            store.Release(actionId);
            throw;
        }
    }

    // No request token here: closing the browser tab must not abandon a write that is already on its way.
    private Task<CreatedDocument> CreateAsync(QuotationProposal p)
    {
        var comments = $"Prepared by B1 Agent and confirmed by a user (ref {p.ActionId}).";
        return p is { Kind: ProposalKind.SalesOrder, BasedOn: { } quotation, DeliveryDate: { } delivery }
            ? source.Writer.CreateSalesOrderAsync(new SalesOrderDraft(p.CardCode, quotation.DocEntry, delivery,
                p.Lines.Select((l, i) => new SalesOrderDraftLine(i, l.Quantity)).ToList(), comments), CancellationToken.None)
            : source.Writer.CreateSalesQuotationAsync(new QuotationDraft(p.CardCode, p.ValidUntil,
                p.Lines.Select(l => new QuotationDraftLine(l.ItemCode, l.Quantity, l.UnitPrice, l.Currency)).ToList(), comments), CancellationToken.None);
    }

    private static string NewActionId() => Guid.NewGuid().ToString("N")[..12];

    // The reference is written to the document's Remarks, so the user can find it in SAP B1.
    internal static string CheckSapFirst(QuotationProposal p)
    {
        var document = p.Kind == ProposalKind.SalesOrder ? "sales order" : "quotation";
        return $"SAP did not answer, so the {document} may or may not have been created. Look for \"ref {p.ActionId}\" in the {document} remarks " +
               "in SAP B1 before asking for a new one.";
    }

    public ActionState Cancel(string actionId) => store.Cancel(actionId, Owner);

    public ActionState? Get(string actionId) => store.Get(actionId, Owner);
}
