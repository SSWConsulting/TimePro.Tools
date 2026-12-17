using FluentAssertions;
using SSW.TimePro.Cli.Features.Prepaid;
using SSW.TimePro.Cli.Shared.Models;
using Xunit;

namespace SSW.TimePro.Cli.Tests.Features.Prepaid;

public class ClientPrepaidBudgetServiceTests
{
    private static InvoiceHeader Invoice(
        int id,
        string type = "Prepaid",
        decimal sellTotal = 1100m,
        decimal paid = 0m,
        decimal? os = null,
        decimal? remaining = 0m,
        DateTime? created = null,
        string currency = "AUD",
        bool creditNote = false) => new()
    {
        InvoiceId = id,
        ClientId = "NWIND",
        InvoiceType = type,
        CurrencyId = currency,
        SubTotal = sellTotal / 1.1m,
        SellTotal = sellTotal,
        PaidAmt = paid,
        OSAmt = os ?? sellTotal - paid,
        RemainingPrepaidCredit = remaining,
        DateCreated = created ?? new DateTime(2026, 1, 1).AddDays(id),
        IsCreditNote = creditNote
    };

    private static ClientInvoiceTable Table(params InvoiceHeader[] invoices) =>
        new() { Invoices = [.. invoices], Total = invoices.Length };

    [Fact]
    public void Build_KeepsOnlyPrepaidInvoices_AndSkipsCreditNotes()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(42),
            Invoice(108, type: "Time", remaining: null),
            Invoice(142, creditNote: true, remaining: 100m)));

        budget.Invoices.Select(i => i.InvoiceId).Should().Equal(42);
    }

    [Fact]
    public void Build_TreatsAReportedRemainingCreditAsPrepaid_WhateverTheTypeLabel()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(42, type: "P", remaining: 400m)));

        budget.Invoices.Should().ContainSingle().Which.RemainingPrepaidCredit.Should().Be(400m);
    }

    [Fact]
    public void Build_ClassifiesPaymentStatus()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(1, paid: 1100m),
            Invoice(2, paid: 500m),
            Invoice(3, paid: 0m),
            Invoice(4, paid: 1099.999m)));

        budget.Invoices.ToDictionary(i => i.InvoiceId, i => i.PaymentStatus).Should().BeEquivalentTo(
            new Dictionary<int, string>
            {
                [1] = ClientPrepaidBudgetService.Paid,
                [2] = ClientPrepaidBudgetService.PartiallyPaid,
                [3] = ClientPrepaidBudgetService.Unpaid,
                [4] = ClientPrepaidBudgetService.Paid
            });
    }

    [Fact]
    public void Build_ReadsTheApisNegativePaidAmount_AsAPositivePayment()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(1, sellTotal: 1100m, paid: -1100m, os: 0m),
            Invoice(2, sellTotal: 1100m, paid: -500m, os: 600m),
            Invoice(3, sellTotal: 1100m, paid: 0m, os: 1100m)));

        budget.Invoices.Select(i => (i.PaidAmt, i.PaymentStatus)).Should().Equal(
            (0m, ClientPrepaidBudgetService.Unpaid),
            (500m, ClientPrepaidBudgetService.PartiallyPaid),
            (1100m, ClientPrepaidBudgetService.Paid));
        budget.Totals.PaidIncGst.Should().Be(1600m);
    }

    [Fact]
    public void Build_RoundsTotalsToTheCent_ButKeepsPerInvoiceCredit()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(1, paid: 1100m, remaining: 4259.43m),
            Invoice(2, paid: 1100m, remaining: 0.003m),
            Invoice(3, paid: 1100m, remaining: -0.005m),
            Invoice(4, paid: 1100m, remaining: -0.003m)));

        budget.Totals.RemainingExGst.Should().Be(4259.43m);
        budget.Totals.ActiveInvoiceCount.Should().Be(1);
        budget.Invoices.Single(i => i.InvoiceId == 2).RemainingPrepaidCredit.Should().Be(0.003m);
    }

    [Fact]
    public void Build_SumsTotals_AndSeparatesCreditAlreadyPaidFor()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(1, sellTotal: 1100m, paid: 1100m, remaining: 0m),
            Invoice(2, sellTotal: 2200m, paid: 2200m, remaining: 750m),
            Invoice(3, sellTotal: 3300m, paid: 1000m, remaining: 3000m)));

        var t = budget.Totals;
        t.InvoiceCount.Should().Be(3);
        t.ActiveInvoiceCount.Should().Be(2);
        t.PurchasedIncGst.Should().Be(6600m);
        t.PaidIncGst.Should().Be(4300m);
        t.OutstandingIncGst.Should().Be(2300m);
        t.RemainingExGst.Should().Be(3750m);
        t.RemainingOnPaidInvoicesExGst.Should().Be(750m);
        budget.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Build_ListsNewestFirst()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(42, created: new DateTime(2026, 1, 1)),
            Invoice(142, created: new DateTime(2026, 6, 1)),
            Invoice(108, created: new DateTime(2026, 3, 1))));

        budget.Invoices.Select(i => i.InvoiceId).Should().Equal(142, 108, 42);
    }

    [Fact]
    public void Build_WarnsWhenTheTableIsTruncated()
    {
        var table = Table(Invoice(42));
        table.Total = 250;

        ClientPrepaidBudgetService.Build("NWIND", table).Warnings
            .Should().ContainSingle(w => w.Contains("1 of 250"));
    }

    [Fact]
    public void Build_TruncatedTableWithNoPrepaidRows_IsUnknownNotEmpty()
    {
        var table = Table(Invoice(108, type: "Time", remaining: null));
        table.Total = 2;

        var budget = ClientPrepaidBudgetService.Build("NWIND", table);

        budget.Invoices.Should().BeEmpty();
        budget.IsTruncated.Should().BeTrue();
        (budget.RowsChecked, budget.RowsReported).Should().Be((1, 2));
        budget.Warnings.Should().ContainSingle(w => w.Contains("1 of 2"));
    }

    [Fact]
    public void Build_CompleteTable_IsNotTruncated()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(Invoice(108, type: "Time", remaining: null)));

        budget.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public void Build_WarnsOnMixedCurrencies()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(42, currency: "AUD"),
            Invoice(108, currency: "NZD")));

        budget.Warnings.Should().ContainSingle(w => w.Contains("AUD, NZD"));
    }

    [Fact]
    public void Build_WarnsWhenAPrepaidInvoiceHasNoRemainingCredit()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", Table(
            Invoice(42, remaining: null)));

        budget.Invoices.Should().ContainSingle().Which.RemainingPrepaidCredit.Should().BeNull();
        budget.Totals.RemainingExGst.Should().Be(0m);
        budget.Warnings.Should().ContainSingle(w => w.Contains("42"));
    }

    [Fact]
    public void Build_WithNoTable_ReturnsAnEmptyBudget()
    {
        var budget = ClientPrepaidBudgetService.Build("NWIND", null);

        budget.Invoices.Should().BeEmpty();
        budget.Totals.InvoiceCount.Should().Be(0);
        budget.Warnings.Should().BeEmpty();
    }
}
