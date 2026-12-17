using System.ComponentModel;
using SSW.TimePro.Cli.Infrastructure.ApiClient;
using SSW.TimePro.Cli.Infrastructure.Config;
using SSW.TimePro.Cli.Infrastructure.Output;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SSW.TimePro.Cli.Features.Prepaid;

[Description("Show a client's prepaid budget across all prepaid invoices")]
public class BudgetCommand : AsyncCommand<BudgetCommand.Settings>
{
    private readonly ITimeProApiClient _api;
    private readonly IConfigService _config;

    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<CLIENT_ID>")]
        [Description("Client ID (find it with 'tp client search <name>')")]
        public string ClientId { get; set; } = string.Empty;

        [CommandOption("--json")]
        [Description("Output as JSON")]
        public bool Json { get; set; }
    }

    public BudgetCommand(ITimeProApiClient api, IConfigService config)
    {
        _api = api;
        _config = config;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (_config.LoadActiveTenantConfig() is null)
        {
            OutputHelper.WriteError("Not logged in. Run 'tp login --tenant <id>' first.");
            return 1;
        }

        try
        {
            var budget = await ClientPrepaidBudgetService.FetchAsync(_api, settings.ClientId, cancellationToken);

            OutputHelper.Render(budget, settings.Json, b =>
            {
                if (b.Invoices.Count == 0)
                {
                    // A truncated table with no prepaid rows means "unknown", not "no credit".
                    AnsiConsole.MarkupLine(b.IsTruncated
                        ? $"[yellow]No prepaid invoices in the returned rows ({b.RowsChecked} of {b.RowsReported} checked).[/]"
                        : $"[yellow]No prepaid invoices for client {Markup.Escape(b.ClientId)}.[/]");
                    WriteWarnings(b);
                    return;
                }

                var table = new Table().Expand();
                table.AddColumn("Invoice");
                table.AddColumn("Created");
                table.AddColumn("Ref / note");
                table.AddColumn(new TableColumn("Total (inc)").RightAligned());
                table.AddColumn(new TableColumn("Paid").RightAligned());
                table.AddColumn("Status");
                table.AddColumn(new TableColumn("Remaining (ex)").RightAligned());

                foreach (var i in b.Invoices)
                {
                    var status = i.PaymentStatus switch
                    {
                        ClientPrepaidBudgetService.Paid => "[green]paid[/]",
                        ClientPrepaidBudgetService.PartiallyPaid => "[yellow]part paid[/]",
                        _ => "[red]unpaid[/]"
                    };
                    table.AddRow(
                        i.InvoiceId.ToString(),
                        i.DateCreated?.ToString("yyyy-MM-dd") ?? "-",
                        Markup.Escape(i.ClientRef ?? i.Note ?? "-"),
                        $"${i.SellTotal:N2}",
                        $"${i.PaidAmt:N2}",
                        status,
                        i.RemainingPrepaidCredit is { } r ? $"${r:N2}" : "?");
                }

                AnsiConsole.Write(table);

                var t = b.Totals;
                AnsiConsole.MarkupLine(
                    $"[bold]Remaining credit:[/] ${t.RemainingExGst:N2} ex GST across {t.ActiveInvoiceCount} of {t.InvoiceCount} prepaid invoices " +
                    $"(${t.RemainingOnPaidInvoicesExGst:N2} on fully paid invoices)");
                AnsiConsole.MarkupLine(
                    $"[dim]Purchased ${t.PurchasedIncGst:N2} inc GST, paid ${t.PaidIncGst:N2}, outstanding ${t.OutstandingIncGst:N2}[/]");

                WriteWarnings(b);
            });

            return 0;
        }
        catch (ApiException ex)
        {
            OutputHelper.WriteApiError(ex, settings.Json);
            return 1;
        }
    }

    private static void WriteWarnings(ClientPrepaidBudget budget)
    {
        foreach (var warning in budget.Warnings)
            OutputHelper.WriteWarning(warning);
    }
}
