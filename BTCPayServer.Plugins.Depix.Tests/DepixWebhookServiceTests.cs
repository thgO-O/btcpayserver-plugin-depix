using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.Errors;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Plugins.PointOfSale;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Apps;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NBitcoin;
using Newtonsoft.Json.Linq;
using Xunit;
using PosViewType = BTCPayServer.Plugins.PointOfSale.PosViewType;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.Depix.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
[Trait("Category", "Regtest")]
public sealed partial class DepixWebhookServiceTests : IAsyncLifetime
{
    private static readonly PaymentMethodId PixPmid = new("PIX");
    private const string FixtureClientId = "fixture-client-id";
    private const string FixtureClientSecret = "fixture-client-secret";
    private const string FixtureWebhookSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string FixtureTaxNumber = "01234567890";
    private readonly UnitTestBase _unitTestBase;
    private ServerTester _server = null!;
    private WebApplication? _liquidExplorer;

    public DepixWebhookServiceTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
    {
        _ = fixture;
        _unitTestBase = new UnitTestBase(output);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private async Task StartServerAsync(LiquidWalletStub? wallet = null, Action<IServiceCollection>? configureServices = null)
    {
        _server = _unitTestBase.CreateServerTester(scope: CreateScopePath(), newDb: true);
        _server.PayTester.ConfigureServices = configureServices;
        if (wallet is not null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _liquidExplorer = builder.Build();
            _liquidExplorer.MapGet("/v1/cryptos/LBTC/status", () => Results.Json(new
            {
                networkType = ChainName.Regtest.ToString(),
                cryptoCode = "LBTC",
                supportedCryptoCodes = new[] { "LBTC" },
                isFullySynched = true
            }));
            _liquidExplorer.MapGet("/v1/cryptos/LBTC/derivations/{strategy}/addresses/unused", (HttpRequest request, string strategy) =>
            {
                if (!string.Equals(request.Query["reserve"], "true", StringComparison.OrdinalIgnoreCase) ||
                    !wallet.Addresses.TryGetValue(strategy, out var address))
                    return Results.BadRequest();

                wallet.BeforeReserving?.Invoke();
                return Results.Json(new { address, keyPath = "0/0", feature = "Deposit" });
            });
            await _liquidExplorer.StartAsync();
            _server.PayTester.Chains.Add("LBTC");
            _server.PayTester.LBTCNBXplorerUri = new Uri(_liquidExplorer.Urls.Single());
        }
        await _server.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_server is not null)
                await _server.DisposeAsync();
        }
        finally
        {
            if (_liquidExplorer is not null)
                await _liquidExplorer.DisposeAsync();
        }
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task ApprovedWebhookCreatesPaymentAndDepixSentUpdatesExistingPayment()
    {
        await StartServerAsync();
        var storeId = await CreateStoreAsync();
        var invoice = await CreatePixInvoiceAsync(storeId, qrId: "qr-approved-1", valueInCents: 1234);
        var service = _server.PayTester.GetService<DepixService>();
        var events = _server.PayTester.GetService<EventAggregator>();
        var receivedPaymentEvents = new List<InvoiceEvent>();
        var needUpdateEvents = new List<InvoiceNeedUpdateEvent>();
        var dataChangedEvents = new List<InvoiceDataChangedEvent>();
        using var receivedPaymentSubscription = events.Subscribe<InvoiceEvent>(evt =>
        {
            if (evt.InvoiceId == invoice.Id && evt.Name == InvoiceEvent.ReceivedPayment)
                receivedPaymentEvents.Add(evt);
        });
        using var needUpdateSubscription = events.Subscribe<InvoiceNeedUpdateEvent>(evt =>
        {
            if (evt.InvoiceId == invoice.Id)
                needUpdateEvents.Add(evt);
        });
        using var dataChangedSubscription = events.Subscribe<InvoiceDataChangedEvent>(evt =>
        {
            if (evt.InvoiceId == invoice.Id)
                dataChangedEvents.Add(evt);
        });

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-approved-1",
            Status = "approved",
            ValueInCents = 1234,
            PayerName = "Alice"
        }, CancellationToken.None);

        var approvedPayment = await GetPixPaymentAsync(invoice.Id);
        Assert.Equal(PaymentStatus.Settled, approvedPayment.Status);
        var receivedPaymentEvent = Assert.Single(receivedPaymentEvents);
        Assert.Equal(approvedPayment.Id, receivedPaymentEvent.Payment.Id);
        var approvedDetails = GetPixPaymentDetails(approvedPayment);
        Assert.Equal("approved", approvedDetails.Status);
        Assert.Equal("Alice", approvedDetails.PayerName);

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-approved-1",
            Status = "depix_sent",
            ValueInCents = 1234,
            BlockchainTxId = "liquid-tx-1"
        }, CancellationToken.None);

        var invoiceAfterDepixSent = await _server.PayTester.InvoiceRepository.GetInvoice(invoice.Id);
        var payments = invoiceAfterDepixSent.GetPayments(false).Where(p => p.PaymentMethodId == PixPmid).ToList();
        var updatedPayment = Assert.Single(payments);
        var updatedDetails = GetPixPaymentDetails(updatedPayment);
        Assert.Equal("depix_sent", updatedDetails.Status);
        Assert.Equal("liquid-tx-1", updatedDetails.BlockchainTxId);
        Assert.Equal("Alice", updatedDetails.PayerName);
        Assert.Equal("depix_sent", (await GetPixPromptDetailsAsync(invoice.Id)).Status);
        Assert.Contains(needUpdateEvents, evt => evt.InvoiceId == invoice.Id);
        Assert.Contains(dataChangedEvents, evt => evt.InvoiceId == invoice.Id);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task ApprovedAfterDepixSentDoesNotDowngradeStoredStatus()
    {
        await StartServerAsync();
        var storeId = await CreateStoreAsync();
        var invoice = await CreatePixInvoiceAsync(storeId, qrId: "qr-out-of-order", valueInCents: 1234);
        var service = _server.PayTester.GetService<DepixService>();

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-out-of-order",
            Status = "depix_sent",
            ValueInCents = 1234,
            BlockchainTxId = "liquid-tx-1"
        }, CancellationToken.None);

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-out-of-order",
            Status = "approved",
            ValueInCents = 1234,
            BankTxId = "bank-tx-late",
            PayerName = "Late payer"
        }, CancellationToken.None);

        var invoiceAfterApproved = await _server.PayTester.InvoiceRepository.GetInvoice(invoice.Id);
        var payment = Assert.Single(invoiceAfterApproved.GetPayments(false), p => p.PaymentMethodId == PixPmid);
        var details = GetPixPaymentDetails(payment);
        Assert.Equal("depix_sent", details.Status);
        Assert.Equal("liquid-tx-1", details.BlockchainTxId);
        Assert.Equal("bank-tx-late", details.BankTxId);
        Assert.Equal("Late payer", details.PayerName);

        var promptDetails = await GetPixPromptDetailsAsync(invoice.Id);
        Assert.Equal("depix_sent", promptDetails.Status);
        Assert.Equal("Late payer", promptDetails.Payer?.Name);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task DuplicateWebhookWithMismatchedAmountDoesNotChangeStoredAmount()
    {
        await StartServerAsync();
        var storeId = await CreateStoreAsync();
        var invoice = await CreatePixInvoiceAsync(storeId, qrId: "qr-amount-mismatch", valueInCents: 1234);
        var service = _server.PayTester.GetService<DepixService>();

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-amount-mismatch",
            Status = "approved",
            ValueInCents = 1234,
            PayerName = "Alice"
        }, CancellationToken.None);

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-amount-mismatch",
            Status = "depix_sent",
            ValueInCents = 9999,
            BlockchainTxId = "liquid-tx-mismatch"
        }, CancellationToken.None);

        var invoiceAfterMismatch = await _server.PayTester.InvoiceRepository.GetInvoice(invoice.Id);
        var payment = Assert.Single(invoiceAfterMismatch.GetPayments(false), p => p.PaymentMethodId == PixPmid);
        var details = GetPixPaymentDetails(payment);
        Assert.Equal(12.34m, payment.Value);
        Assert.Equal("depix_sent", details.Status);
        Assert.Equal(1234, details.ValueInCents);
        Assert.Equal("liquid-tx-mismatch", details.BlockchainTxId);
        Assert.Equal("Alice", details.PayerName);

        var promptDetails = await GetPixPromptDetailsAsync(invoice.Id);
        Assert.Equal("depix_sent", promptDetails.Status);
        Assert.Equal(1234, promptDetails.ValueInCents);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task CreatedP2PInvoiceIsRestrictedToPixPaymentPrompt()
    {
        await StartServerAsync();
        var storeId = await CreateStoreAsync();
        var handlers = _server.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var pixHandler = handlers[PixPmid];
        var invoiceRepository = _server.PayTester.InvoiceRepository;
        var storeRepository = _server.PayTester.GetService<StoreRepository>();
        var store = await storeRepository.FindStore(storeId) ?? throw new InvalidOperationException("Store not found.");
        var invoice = invoiceRepository.CreateNewInvoice(storeId);
        invoice.Currency = "BRL";
        invoice.Price = 12.34m;
        invoice.AddRate(new CurrencyPair("BRL", "BRL"), 1m);
        invoice.SetPaymentPrompts(new PaymentPromptDictionary([
            new PaymentPrompt
            {
                PaymentMethodId = PixPmid,
                Currency = "BRL",
                Divisibility = 2,
                Destination = "https://example.invalid/pix.png",
                Details = JToken.FromObject(new DePixPaymentMethodDetails
                {
                    QrId = "qr-p2p-restricted",
                    P2PMode = true,
                    ValueInCents = 1234
                }, pixHandler.Serializer)
            },
            new PaymentPrompt
            {
                PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId("BTC"),
                Currency = "BRL",
                Divisibility = 2,
                Destination = "bitcoin-address",
                Details = new JObject()
            }
        ]));

        await invoiceRepository.CreateInvoiceAsync(new InvoiceCreationContext(
            store,
            store.GetStoreBlob(),
            invoice,
            new InvoiceLogs(),
            handlers,
            invoicePaymentMethodFilter: null,
            invoiceRepository));

        _server.PayTester.GetService<EventAggregator>().Publish(new InvoiceEvent(invoice, InvoiceEvent.Created));

        await TestUtils.EventuallyAsync(async () =>
        {
            var storedInvoice = await invoiceRepository.GetInvoice(invoice.Id);
            var prompt = Assert.Single(storedInvoice.GetPaymentPrompts());
            Assert.Equal(PixPmid, prompt.PaymentMethodId);
        });
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task FirstConfirmedWebhookWithMismatchedAmountUsesPromptAmount()
    {
        await StartServerAsync();
        var storeId = await CreateStoreAsync();
        var invoice = await CreatePixInvoiceAsync(storeId, qrId: "qr-first-amount-mismatch", valueInCents: 1234);
        var service = _server.PayTester.GetService<DepixService>();

        await service.ProcessWebhookAsync(storeId, new DepositWebhookBody
        {
            QrId = "qr-first-amount-mismatch",
            Status = "approved",
            ValueInCents = 9999,
            PayerName = "Alice"
        }, CancellationToken.None);

        var payment = await GetPixPaymentAsync(invoice.Id);
        Assert.Equal(12.34m, payment.Value);
        var details = GetPixPaymentDetails(payment);
        Assert.Equal("approved", details.Status);
        Assert.Null(details.ValueInCents);
        Assert.Equal("Alice", details.PayerName);

        var promptDetails = await GetPixPromptDetailsAsync(invoice.Id);
        Assert.Equal("approved", promptDetails.Status);
        Assert.Equal(1234, promptDetails.ValueInCents);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task ConfigurePromptReturnsUnavailableWhenP2PCommissionAddressCannotBeGenerated()
    {
        await StartServerAsync();
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: true);
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        var invoice = CreateInvoiceForPromptTest(store.Id);
        invoice.Metadata.AdditionalData["depixAddress"] = "buyer-depix-address";
        var config = store.GetPaymentMethodConfig(PixPmid);
        Assert.NotNull(config);
        var context = new PaymentMethodContext(
            store,
            store.GetStoreBlob(),
            config,
            handler,
            invoice,
            new InvoiceLogs(),
            _server.PayTester.InvoiceRepository);
        await context.BeforeFetchingRates();

        var ex = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => handler.ConfigurePrompt(context));
        Assert.Equal("Depix wallet not configured", ex.Message);
        Assert.Single(eulen.Logins);
        Assert.Empty(eulen.Deposits);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task AuthenticatedPixDepositSendsBearerAndPersistsTheCopyPasteQrWithoutAnImage()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        var reservedAddress = await ConfigureLiquidWalletAsync(store, wallet);
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        var repository = _server.PayTester.InvoiceRepository;
        var invoice = await CreateInactivePixInvoiceAsync(store);

        var activator = _server.PayTester.GetService<InvoiceActivator>();
        Assert.True(await activator.ActivateInvoicePaymentMethod(invoice.Id, PixPmid));

        var login = Assert.Single(eulen.Logins);
        Assert.Null(login.Authorization);
        Assert.Equal(FixtureClientId, login.Body.Value<string>("client_id"));
        Assert.Equal(FixtureClientSecret, login.Body.Value<string>("client_secret"));

        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal("Bearer", deposit.Authorization?.Scheme);
        Assert.Equal(EulenStub.AccessToken, deposit.Authorization?.Parameter);
        Assert.Equal(1234, deposit.Body.Value<int>("amountInCents"));
        Assert.Equal(reservedAddress, deposit.Body.Value<string>("depixAddress"));
        Assert.Equal(FixtureTaxNumber, deposit.Body.Value<string>("endUserTaxNumber"));

        var reloaded = await repository.GetInvoice(invoice.Id);
        var prompt = reloaded.GetPaymentPrompt(PixPmid);
        Assert.NotNull(prompt);
        Assert.True(prompt.Activated);
        Assert.Equal(EulenStub.CopyPaste, prompt.Destination);
        var details = Assert.IsType<DePixPaymentMethodDetails>(handler.ParsePaymentPromptDetails(prompt.Details));
        Assert.Equal(EulenStub.QrId, details.QrId);
        Assert.Equal(EulenStub.CopyPaste, details.CopyPaste);
        Assert.Null(details.QrImageUrl);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task MixedPointOfSaleRequestsPayerIdentificationOnlyAfterSelectingPix()
    {
        const string maskedTaxNumber = "012.345.678-90";
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        var storeBlob = store.GetStoreBlob();
        storeBlob.InvoiceExpiration = TimeSpan.FromMinutes(5);
        store.SetStoreBlob(storeBlob);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var page = await browser.NewPageAsync();
        var posUrl = new Uri(_server.PayTester.ServerUri, $"/apps/{appId}/pos/light?simple");
        await page.GotoAsync(posUrl.AbsoluteUri);
        var taxNumber = page.Locator("#PixPayerTaxNumber");
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        await page.Locator("input[name=amount]").FillAsync("12.34");
        await page.GetByRole(AriaRole.Button, new() { Name = "Pay", Exact = true }).ClickAsync();

        var amountDue = page.Locator("#AmountDue");
        await Assertions.Expect(amountDue).ToHaveTextAsync(new Regex(@"\sBTC$"));
        await Assertions.Expect(page.Locator("#payment [data-qr-value^='bitcoin:'] svg")).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        Assert.Empty(eulen.Deposits);

        var pixChoice = page.GetByRole(AriaRole.Link, new() { Name = "Pix", Exact = true });
        await pixChoice.ClickAsync();
        await Assertions.Expect(taxNumber).ToBeVisibleAsync();
        await Assertions.Expect(amountDue).ToHaveTextAsync("12.34 BRL");
        var qr = page.Locator("#payment .qr-container svg");
        var copyPaste = page.Locator($"#payment button[data-clipboard='{EulenStub.CopyPaste}']");
        await Assertions.Expect(qr).ToHaveCountAsync(0);
        await Assertions.Expect(copyPaste).ToHaveCountAsync(0);
        Assert.Empty(eulen.Deposits);

        await taxNumber.FillAsync(maskedTaxNumber);
        var result = await SubmitPixInBrowserAsync(page);
        Assert.Equal(204, result.Status);
        await Assertions.Expect(qr).ToBeVisibleAsync();
        await Assertions.Expect(copyPaste).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal(1234, deposit.Body.Value<int>("amountInCents"));
        Assert.Equal(FixtureTaxNumber, deposit.Body.Value<string>("endUserTaxNumber"));

        await page.ReloadAsync();
        await Assertions.Expect(qr).ToBeVisibleAsync();
        await Assertions.Expect(copyPaste).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        Assert.Single(eulen.Deposits);

        var invoiceId = new Uri(result.Url).Segments[^2].TrimEnd('/');
        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        Assert.NotNull(invoice);
        Assert.False(invoice.Metadata.AdditionalData?.ContainsKey("endUserTaxNumber") ?? false);
        var status = await _server.PayTester.HttpClient.GetStringAsync($"/i/{invoiceId}/PIX/status");
        Assert.InRange(JObject.Parse(status).Value<int>("expirationSeconds"), 1, 300);
        Assert.DoesNotContain($"\"{FixtureTaxNumber}\"", status, StringComparison.Ordinal);
        Assert.DoesNotContain($"\"{maskedTaxNumber}\"", status, StringComparison.Ordinal);

        var paymentReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = _server.PayTester.GetService<EventAggregator>();
        using var subscription = events.Subscribe<InvoiceEvent>(evt =>
        {
            if (evt.InvoiceId == invoiceId && evt.Name == InvoiceEvent.ReceivedPayment && evt.Payment.PaymentMethodId == PixPmid)
                paymentReceived.TrySetResult();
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
        using var webhookResponse = await _server.PayTester.HttpClient.SendAsync(webhook);
        webhookResponse.EnsureSuccessStatusCode();
        await paymentReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var payment = await GetPixPaymentAsync(invoiceId);
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.Equal(12.34m, payment.Value);
        Assert.Equal(EulenStub.QrId, GetPixPaymentDetails(payment).QrId);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutCanRetryTheSameInvoiceAfterLiquidReservationFails()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var client = _server.PayTester.HttpClient;
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };

        var reservations = 0;
        wallet.BeforeReserving = () =>
        {
            Interlocked.Increment(ref reservations);
            throw new InvalidOperationException("Temporary Liquid fixture failure.");
        };
        using var failed = await client.PostAsJsonAsync(submitUrl, submission);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(1, reservations);
        Assert.Empty(eulen.Deposits);

        wallet.BeforeReserving = null;
        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var released = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal("PayerIdentificationRequired", released.Value<string>("pixCheckoutState"));

        using var retried = await client.PostAsJsonAsync(submitUrl, submission);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        var ready = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal(EulenStub.CopyPaste, ready.Value<string>("invoiceBitcoinUrl"));
        Assert.Single(eulen.Deposits);
    }

    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnyAmountPointOfSaleOffersBitcoinWithoutPix(bool lazyPaymentMethods)
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        var blob = store.GetStoreBlob();
        blob.LazyPaymentMethods = lazyPaymentMethods;
        store.SetStoreBlob(blob);
        await ConfigureLiquidWalletAsync(store, wallet);
        var template = AppService.SerializeTemplate(
        [
            new AppItem { Id = "pay-any-amount", Title = "Pay any amount", PriceType = AppItemPriceType.Topup }
        ]);
        var appId = await CreatePointOfSaleAsync(store.Id, PosViewType.Static, template);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var page = await browser.NewPageAsync();
        var url = new Uri(_server.PayTester.ServerUri, $"/apps/{appId}/pos/static");
        await page.GotoAsync(url.AbsoluteUri);
        await page.Locator("#card_pay-any-amount button[type=submit]").ClickAsync();

        await Assertions.Expect(page.Locator("#payment [data-qr-value^='bitcoin:'] svg")).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Pix", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("#PixPayerTaxNumber")).ToHaveCountAsync(0);
        Assert.Empty(eulen.Deposits);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task DefinitivePixRefusalReopensFormInAnotherCheckoutWithoutReload()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var checkoutUrl = new Uri(_server.PayTester.ServerUri, $"/i/{invoiceId}/PIX").AbsoluteUri;

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var payer = await browser.NewPageAsync();
        var observer = await browser.NewPageAsync();
        await payer.GotoAsync(checkoutUrl);
        var payerTaxNumber = payer.Locator("#PixPayerTaxNumber");
        await payerTaxNumber.FillAsync(FixtureTaxNumber);

        var depositStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeposit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        eulen.BeforeRespondingToDepositAsync = ct =>
        {
            depositStarted.TrySetResult();
            return releaseDeposit.Task.WaitAsync(ct);
        };
        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = JsonContent.Create(new { response = new { messageCode = "BLOCKED_USER" } })
        };

        var submitted = SubmitPixInBrowserAsync(payer);
        try
        {
            await depositStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await observer.AddInitScriptAsync(script: """
                const NativeWebSocket = window.WebSocket;
                window.WebSocket = class extends NativeWebSocket {
                    constructor(...args) {
                        super(...args);
                        window.checkoutSocket = this;
                    }
                };
                """);
            await observer.GotoAsync(checkoutUrl);
            await Assertions.Expect(observer.GetByText("Aguardando a confirmação", new() { Exact = false }))
                .ToBeVisibleAsync();
            await observer.WaitForFunctionAsync("window.checkoutSocket?.readyState === WebSocket.OPEN", options: new()
            {
                Timeout = 10000
            });
            Assert.Single(eulen.Deposits);
        }
        finally
        {
            releaseDeposit.TrySetResult();
        }

        Assert.Equal(422, (await submitted).Status);
        await Assertions.Expect(payer.GetByRole(AriaRole.Alert)).ToContainTextAsync(PixRefusalMessage);
        await Assertions.Expect(payerTaxNumber).ToBeEnabledAsync();
        var observerTaxNumber = observer.Locator("#PixPayerTaxNumber");
        await Assertions.Expect(observerTaxNumber).ToBeEnabledAsync();
        Assert.True(await observer.EvaluateAsync<bool>("window.checkoutSocket?.readyState === WebSocket.OPEN"));

        await observerTaxNumber.FillAsync("11.222.333/0001-81");
        Assert.Equal(204, (await SubmitPixInBrowserAsync(observer)).Status);
        await Assertions.Expect(observer.Locator("#payment .qr-container svg")).ToBeVisibleAsync();
        await Assertions.Expect(payer.Locator("#payment .qr-container svg")).ToBeVisibleAsync();
        Assert.Equal(2, eulen.Deposits.Count);
        Assert.Equal("11222333000181", eulen.Deposits[1].Body.Value<string>("endUserTaxNumber"));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutDoesNotCreateDuplicateDepositsWhileTheOutcomeIsUnconfirmed()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        var storeBlob = store.GetStoreBlob();
        storeBlob.LazyPaymentMethods = true;
        store.SetStoreBlob(storeBlob);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var client = _server.PayTester.HttpClient;
        using var order = new HttpRequestMessage(HttpMethod.Post, $"/apps/{appId}/pos/light?amount=12.34");
        order.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var orderResponse = await client.SendAsync(order);
        orderResponse.EnsureSuccessStatusCode();
        var invoiceId = JObject.Parse(await orderResponse.Content.ReadAsStringAsync()).Value<string>("invoiceId");
        Assert.False(string.IsNullOrEmpty(invoiceId));
        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var checkout = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal("PayerIdentificationRequired", checkout.Value<string>("pixCheckoutState"));
        Assert.Empty(eulen.Deposits);

        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        using var invalid = await client.PostAsJsonAsync(submitUrl, new { endUserTaxNumber = 12345678901L });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(eulen.Deposits);

        var depositStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeposit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        eulen.BeforeRespondingToDepositAsync = ct => depositStarted.TrySetResult()
            ? releaseDeposit.Task.WaitAsync(ct)
            : Task.CompletedTask;
        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { response = new { id = EulenStub.QrId } })
        };
        var submission = new { endUserTaxNumber = "11.222.333/0001-81" };
        var firstSubmission = client.PostAsJsonAsync(submitUrl, submission);
        try
        {
            await depositStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var duplicateTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var duplicate = await HttpClientJsonExtensions.PostAsJsonAsync(
                client, submitUrl, submission, duplicateTimeout.Token);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Single(eulen.Deposits);
        }
        finally
        {
            releaseDeposit.TrySetResult();
        }

        using var first = await firstSubmission;
        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        using var retry = await client.PostAsJsonAsync(submitUrl, submission);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        var reloaded = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal("DepositPending", reloaded.Value<string>("pixCheckoutState"));
        Assert.True(string.IsNullOrEmpty(reloaded.Value<string>("invoiceBitcoinUrl")));
        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal("11222333000181", deposit.Body.Value<string>("endUserTaxNumber"));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task AuthenticatedP2PPixActivationSendsBuyerDestinationAndReservedSellerCommission()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var network = _server.PayTester.GetService<BTCPayNetworkProvider>().GetNetwork<BTCPayNetwork>(DePixPlugin.DePixCryptoCode);
        Assert.NotNull(network);
        var buyerAddress = new Key().PubKey.WitHash.GetAddress(network.NBitcoinNetwork).ToString();
        var normalSplitAddress = new Key().PubKey.WitHash.GetAddress(network.NBitcoinNetwork).ToString();
        var store = await CreatePixStoreAsync(p2pMode: true, normalSplitAddress: normalSplitAddress);
        var sellerAddress = await ConfigureLiquidWalletAsync(store, wallet);
        var invoice = await CreateInactivePixInvoiceAsync(store, buyerAddress);

        var activator = _server.PayTester.GetService<InvoiceActivator>();
        Assert.True(await activator.ActivateInvoicePaymentMethod(invoice.Id, PixPmid));

        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal(buyerAddress, deposit.Body.Value<string>("depixAddress"));
        Assert.Equal(sellerAddress, deposit.Body.Value<string>("depixSplitAddress"));
        Assert.Equal("5%", deposit.Body.Value<string>("splitFee"));
        var details = await GetPixPromptDetailsAsync(invoice.Id);
        Assert.True(details.P2PMode);
        Assert.Equal(buyerAddress, details.DepixAddress);
        Assert.Equal(sellerAddress, details.DepixSplitAddress);
        Assert.Equal("5%", details.P2PCommissionPercent);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixActivationHonorsDepositRetryAfterForAnotherCredentialOnTheSamePartner()
    {
        const string samePartnerClient = "fixture-second-client";
        const string unrelatedClient = "fixture-unrelated-client";
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        eulen.LoginTokens[samePartnerClient] = EulenStub.AccessTokenFor("fixture-partner", "second-signature");
        var unrelatedToken = EulenStub.AccessTokenFor("fixture-unrelated-partner", "unrelated-signature");
        eulen.LoginTokens[unrelatedClient] = unrelatedToken;
        var firstStore = await CreatePixStoreAsync(p2pMode: false);
        var samePartnerStore = await CreatePixStoreAsync(p2pMode: false, clientId: samePartnerClient);
        var unrelatedStore = await CreatePixStoreAsync(p2pMode: false, clientId: unrelatedClient);
        await ConfigureLiquidWalletAsync(firstStore, wallet);
        await ConfigureLiquidWalletAsync(samePartnerStore, wallet);
        await ConfigureLiquidWalletAsync(unrelatedStore, wallet);
        var firstInvoice = await CreateInactivePixInvoiceAsync(firstStore);
        var samePartnerInvoice = await CreateInactivePixInvoiceAsync(samePartnerStore);
        var unrelatedInvoice = await CreateInactivePixInvoiceAsync(unrelatedStore);
        using var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
        eulen.NextDepositResponse = throttled;

        var activator = _server.PayTester.GetService<InvoiceActivator>();
        Assert.False(await activator.ActivateInvoicePaymentMethod(firstInvoice.Id, PixPmid));
        Assert.Equal(EulenStub.AccessToken, Assert.Single(eulen.Deposits).Authorization?.Parameter);

        Assert.False(await activator.ActivateInvoicePaymentMethod(samePartnerInvoice.Id, PixPmid));
        Assert.Single(eulen.Deposits);
        Assert.Equal(new[] { FixtureClientId, samePartnerClient },
            eulen.Logins.Select(login => login.Body.Value<string>("client_id")));

        Assert.True(await activator.ActivateInvoicePaymentMethod(unrelatedInvoice.Id, PixPmid));
        Assert.Equal(new[] { EulenStub.AccessToken, unrelatedToken },
            eulen.Deposits.Select(deposit => deposit.Authorization?.Parameter));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixActivationRefreshesTheAccessTokenAfterADepositRejectsIt()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var firstInvoice = await CreateInactivePixInvoiceAsync(store);
        var secondInvoice = await CreateInactivePixInvoiceAsync(store);
        using var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        eulen.NextDepositResponse = unauthorized;

        var activator = _server.PayTester.GetService<InvoiceActivator>();
        Assert.False(await activator.ActivateInvoicePaymentMethod(firstInvoice.Id, PixPmid));
        Assert.Equal(EulenStub.AccessToken, Assert.Single(eulen.Deposits).Authorization?.Parameter);
        Assert.Empty(eulen.Refreshes);

        Assert.True(await activator.ActivateInvoicePaymentMethod(secondInvoice.Id, PixPmid));
        Assert.Single(eulen.Logins);
        Assert.Equal(EulenStub.RefreshToken, Assert.Single(eulen.Refreshes).Body.Value<string>("refresh_token"));
        Assert.Equal(new[] { EulenStub.AccessToken, EulenStub.RefreshedAccessToken },
            eulen.Deposits.Select(deposit => deposit.Authorization?.Parameter));
    }

    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigurePromptRechecksPartnerCooldownBeforeSendingDeposit(bool duringClientCreation)
    {
        var wallet = new LiquidWalletStub();
        var clock = new CooldownTestClock();
        var logs = new CheckoutErrorLogger<PixPaymentMethodHandler>();
        await StartServerAsync(wallet, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<EulenClient>(provider =>
                new EulenClient(provider.GetRequiredService<IHttpClientFactory>(), clock)));
            services.AddSingleton<ILogger<PixPaymentMethodHandler>>(logs);
        });
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        var auth = _server.PayTester.GetService<EulenClient>();
        await ConfigureLiquidWalletAsync(store, wallet);
        void DeferForSamePartner()
        {
            Assert.Single(eulen.Logins);
            auth.DeferDeposits("other-client-on-same-partner", FixtureClientSecret, EulenStub.AccessToken, TimeSpan.FromMinutes(1));
        }
        if (duringClientCreation)
        {
            var options = _server.PayTester.GetService<IOptionsMonitor<HttpClientFactoryOptions>>();
            options.Get(EulenClient.HttpClientName).HttpClientActions.Add(_ =>
            {
                // Skip the login client and register the wait during creation of the deposit client.
                if (eulen.Logins.Count > 0)
                    DeferForSamePartner();
            });
        }
        else
        {
            wallet.BeforeReserving = DeferForSamePartner;
        }
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        var config = store.GetPaymentMethodConfig(PixPmid);
        Assert.NotNull(config);
        var context = new PaymentMethodContext(store, store.GetStoreBlob(), config,
            handler, CreateInvoiceForPromptTest(store.Id), new InvoiceLogs(), _server.PayTester.InvoiceRepository);
        await context.BeforeFetchingRates();

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => handler.ConfigurePrompt(context));

        Assert.Equal(PixCooldownMessage, error.Message);
        Assert.Null(error.StatusCode);
        Assert.False(error.OutcomeUnconfirmed);
        Assert.Equal(TimeSpan.FromMinutes(1), error.RetryAfter);
        const string diagnostic = "A local Eulen Pix deposit cooldown is active. Retry in 60 seconds.";
        Assert.Equal(diagnostic, error.DiagnosticMessage);
        var serverLog = Assert.Single(logs.Messages, message => message.Contains(context.InvoiceEntity.Id, StringComparison.Ordinal) &&
            message.Contains(diagnostic, StringComparison.Ordinal));
        AssertPrivateProviderDiagnostics(error.Message, serverLog, diagnostic);
        Assert.Empty(eulen.Deposits);
        Assert.Single(eulen.Logins);
        Assert.Empty(eulen.Refreshes);
    }

    private async Task<string> ConfigureLiquidWalletAsync(StoreData store, LiquidWalletStub wallet)
    {
        var handlers = _server.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var network = _server.PayTester.GetService<BTCPayNetworkProvider>().GetNetwork<BTCPayNetwork>(DePixPlugin.DePixCryptoCode);
        Assert.NotNull(network);
        var derivation = network.NBXplorerNetwork.DerivationStrategyFactory.CreateDirectDerivationStrategy(new ExtKey().Neuter());
        store.SetPaymentMethodConfig(handlers[DePixPlugin.DePixPmid], new DerivationSchemeSettings(derivation, network));
        var blob = store.GetStoreBlob();
        blob.SetExcluded(DePixPlugin.DePixPmid, false);
        store.SetStoreBlob(blob);
        await _server.PayTester.GetService<StoreRepository>().UpdateStore(store);

        var script = derivation.GetDerivation(new KeyPath("0/0")).ScriptPubKey;
        var address = script.GetDestinationAddress(network.NBitcoinNetwork);
        Assert.NotNull(address);
        var reservedAddress = address.ToString();
        wallet.Addresses.Add(derivation.ToString(), reservedAddress);
        return reservedAddress;
    }

    private sealed class LiquidWalletStub
    {
        public Dictionary<string, string> Addresses { get; } = new();
        public Action? BeforeReserving { get; set; }
    }

    private EulenStub StubEulen()
    {
        var eulen = new EulenStub();
        var options = _server.PayTester.GetService<IOptionsMonitor<HttpClientFactoryOptions>>();
        options.Get(EulenClient.HttpClientName).HttpMessageHandlerBuilderActions.Add(builder =>
        {
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = eulen;
        });
        return eulen;
    }

    private static Task<IBrowser> LaunchCheckoutBrowserAsync(IPlaywright playwright) =>
        playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            ExecutablePath = Environment.GetEnvironmentVariable("PLAYWRIGHT_EXECUTABLE")
        });

    private static Task<IResponse> SubmitPixInBrowserAsync(IPage page) =>
        page.RunAndWaitForResponseAsync(
            () => page.GetByRole(AriaRole.Button, new() { Name = "Gerar QR Pix", Exact = true }).ClickAsync(),
            response => response.Request.Method == "POST" && response.Url.Contains("/depix/checkout/", StringComparison.Ordinal));

    private async Task<string> CreatePosInvoiceAsync(string appId)
    {
        using var order = new HttpRequestMessage(HttpMethod.Post, $"/apps/{appId}/pos/light?amount=12.34");
        order.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _server.PayTester.HttpClient.SendAsync(order);
        response.EnsureSuccessStatusCode();
        var invoiceId = JObject.Parse(await response.Content.ReadAsStringAsync()).Value<string>("invoiceId");
        Assert.False(string.IsNullOrEmpty(invoiceId));
        return invoiceId;
    }

    private async Task<string> CreatePointOfSaleAsync(string storeId, PosViewType defaultView = PosViewType.Light,
        string? template = null, string? formId = null)
    {
        var app = new AppData
        {
            StoreDataId = storeId,
            Name = "Payment POS",
            AppType = PointOfSaleAppType.AppType
        };
        var settings = new PointOfSaleSettings { Currency = "BRL", DefaultView = defaultView, FormId = formId };
        if (template is not null)
            settings.Template = template;
        app.SetSettings(settings);
        await _server.PayTester.GetService<AppService>().UpdateOrCreateApp(app);
        return app.Id;
    }

    private async Task<StoreData> CreatePixStoreAsync(
        bool p2pMode, string clientId = FixtureClientId, string? normalSplitAddress = null, bool configureBitcoin = false)
    {
        var storeId = await CreateStoreAsync(configureBitcoin);
        var repository = _server.PayTester.GetService<StoreRepository>();
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        var protector = _server.PayTester.GetService<ISecretProtector>();
        var store = await repository.FindStore(storeId) ?? throw new InvalidOperationException("Store not found.");
        store.SetPaymentMethodConfig(handler, new PixPaymentMethodConfig
        {
            ClientId = clientId,
            EncryptedClientSecret = protector.Protect(FixtureClientSecret),
            WebhookSecretHashHex = BTCPayServer.Plugins.Depix.Services.Utils.ComputeSecretHash(FixtureWebhookSecret),
            IsEnabled = true,
            P2PMode = p2pMode,
            P2PCommissionPercent = p2pMode ? "5%" : null,
            DepixSplitAddress = normalSplitAddress,
            SplitFee = normalSplitAddress is null ? null : "2%"
        });
        var storeBlob = store.GetStoreBlob();
        storeBlob.SetExcluded(PixPmid, false);
        if (configureBitcoin)
        {
            store.SetDefaultPaymentId(PaymentTypes.CHAIN.GetPaymentMethodId("BTC"));
            var rateSettings = storeBlob.GetOrCreateRateSettings(fallback: false);
            rateSettings.RateScripting = true;
            rateSettings.RateScript = "BTC_BRL = 100000;";
        }
        store.SetStoreBlob(storeBlob);
        await repository.UpdateStore(store);
        return store;
    }

    private InvoiceEntity CreateInvoiceForPromptTest(string storeId)
    {
        var invoice = _server.PayTester.InvoiceRepository.CreateNewInvoice(storeId);
        invoice.Currency = "BRL";
        invoice.Price = 12.34m;
        invoice.AddRate(new CurrencyPair("BRL", "BRL"), 1m);
        invoice.Metadata = new InvoiceMetadata
        {
            AdditionalData = new Dictionary<string, JToken> { ["endUserTaxNumber"] = FixtureTaxNumber }
        };
        invoice.UpdateTotals();
        return invoice;
    }

    private async Task<InvoiceEntity> CreateInactivePixInvoiceAsync(StoreData store, string? buyerAddress = null)
    {
        var invoice = CreateInvoiceForPromptTest(store.Id);
        if (buyerAddress is not null)
            invoice.Metadata.AdditionalData["depixAddress"] = buyerAddress;
        invoice.SetPaymentPrompt(PixPmid, new PaymentPrompt { Currency = "BRL", Divisibility = 2, Inactive = true });
        var invoiceRepository = _server.PayTester.InvoiceRepository;
        await invoiceRepository.CreateInvoiceAsync(new InvoiceCreationContext(
            store, store.GetStoreBlob(), invoice, new InvoiceLogs(),
            _server.PayTester.GetService<PaymentMethodHandlerDictionary>(), invoicePaymentMethodFilter: null, invoiceRepository));
        return invoice;
    }

    private sealed class EulenStub : HttpMessageHandler
    {
        public static readonly string AccessToken = AccessTokenFor("fixture-partner", "fixture-signature");
        public static readonly string RefreshedAccessToken = AccessTokenFor("fixture-partner", "refresh-signature");
        public const string RefreshToken = "fixture-refresh";
        public const string QrId = "authenticated-deposit";
        public const string CopyPaste = "000201-depix-fixture";

        public List<CapturedRequest> Logins { get; } = [];
        public List<CapturedRequest> Refreshes { get; } = [];
        public List<CapturedRequest> Deposits { get; } = [];
        public Dictionary<string, string> LoginTokens { get; } = new();
        public Func<CancellationToken, Task>? BeforeRespondingToDepositAsync { get; set; }
        public Func<CancellationToken, Task>? BeforeRespondingToRefreshAsync { get; set; }
        public HttpResponseMessage? NextRefreshResponse { get; set; }
        public HttpResponseMessage? NextDepositResponse { get; set; }

        public static string AccessTokenFor(string partner, string signature) =>
            $"eyJhbGciOiJSUzI1NiJ9.{Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { sub = partner }))}.{signature}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var captured = new CapturedRequest(request.Headers.Authorization, body);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v2/auth/login":
                    Logins.Add(captured);
                    var clientId = body.Value<string>("client_id") ?? throw new InvalidOperationException("Missing fixture client ID.");
                    return AuthenticationResponse(LoginTokens.GetValueOrDefault(clientId, AccessToken), RefreshToken);
                case "/api/v2/auth/refresh":
                    Refreshes.Add(captured);
                    if (BeforeRespondingToRefreshAsync is not null)
                        await BeforeRespondingToRefreshAsync(cancellationToken);
                    if (NextRefreshResponse is { } refreshResponse)
                    {
                        NextRefreshResponse = null;
                        return refreshResponse;
                    }
                    return AuthenticationResponse(RefreshedAccessToken, "fixture-rotated-refresh");
                case "/api/deposit":
                    Deposits.Add(captured);
                    if (BeforeRespondingToDepositAsync is not null)
                        await BeforeRespondingToDepositAsync(cancellationToken);
                    if (NextDepositResponse is { } response)
                    {
                        NextDepositResponse = null;
                        return response;
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { response = new { id = QrId, qrCopyPaste = CopyPaste } })
                    };
                default:
                    throw new InvalidOperationException($"Unexpected Eulen fixture route: {request.RequestUri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage AuthenticationResponse(string accessToken, string refreshToken) =>
            new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    access_token = accessToken,
                    refresh_token = refreshToken,
                    expires_in = 120,
                    refresh_expires_in = 3600,
                    scope = new[] { "deposit" }
                })
            };
    }

    private sealed record CapturedRequest(AuthenticationHeaderValue? Authorization, JObject Body);

    private async Task<string> CreateStoreAsync(bool configureBitcoin = false)
    {
        var account = _server.NewAccount();
        await account.RegisterAsync(isAdmin: true);
        await account.CreateStoreAsync();
        if (configureBitcoin)
            await account.RegisterDerivationSchemeAsync("BTC");
        return account.StoreId;
    }

    private async Task<InvoiceEntity> CreatePixInvoiceAsync(
        string storeId,
        string qrId,
        int valueInCents)
    {
        var storeRepository = _server.PayTester.GetService<StoreRepository>();
        var handlers = _server.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var handler = handlers[PixPmid];
        var invoiceRepository = _server.PayTester.InvoiceRepository;
        var store = await storeRepository.FindStore(storeId) ?? throw new InvalidOperationException("Store not found.");

        var invoice = invoiceRepository.CreateNewInvoice(storeId);
        invoice.Currency = "BRL";
        invoice.Price = valueInCents / 100m;
        invoice.AddRate(new CurrencyPair("BRL", "BRL"), 1m);
        var details = new DePixPaymentMethodDetails
        {
            QrId = qrId,
            Status = "pending",
            ValueInCents = valueInCents
        };

        invoice.SetPaymentPrompt(PixPmid, new PaymentPrompt
        {
            Currency = "BRL",
            Divisibility = 2,
            Destination = "https://example.invalid/pix.png",
            Details = JToken.FromObject(details, handler.Serializer)
        });

        await invoiceRepository.CreateInvoiceAsync(new InvoiceCreationContext(
            store,
            store.GetStoreBlob(),
            invoice,
            new InvoiceLogs(),
            handlers,
            invoicePaymentMethodFilter: null,
            invoiceRepository));

        return invoice;
    }

    private async Task<PaymentEntity> GetPixPaymentAsync(string invoiceId)
    {
        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        return Assert.Single(invoice.GetPayments(false), p => p.PaymentMethodId == PixPmid);
    }

    private DePixPaymentData GetPixPaymentDetails(PaymentEntity payment)
    {
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        return payment.GetDetails<DePixPaymentData>(handler) ?? throw new InvalidOperationException("Missing Pix payment details.");
    }

    private async Task<DePixPaymentMethodDetails> GetPixPromptDetailsAsync(string invoiceId)
    {
        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        var prompt = invoice.GetPaymentPrompt(PixPmid) ?? throw new InvalidOperationException("Missing Pix prompt.");
        var handler = _server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PixPmid];
        return handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails ??
               throw new InvalidOperationException("Missing Pix prompt details.");
    }

    private static string CreateScopePath()
    {
        return Path.Combine(Path.GetTempPath(), "depix-webhook-service", Guid.NewGuid().ToString("N"));
    }
}
