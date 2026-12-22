using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;
using Microsoft.EntityFrameworkCore;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PixCheckoutRejectsExpiredOrArchivedInvoiceStillMarkedNew(bool archiveInvoice)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var before = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(PixCheckoutState.PayerIdentificationRequired, before.CheckoutState);

        await MakePixCheckoutInvoiceUnavailableAsync(invoiceId, archiveInvoice, cancellationToken);
        var walletReservations = 0;
        wallet.BeforeReserving = () => Interlocked.Increment(ref walletReservations);

        using var response = await _server.PayTester.HttpClient.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, Volatile.Read(ref walletReservations));
        Assert.Empty(eulen.Logins);
        Assert.Empty(eulen.Refreshes);
        Assert.Empty(eulen.Deposits);
        var after = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(before.CheckoutState, after.CheckoutState);
        Assert.Equal(before.DefinitiveRefusals, after.DefinitiveRefusals);
        Assert.Null(after.QrId);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutReleasesClaimWhenInvoiceExpiresDuringWalletReservation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);

        var reservationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeReservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wallet.BeforeReserving = () =>
        {
            reservationStarted.TrySetResult();
            resumeReservation.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).GetAwaiter().GetResult();
        };

        var submitted = _server.PayTester.HttpClient.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
        try
        {
            await reservationStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            var pending = await GetPixPromptDetailsAsync(invoiceId);
            Assert.Equal(PixCheckoutState.DepositPending, pending.CheckoutState);
            Assert.Equal(0, pending.DefinitiveRefusals);
            Assert.Empty(eulen.Deposits);
            await MakePixCheckoutInvoiceUnavailableAsync(invoiceId, archiveInvoice: false, cancellationToken);
        }
        finally
        {
            resumeReservation.TrySetResult();
        }

        using var response = await submitted;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(eulen.Deposits);
        var released = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(PixCheckoutState.PayerIdentificationRequired, released.CheckoutState);
        Assert.Equal(0, released.DefinitiveRefusals);
        Assert.Null(released.QrId);
    }

    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PixCheckoutReleasesClaimWhenInvoiceExpiresOrIsArchivedBefore401IsRetried(bool archiveInvoice)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (eulen, invoiceId) = await StartPixCheckoutWithTwoPayerRefusalsAsync(cancellationToken);
        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        eulen.BeforeRespondingToDepositAsync = async token =>
        {
            if (eulen.Deposits.Count == 3)
                await MakePixCheckoutInvoiceUnavailableAsync(invoiceId, archiveInvoice, token);
        };

        using var response = await _server.PayTester.HttpClient.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(3, eulen.Deposits.Count);
        Assert.Single(eulen.Refreshes);
        var released = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(PixCheckoutState.PayerIdentificationRequired, released.CheckoutState);
        Assert.Equal(2, released.DefinitiveRefusals);
        Assert.Null(released.QrId);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutUsesFreshAmountAfterPartialBitcoinPaymentDuringTokenRenewal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var invoiceRepository = _server.PayTester.InvoiceRepository;
        var client = _server.PayTester.HttpClient;
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };

        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        eulen.BeforeRespondingToRefreshAsync = async _ =>
        {
            var invoice = await invoiceRepository.GetInvoice(invoiceId);
            var bitcoin = PaymentTypes.CHAIN.GetPaymentMethodId("BTC");
            var bitcoinPrompt = invoice.GetPaymentPrompt(bitcoin);
            Assert.NotNull(bitcoinPrompt);
            Assert.Equal(100000m, bitcoinPrompt.Rate);
            var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[bitcoin];
            var outpoint = new OutPoint(RandomUtils.GetUInt256(), 0);
            var payment = new PaymentData
            {
                Id = outpoint.ToString(),
                Created = DateTimeOffset.UtcNow,
                Status = PaymentStatus.Processing,
                Currency = "BTC",
                Amount = 0.00002m + bitcoinPrompt.PaymentMethodFee
            }.Set(invoice, handler, new BitcoinLikePaymentData(outpoint, false, new KeyPath("0/0"), 0));
            Assert.NotNull(await _server.PayTester.GetService<PaymentService>().AddPayment(payment));
        };

        using var changed = await client.PostAsJsonAsync(submitUrl, submission, options: null, cancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Single(eulen.Refreshes);
        Assert.Equal(1234, Assert.Single(eulen.Deposits).Body.Value<int>("amountInCents"));
        var updated = await invoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(InvoiceStatus.New, updated.Status);
        var pixPrompt = updated.GetPaymentPrompt(PixPmid);
        Assert.NotNull(pixPrompt);
        Assert.Equal(10.34m, pixPrompt.Calculate().Due);
        var released = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(PixCheckoutState.PayerIdentificationRequired, released.CheckoutState);
        Assert.Equal(0, released.DefinitiveRefusals);
        Assert.Null(released.QrId);

        using var retried = await client.PostAsJsonAsync(submitUrl, submission, options: null, cancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.Equal(2, eulen.Deposits.Count);
        Assert.Equal(1034, eulen.Deposits[1].Body.Value<int>("amountInCents"));
        Assert.Equal(EulenStub.QrId, (await GetPixPromptDetailsAsync(invoiceId)).QrId);
    }

    private async Task MakePixCheckoutInvoiceUnavailableAsync(string invoiceId, bool archiveInvoice, CancellationToken cancellationToken)
    {
        var invoiceRepository = _server.PayTester.InvoiceRepository;
        var before = await invoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(InvoiceStatus.New, before.Status);
        Assert.False(before.IsExpired());
        Assert.False(before.Archived);

        if (archiveInvoice)
            Assert.True(await invoiceRepository.ToggleInvoiceArchival(before.StoreId, invoiceId, archived: true));
        else
            await ExpirePixCheckoutInvoiceAsync(invoiceId, cancellationToken);

        var after = await invoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(InvoiceStatus.New, after.Status);
        Assert.Equal(archiveInvoice, after.Archived);
        Assert.Equal(!archiveInvoice, after.IsExpired());
    }

    private async Task ExpirePixCheckoutInvoiceAsync(string invoiceId, CancellationToken cancellationToken)
    {
        // Keep the original watcher schedule so the timestamp check is independent of its state update.
        await using var db = _server.PayTester.InvoiceRepository.DbContextFactory.CreateContext();
        var row = await db.Invoices.SingleAsync(invoice => invoice.Id == invoiceId, cancellationToken);
        var invoice = row.GetBlob();
        Assert.Equal(InvoiceStatus.New, invoice.Status);
        Assert.False(invoice.IsExpired());
        invoice.ExpirationTime = DateTimeOffset.UtcNow.AddMinutes(-1);
        row.SetBlob(invoice);
        await db.SaveChangesAsync(cancellationToken);
    }
}
