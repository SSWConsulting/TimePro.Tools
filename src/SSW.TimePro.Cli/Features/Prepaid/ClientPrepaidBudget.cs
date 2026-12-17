using System.Text.Json.Serialization;
using SSW.TimePro.Cli.Infrastructure.ApiClient;
using SSW.TimePro.Cli.Shared.Models;

namespace SSW.TimePro.Cli.Features.Prepaid;

/// <summary>
/// A client's prepaid budget across every prepaid invoice: what was bought, what has been paid,
/// and how much credit is left to draw down. Shared by <c>tp prepaid budget</c> and the
/// GetClientPrepaidBudget MCP tool.
/// </summary>
public sealed class ClientPrepaidBudget
{
    public required string ClientId { get; init; }
    public required ClientPrepaidTotals Totals { get; init; }
    /// <summary>Prepaid invoices, newest first.</summary>
    public required List<ClientPrepaidInvoice> Invoices { get; init; }
    /// <summary>Conditions that make the totals unsafe to quote as-is. Always present, possibly empty.</summary>
    public required List<string> Warnings { get; init; }

    /// <summary>Invoice rows the API returned and were checked. Not serialised: the warning carries it.</summary>
    [JsonIgnore]
    public int RowsChecked { get; init; }

    /// <summary>Invoices the API says the client has, which can exceed <see cref="RowsChecked"/>.</summary>
    [JsonIgnore]
    public int RowsReported { get; init; }

    /// <summary>True when the API returned fewer rows than it reported, so absence proves nothing.</summary>
    [JsonIgnore]
    public bool IsTruncated => RowsReported > RowsChecked;
}

public sealed class ClientPrepaidTotals
{
    public int InvoiceCount { get; init; }
    /// <summary>Prepaid invoices that still carry credit.</summary>
    public int ActiveInvoiceCount { get; init; }
    /// <summary>Sum of invoice subtotals (ex GST).</summary>
    public decimal PurchasedExGst { get; init; }
    /// <summary>Sum of invoice totals (inc GST).</summary>
    public decimal PurchasedIncGst { get; init; }
    public decimal PaidIncGst { get; init; }
    public decimal OutstandingIncGst { get; init; }
    /// <summary>Ledger-backed credit still available to draw down, ex GST.</summary>
    public decimal RemainingExGst { get; init; }
    /// <summary>
    /// The part of <see cref="RemainingExGst"/> that sits on fully paid invoices: credit the client
    /// has already paid for.
    /// </summary>
    public decimal RemainingOnPaidInvoicesExGst { get; init; }
}

public sealed class ClientPrepaidInvoice
{
    public int InvoiceId { get; init; }
    public DateTime? DateCreated { get; init; }
    public DateTime? DateStart { get; init; }
    public DateTime? DateEnd { get; init; }
    public string? ClientRef { get; init; }
    public string? Note { get; init; }
    public string? CurrencyId { get; init; }
    public decimal SubTotal { get; init; }
    public decimal SellTotal { get; init; }
    public decimal PaidAmt { get; init; }
    public decimal OsAmt { get; init; }
    /// <summary><c>paid</c>, <c>partiallyPaid</c> or <c>unpaid</c>.</summary>
    public required string PaymentStatus { get; init; }
    /// <summary>Remaining credit ex GST; null when the API did not report one for this invoice.</summary>
    public decimal? RemainingPrepaidCredit { get; init; }
}

public static class ClientPrepaidBudgetService
{
    public const string Paid = "paid";
    public const string PartiallyPaid = "partiallyPaid";
    public const string Unpaid = "unpaid";

    private const decimal Tolerance = 0.005m;

    public static async Task<ClientPrepaidBudget> FetchAsync(
        ITimeProApiClient api, string clientId, CancellationToken ct = default)
    {
        var table = await api.GetClientInvoiceTableByClientAsync(clientId, ct);
        return Build(clientId, table);
    }

    /// <summary>
    /// Pure projection of the client invoice table. An invoice counts as prepaid when its type is
    /// <c>Prepaid</c> or the table reports a <c>remainingPrepaidCredit</c> for it, which the API
    /// fills only for prepaid invoices. Credit notes never count.
    /// </summary>
    public static ClientPrepaidBudget Build(string clientId, ClientInvoiceTable? table)
    {
        var rows = table?.Invoices ?? [];
        var prepaid = rows
            .Where(i => !i.IsCreditNote && IsPrepaid(i))
            .OrderByDescending(i => i.DateCreated ?? DateTime.MinValue)
            .ThenByDescending(i => i.InvoiceId)
            .Select(ToInvoice)
            .ToList();

        var warnings = new List<string>();
        if (table is not null && table.Total > rows.Count)
        {
            warnings.Add(
                $"The invoice table returned {rows.Count} of {table.Total} invoices, so these totals may be incomplete.");
        }

        var currencies = prepaid
            .Select(i => i.CurrencyId)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.ToUpperInvariant())
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (currencies.Count > 1)
        {
            warnings.Add(
                $"Prepaid invoices are in more than one currency ({string.Join(", ", currencies)}); totals add them together unconverted.");
        }

        var missingCredit = prepaid.Where(i => i.RemainingPrepaidCredit is null).Select(i => i.InvoiceId).ToList();
        if (missingCredit.Count > 0)
        {
            warnings.Add(
                $"No remaining credit was reported for invoice(s) {string.Join(", ", missingCredit)}; they count as 0 remaining. Check them with 'tp prepaid summary <INVOICE_ID>'.");
        }

        var totals = new ClientPrepaidTotals
        {
            InvoiceCount = prepaid.Count,
            ActiveInvoiceCount = prepaid.Count(i => (i.RemainingPrepaidCredit ?? 0) > Tolerance),
            PurchasedExGst = Money(prepaid.Sum(i => i.SubTotal)),
            PurchasedIncGst = Money(prepaid.Sum(i => i.SellTotal)),
            PaidIncGst = Money(prepaid.Sum(i => i.PaidAmt)),
            OutstandingIncGst = Money(prepaid.Sum(i => i.OsAmt)),
            RemainingExGst = Money(prepaid.Sum(i => i.RemainingPrepaidCredit ?? 0)),
            RemainingOnPaidInvoicesExGst = Money(prepaid
                .Where(i => i.PaymentStatus == Paid)
                .Sum(i => i.RemainingPrepaidCredit ?? 0))
        };

        return new ClientPrepaidBudget
        {
            ClientId = clientId,
            Totals = totals,
            Invoices = prepaid,
            Warnings = warnings,
            RowsChecked = rows.Count,
            RowsReported = Math.Max(table?.Total ?? 0, rows.Count)
        };
    }

    // Per-invoice credits carry sub-cent ledger dust (0.003, -0.005); totals are quoted to the cent.
    private static decimal Money(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static bool IsPrepaid(InvoiceHeader invoice) =>
        string.Equals(invoice.InvoiceType, "Prepaid", StringComparison.OrdinalIgnoreCase)
        || invoice.RemainingPrepaidCredit is not null;

    private static ClientPrepaidInvoice ToInvoice(InvoiceHeader i)
    {
        // The API reports PaidAmt as a negative credit, so the status is read off OSAmt and the
        // paid figure is reported as a positive amount.
        var sellTotal = i.SellTotal ?? 0;
        var paid = Math.Abs(i.PaidAmt ?? 0);
        var outstanding = i.OSAmt ?? sellTotal - paid;

        return new ClientPrepaidInvoice
        {
            InvoiceId = i.InvoiceId,
            DateCreated = i.DateCreated,
            DateStart = i.DateStart,
            DateEnd = i.DateEnd,
            ClientRef = i.ClientRef,
            Note = i.Note,
            CurrencyId = i.CurrencyId,
            SubTotal = i.SubTotal ?? 0,
            SellTotal = sellTotal,
            PaidAmt = paid,
            OsAmt = outstanding,
            PaymentStatus = outstanding <= Tolerance ? Paid
                : outstanding >= sellTotal - Tolerance ? Unpaid
                : PartiallyPaid,
            RemainingPrepaidCredit = i.RemainingPrepaidCredit
        };
    }
}
