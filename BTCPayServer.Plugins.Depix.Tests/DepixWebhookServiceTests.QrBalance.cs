using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using NBitcoin;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutHidesTheQrWhenAnInFlightDepositNoLongerMatchesTheBalance()
    {
        const string hostedQrUrl = "https://pix-qr.invalid/fixture.png";
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var checkoutUrl = new Uri(_server.PayTester.ServerUri, $"/i/{invoiceId}/PIX").AbsoluteUri;

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var page = await browser.NewPageAsync();
        await page.RouteAsync(hostedQrUrl, route => route.AbortAsync());
        await page.GotoAsync(checkoutUrl);
        await page.GetByLabel("CPF/CNPJ do pagador").FillAsync(FixtureTaxNumber);

        var depositStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeDeposit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        eulen.BeforeRespondingToDepositAsync = async token =>
        {
            depositStarted.TrySetResult();
            await completeDeposit.Task.WaitAsync(token);
            eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    response = new { id = EulenStub.QrId, qrCopyPaste = EulenStub.CopyPaste, qrImageUrl = hostedQrUrl }
                })
            };
        };

        var submitted = SubmitPixInBrowserAsync(page);
        PaymentEntity bitcoinPayment;
        try
        {
            await depositStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.Equal(1234, Assert.Single(eulen.Deposits).Body.Value<int>("amountInCents"));
            bitcoinPayment = await RecordPartialBitcoinPaymentAsync(invoiceId);
        }
        finally
        {
            completeDeposit.TrySetResult();
        }

        Assert.Equal(204, (await submitted).Status);
        var details = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(EulenStub.QrId, details.QrId);
        Assert.Equal(EulenStub.CopyPaste, details.CopyPaste);
        Assert.Equal(hostedQrUrl, details.QrImageUrl);
        Assert.Equal(1234, details.ValueInCents);
        Assert.Null(details.CheckoutState);

        var client = _server.PayTester.HttpClient;
        var model = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", cancellationToken));
        AssertPixQuoteHidden(model, 10.34m);

        await AssertPixBalanceChangeShownAsync(page);
        await page.ReloadAsync();
        await AssertPixBalanceChangeShownAsync(page);

        using var repeatedSubmission = await client.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, repeatedSubmission.StatusCode);
        Assert.Single(eulen.Deposits);

        var pixCredited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _server.PayTester.GetService<EventAggregator>().Subscribe<InvoiceEvent>(evt =>
        {
            if (evt.InvoiceId == invoiceId && evt.Name == InvoiceEvent.ReceivedPayment && evt.Payment?.PaymentMethodId == PixPmid)
                pixCredited.TrySetResult();
        });
        using var webhook = new HttpRequestMessage(HttpMethod.Post, $"/depix/webhooks/deposit/{store.Id}")
        {
            Content = JsonContent.Create(new DepositWebhookBody
            {
                QrId = EulenStub.QrId,
                Status = "approved",
                ValueInCents = 1234
            })
        };
        webhook.Headers.Authorization = new AuthenticationHeaderValue("Basic", FixtureWebhookSecret);
        using var webhookResponse = await client.SendAsync(webhook, cancellationToken);
        webhookResponse.EnsureSuccessStatusCode();
        await pixCredited.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

        var reconciled = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        var pix = Assert.Single(reconciled.GetPayments(false), payment => payment.PaymentMethodId == PixPmid);
        Assert.Equal(PaymentStatus.Settled, pix.Status);
        Assert.Equal(12.34m, pix.Value);
        Assert.Equal(EulenStub.QrId, GetPixPaymentDetails(pix).QrId);
        var bitcoin = Assert.Single(reconciled.GetPayments(false), payment => payment.PaymentMethodId == bitcoinPayment.PaymentMethodId);
        Assert.Equal(bitcoinPayment.Id, bitcoin.Id);
        Assert.Equal(2m, bitcoin.InvoicePaidAmount.Net);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutHidesTheQrWhenAnUnaccountedBitcoinPaymentIncreasesTheBalance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var bitcoin = await RecordPartialBitcoinPaymentAsync(invoiceId);

        var client = _server.PayTester.HttpClient;
        var statusPath = $"/i/{invoiceId}/PIX/status";
        using var submission = await client.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, submission.StatusCode);
        Assert.Equal(1034, Assert.Single(eulen.Deposits).Body.Value<int>("amountInCents"));
        var matching = JObject.Parse(await client.GetStringAsync(statusPath, cancellationToken));
        Assert.Equal(10.34m, matching.Value<decimal>("due"));
        Assert.Equal(EulenStub.CopyPaste, matching.Value<string>("invoiceBitcoinUrl"));

        bitcoin.Status = PaymentStatus.Unaccounted;
        await _server.PayTester.GetService<PaymentService>().UpdatePayments([bitcoin]);

        var changed = JObject.Parse(await client.GetStringAsync(statusPath, cancellationToken));
        AssertPixQuoteHidden(changed, 12.34m);
        var retained = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(EulenStub.QrId, retained.QrId);
        Assert.Equal(1034, retained.ValueInCents);
        Assert.Single(eulen.Deposits);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task ReadyPixCheckoutKeepsTheInvoiceExpirationBeyondFifteenMinutes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var storeRepository = _server.PayTester.GetService<StoreRepository>();
        var expiration = TimeSpan.FromMinutes(30);
        var settings = store.GetStoreBlob();
        settings.InvoiceExpiration = expiration;
        store.SetStoreBlob(settings);
        await storeRepository.UpdateStoreBlob(store);
        Assert.Equal(expiration, (await storeRepository.FindStore(store.Id))!.GetStoreBlob().InvoiceExpiration);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);

        var client = _server.PayTester.HttpClient;
        using var submission = await client.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
            new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, submission.StatusCode);

        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(expiration, invoice.ExpirationTime - invoice.InvoiceTime);
        var beforeStatus = DateTimeOffset.UtcNow;
        var model = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", cancellationToken));
        var afterStatus = DateTimeOffset.UtcNow;
        Assert.Equal(EulenStub.CopyPaste, model.Value<string>("invoiceBitcoinUrl"));
        var remainingSeconds = model.Value<int>("expirationSeconds");
        Assert.InRange(remainingSeconds, (int)(invoice.ExpirationTime - afterStatus).TotalSeconds,
            (int)(invoice.ExpirationTime - beforeStatus).TotalSeconds);
        Assert.True(remainingSeconds > 900);
    }

    private async Task<PaymentEntity> RecordPartialBitcoinPaymentAsync(string invoiceId)
    {
        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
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
        var recorded = await _server.PayTester.GetService<PaymentService>().AddPayment(payment);
        Assert.NotNull(recorded);
        return recorded;
    }

    private static void AssertPixQuoteHidden(JObject model, decimal expectedDue)
    {
        Assert.Equal(expectedDue, model.Value<decimal>("due"));
        Assert.Equal("DepositAmountChanged", model.Value<string>("pixCheckoutState"));
        Assert.True(string.IsNullOrEmpty(model.Value<string>("address")));
        Assert.True(string.IsNullOrEmpty(model.Value<string>("invoiceBitcoinUrl")));
        Assert.True(string.IsNullOrEmpty(model.Value<string>("invoiceBitcoinUrlQR")));
        Assert.True(string.IsNullOrEmpty(model.Value<string>("pixPayerIdentificationUrl")));
    }

    private static async Task AssertPixBalanceChangeShownAsync(IPage page)
    {
        await Assertions.Expect(page.Locator("#AmountDue")).ToHaveTextAsync("10.34 BRL");
        var payment = page.Locator("#payment");
        var notice = payment.GetByRole(AriaRole.Status)
            .Filter(new() { HasTextString = "O saldo desta cobrança mudou" });
        await Assertions.Expect(notice).ToBeVisibleAsync();
        await Assertions.Expect(notice).ToContainTextAsync("outro meio de pagamento");
        await Assertions.Expect(payment.Locator(".qr-container")).ToHaveCountAsync(0);
        await Assertions.Expect(payment.GetByRole(AriaRole.Img, new() { Name = "QR Code Pix" })).ToHaveCountAsync(0);
        await Assertions.Expect(payment.GetByRole(AriaRole.Button, new() { Name = "Copiar" })).ToHaveCountAsync(0);
        await Assertions.Expect(payment.Locator($"[data-clipboard='{EulenStub.CopyPaste}']")).ToHaveCountAsync(0);
        await Assertions.Expect(payment.GetByLabel("CPF/CNPJ do pagador")).ToHaveCountAsync(0);
    }
}
