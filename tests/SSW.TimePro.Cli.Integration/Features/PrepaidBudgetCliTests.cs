using FluentAssertions;
using SSW.TimePro.Cli.Integration.Mcp;
using Xunit;

namespace SSW.TimePro.Cli.Integration.Features;

/// <summary>
/// The human path of <c>tp prepaid budget</c>. When the API returns fewer invoice rows than it
/// reports and none of them is prepaid, the answer is unknown, not "no credit": the CLI must not
/// read like an empty budget to someone planning work against it.
/// </summary>
[Collection(CliConsoleCollection.Name)]
public class PrepaidBudgetCliTests : TestBase
{
    private const string OneTimeRowOfTwo = """
        {
          "Invoices": [
            {"InvoiceID": 108, "ClientID": "NWIND", "InvoiceType": "Time", "CurrencyID": "AUD",
             "SubTotal": 500, "SellTotal": 550, "PaidAmt": -550, "OSAmt": 0, "IsCreditNote": false}
          ],
          "Total": 2
        }
        """;

    private const string OneTimeRowOfOne = """
        {
          "Invoices": [
            {"InvoiceID": 108, "ClientID": "NWIND", "InvoiceType": "Time", "CurrencyID": "AUD",
             "SubTotal": 500, "SellTotal": 550, "PaidAmt": -550, "OSAmt": 0, "IsCreditNote": false}
          ],
          "Total": 1
        }
        """;

    [Fact]
    public async Task TruncatedTableWithNoPrepaidRows_SaysHowManyRowsWereChecked()
    {
        var result = await RunHumanAsync(OneTimeRowOfTwo);

        result.ExitCode.Should().Be(0);
        result.Stdout.Should().Contain("No prepaid invoices in the returned rows (1 of 2 checked).");
        result.Stdout.Should().NotContain("No prepaid invoices for client");
    }

    [Fact]
    public async Task CompleteTableWithNoPrepaidRows_SaysTheClientHasNone()
    {
        var result = await RunHumanAsync(OneTimeRowOfOne);

        result.ExitCode.Should().Be(0);
        result.Stdout.Should().Contain("No prepaid invoices for client NWIND.");
        result.Stdout.Should().NotContain("checked)");
    }

    [Fact]
    public async Task TruncatedTable_JsonStillCarriesTheWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        NorthwindApi.StubAll(WireMock);
        NorthwindApi.RawJson(WireMock, $"/api/ClientInvoice/GetByClientId/{NorthwindApi.ClientId}", "GET",
            OneTimeRowOfTwo, NorthwindApi.OverridePriority);

        var result = await CliRunner.RunAsync(
            ["prepaid", "budget", NorthwindApi.ClientId, "--json"], ApiClient, McpToolCatalog.Config(WireMock.Url!), ct);

        result.ExitCode.Should().Be(0);
        result.Stdout.Should().Contain("1 of 2 invoices");
    }

    private async Task<CliRunner.Result> RunHumanAsync(string tableBody)
    {
        var ct = TestContext.Current.CancellationToken;
        NorthwindApi.StubAll(WireMock);
        NorthwindApi.RawJson(WireMock, $"/api/ClientInvoice/GetByClientId/{NorthwindApi.ClientId}", "GET",
            tableBody, NorthwindApi.OverridePriority);

        return await CliRunner.RunAsync(
            ["prepaid", "budget", NorthwindApi.ClientId], ApiClient, McpToolCatalog.Config(WireMock.Url!), ct);
    }
}
