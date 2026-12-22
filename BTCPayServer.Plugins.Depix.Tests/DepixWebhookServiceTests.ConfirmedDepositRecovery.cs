using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutRecoversConfirmedQrAfterDatabaseSaveFails()
    {
        const string hostedQrUrl = "https://pix-qr.invalid/recovered.png";
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        // The fixture restarts a hosted service while keeping the HTTP server alive.
        await StartServerAsync(wallet, services => services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore));
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };
        var client = _server.PayTester.HttpClient;
        var journalDirectory = Path.Combine(
            _server.PayTester.GetService<IOptions<DataDirectories>>().Value.DataDir,
            "depix-confirmed-deposits");

        var dbFactory = _server.PayTester.InvoiceRepository.DbContextFactory;
        await using var db = dbFactory.CreateContext();
        // Reject only the write that would first make the confirmed QR durable. A trigger exception is
        // not a concurrency failure and a sequence increment survives the rolled-back transaction.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE depix_fixture_qr_save_attempts;
            CREATE FUNCTION depix_fixture_fail_qr_save() RETURNS trigger AS $$
            BEGIN
                PERFORM nextval('depix_fixture_qr_save_attempts');
                RAISE EXCEPTION 'fixture cannot persist the confirmed Pix QR';
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER depix_fixture_fail_qr_save BEFORE UPDATE ON "Invoices"
            FOR EACH ROW WHEN (
                OLD."Blob2" #>> ARRAY['prompts', 'PIX', 'details', 'qrId'] IS NULL AND
                NEW."Blob2" #>> ARRAY['prompts', 'PIX', 'details', 'qrId'] = 'authenticated-deposit'
            ) EXECUTE FUNCTION depix_fixture_fail_qr_save();
            """, cancellationToken);

        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                response = new { id = EulenStub.QrId, qrCopyPaste = EulenStub.CopyPaste, qrImageUrl = hostedQrUrl }
            })
        };

        string journalFile;
        try
        {
            using var response = await client.PostAsJsonAsync(submitUrl, submission, options: null, cancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.True(await db.Database.SqlQueryRaw<bool>(
                "SELECT is_called AS \"Value\" FROM depix_fixture_qr_save_attempts").SingleAsync(cancellationToken));

            var deposit = Assert.Single(eulen.Deposits);
            Assert.Equal(1234, deposit.Body.Value<int>("amountInCents"));
            var pending = await GetPixPromptDetailsAsync(invoiceId);
            Assert.Equal(PixCheckoutState.DepositPending, pending.CheckoutState);
            Assert.Null(pending.QrId);
            var pendingStatus = JObject.Parse(await client.GetStringAsync(statusUrl, cancellationToken));
            Assert.Equal("DepositPending", pendingStatus.Value<string>("pixCheckoutState"));
            Assert.True(string.IsNullOrEmpty(pendingStatus.Value<string>("invoiceBitcoinUrl")));
            Assert.True(string.IsNullOrEmpty(pendingStatus.Value<string>("invoiceBitcoinUrlQR")));

            journalFile = Assert.Single(Directory.GetFiles(journalDirectory));
            var protectedResult = await File.ReadAllTextAsync(journalFile, cancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(protectedResult));
            Assert.DoesNotContain(EulenStub.CopyPaste, protectedResult, StringComparison.Ordinal);
            Assert.DoesNotContain(FixtureTaxNumber, protectedResult, StringComparison.Ordinal);

            // Stop the worker while the database still rejects every write of the QR.
            // A new worker must recover the saved result without the old worker's in-memory copy.
            var originalWorker = _server.PayTester.GetService<PixCheckoutService>();
            await originalWorker.StopAsync(cancellationToken);
            Assert.True(originalWorker.ExecuteTask!.IsCompleted);
            Assert.True(File.Exists(journalFile));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER depix_fixture_fail_qr_save ON \"Invoices\"", cancellationToken);
        }

        using (var recoveredWorker = ActivatorUtilities.CreateInstance<PixCheckoutService>(_server.PayTester.ServiceProvider))
        {
            try
            {
                await recoveredWorker.StartAsync(cancellationToken);
                // A status read cannot resubmit a provider deposit. Wait for the new worker to load the journal.
                await TestUtils.EventuallyAsync(async () =>
                {
                    var ready = JObject.Parse(await client.GetStringAsync(statusUrl, cancellationToken));
                    Assert.Equal(EulenStub.CopyPaste, ready.Value<string>("invoiceBitcoinUrl"));
                    Assert.Equal(hostedQrUrl, ready.Value<string>("invoiceBitcoinUrlQR"));
                    Assert.True(string.IsNullOrEmpty(ready.Value<string>("pixCheckoutState")));
                    Assert.False(File.Exists(journalFile));
                }, delay: 30000);
            }
            finally
            {
                await recoveredWorker.StopAsync(cancellationToken);
            }
        }

        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(hostedQrUrl, invoice.GetPaymentPrompt(PixPmid)!.Destination);
        var details = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Null(details.CheckoutState);
        Assert.Equal(EulenStub.QrId, details.QrId);
        Assert.Equal(EulenStub.CopyPaste, details.CopyPaste);
        Assert.Equal(hostedQrUrl, details.QrImageUrl);
        Assert.Equal(1234, details.ValueInCents);
        Assert.Equal(Assert.Single(eulen.Deposits).Body.Value<string>("depixAddress"), details.DepixAddress);

        using var repeated = await client.PostAsJsonAsync(submitUrl, submission, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Single(eulen.Deposits);
    }
}
