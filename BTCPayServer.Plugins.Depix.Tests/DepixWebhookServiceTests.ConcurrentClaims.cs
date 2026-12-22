using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Tests;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task CompetingPixClaimsSendOnlyOneDeposit()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var client = _server.PayTester.HttpClient;
        var invoiceId = await CreatePosInvoiceAsync(appId);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var dbFactory = _server.PayTester.InvoiceRepository.DbContextFactory;
        await using var lockDb = dbFactory.CreateContext();
        await lockDb.Database.OpenConnectionAsync(deadline.Token);
        var lockConnection = (NpgsqlConnection)lockDb.Database.GetDbConnection();
        await using var transaction = await lockConnection.BeginTransactionAsync(deadline.Token);
        await using var lockInvoice = lockConnection.CreateCommand();
        lockInvoice.Transaction = transaction;
        lockInvoice.CommandText = """
            SELECT "Id" FROM "Invoices" WHERE "Id" = @invoiceId FOR UPDATE
            """;
        lockInvoice.Parameters.AddWithValue("invoiceId", invoiceId);
        Assert.Equal(invoiceId, await lockInvoice.ExecuteScalarAsync(deadline.Token) as string);

        var depositCount = 0;
        eulen.BeforeRespondingToDepositAsync = _ =>
        {
            Interlocked.Increment(ref depositCount);
            return Task.CompletedTask;
        };
        var url = $"/depix/checkout/{invoiceId}/pix";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };
        var first = HttpClientJsonExtensions.PostAsJsonAsync(client, url, submission, deadline.Token);
        var second = HttpClientJsonExtensions.PostAsJsonAsync(client, url, submission, deadline.Token);

        // The row lock permits both requests to read the old state, then holds their writes until both arrive.
        await using var observerDb = dbFactory.CreateContext();
        await observerDb.Database.OpenConnectionAsync(deadline.Token);
        await using var waitingUpdates = ((NpgsqlConnection)observerDb.Database.GetDbConnection()).CreateCommand();
        waitingUpdates.CommandText = """
            WITH RECURSIVE blocked(pid) AS (
                SELECT @lockerPid
                UNION
                SELECT activity.pid
                FROM pg_stat_activity AS activity
                JOIN blocked ON blocked.pid = ANY(pg_blocking_pids(activity.pid))
                WHERE activity.datname = current_database()
                  AND activity.wait_event_type = 'Lock'
                  AND activity.query LIKE 'UPDATE "Invoices" SET%"Blob2"%'
            )
            SELECT count(*) FROM blocked WHERE pid <> @lockerPid
            """;
        waitingUpdates.Parameters.AddWithValue("lockerPid", lockConnection.ProcessID);
        while ((long)(await waitingUpdates.ExecuteScalarAsync(deadline.Token))! < 2)
            await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);

        Assert.Equal(0, Volatile.Read(ref depositCount));
        await transaction.CommitAsync(deadline.Token);
        using var firstResponse = await first;
        using var secondResponse = await second;
        var statuses = new[] { firstResponse.StatusCode, secondResponse.StatusCode };
        Assert.Contains(HttpStatusCode.NoContent, statuses);
        Assert.All(statuses, status => Assert.True(status is HttpStatusCode.NoContent or HttpStatusCode.Conflict));
        Assert.Equal(1, depositCount);

        var checkout = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", deadline.Token));
        Assert.Equal(EulenStub.CopyPaste, checkout.Value<string>("invoiceBitcoinUrl"));
    }
}
