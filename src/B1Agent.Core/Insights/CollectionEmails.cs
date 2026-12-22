using System.Globalization;
using System.Text;
using B1Agent.Core.SapB1;

namespace B1Agent.Core.Insights;

/// <summary>A payment reminder ready to copy. Nothing here can send it.</summary>
/// <param name="To">The customer's e-mail address in SAP, if there is one.</param>
public sealed record CollectionEmail(string CardCode, string CardName, string? To, string Tone, string Subject, string Body);

/// <summary>
/// Writes payment reminders from open invoices. The text is a template rather than model output, so every invoice
/// number, date and amount in an e-mail to a customer is the one in SAP.
/// </summary>
public static class CollectionEmails
{
    /// <returns>Null when the customer has nothing overdue.</returns>
    public static CollectionEmail? Draft(BusinessPartnerDetail customer, IEnumerable<DocumentSummary> openInvoices, PolicyOptions policy)
    {
        var overdue = openInvoices.Where(i => i is { DaysOverdue: > 0, OpenBalance: > 0 }).OrderByDescending(i => i.DaysOverdue).ToList();
        if (overdue.Count == 0) return null;

        // The same thresholds that send an order to review or block it.
        var oldest = overdue[0].DaysOverdue;
        var (tone, opening, closing) =
            oldest > policy.BlockWhenOverdueDays
                ? ("Final", "Despite the time that has passed, we have not received payment for the following:",
                   "Please pay the full amount now, or call us today to agree on a payment plan. Until then we may have to hold new orders.")
            : oldest > policy.ReviewWhenOverdueDays
                ? ("Firm", "Our records show that the following is well past its due date:",
                   "Please let us know the date on which we can expect payment.")
                : ("Friendly", "This is a friendly reminder that the following is now past its due date:",
                   "If you have already sent the payment, thank you, and please disregard this message.");

        var total = string.Join(" + ", overdue.GroupBy(i => i.Currency).Select(g => Money(g.Sum(i => i.OpenBalance), g.Key)));

        var body = new StringBuilder()
            .Append("Dear ").Append(customer.CardName).Append(" team,\n\n")
            .Append(opening).Append("\n\n");
        foreach (var i in overdue)
            body.Append(CultureInfo.InvariantCulture, $"- Invoice {i.DocNum}, due {i.DueDate:MMMM d, yyyy} ({i.DaysOverdue} {(i.DaysOverdue == 1 ? "day" : "days")} overdue): {Money(i.OpenBalance, i.Currency)}\n");
        body.Append("\nTotal overdue: ").Append(total).Append("\n\n")
            .Append(closing).Append("\n\nKind regards,\n[Your name]\nAccounts Receivable");

        var subject = overdue.Count == 1 ? $"Overdue invoice {overdue[0].DocNum}: {total}" : $"{overdue.Count} overdue invoices: {total}";
        return new CollectionEmail(customer.CardCode, customer.CardName, customer.Email, tone, subject, body.ToString());
    }

    private static string Money(decimal amount, string currency) =>
        string.Create(CultureInfo.InvariantCulture, $"{currency} {amount:N2}").TrimStart();
}
