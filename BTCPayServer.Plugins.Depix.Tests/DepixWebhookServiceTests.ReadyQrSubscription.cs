using BTCPayServer.Client.Models;
using BTCPayServer.Events;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyPixCheckoutRefreshesAfterMissingTheBalanceChange(bool stallFirstStatusRequest)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var checkoutUrl = new Uri(_server.PayTester.ServerUri, $"/i/{invoiceId}/PIX").AbsoluteUri;
        var copySelector = $"#payment button[data-clipboard='{EulenStub.CopyPaste}']";

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var payer = await browser.NewPageAsync();
        await payer.GotoAsync(checkoutUrl);
        await payer.GetByLabel("CPF/CNPJ do pagador").FillAsync(FixtureTaxNumber);
        Assert.Equal(204, (await SubmitPixInBrowserAsync(payer)).Status);
        Assert.Equal(1234, Assert.Single(eulen.Deposits).Body.Value<int>("amountInCents"));
        await Assertions.Expect(payer.Locator(copySelector)).ToBeVisibleAsync();

        var observer = await browser.NewPageAsync();
        var loadingCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socketOpened = await PrepareCheckoutObserverAsync(observer);
        await DelayCheckoutScriptAsync(observer, loadingCheckout, releaseCheckout, cancellationToken);
        var firstStatusRequest = new TaskCompletionSource<IRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusRequestFailed = new TaskCompletionSource<IRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (stallFirstStatusRequest)
        {
            observer.RequestFailed += (_, request) =>
            {
                if (firstStatusRequest.Task.IsCompletedSuccessfully && request == firstStatusRequest.Task.Result)
                    statusRequestFailed.TrySetResult(request);
            };
            // Leave the first intercepted request pending so the browser must cancel it.
            await observer.RouteAsync("**/status?*paymentMethodId=PIX*", route =>
                firstStatusRequest.TrySetResult(route.Request) ? Task.CompletedTask : route.ContinueAsync());
        }

        try
        {
            var html = await observer.GotoAsync(checkoutUrl, new() { WaitUntil = WaitUntilState.Commit });
            Assert.NotNull(html);
            await loadingCheckout.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            Assert.Contains(EulenStub.CopyPaste, await html.TextAsync());

            var events = _server.PayTester.GetService<EventAggregator>();
            var balanceChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = events.Subscribe<InvoiceDataChangedEvent>(evt =>
            {
                if (evt.InvoiceId == invoiceId && evt.State.ExceptionStatus == InvoiceExceptionStatus.PaidPartial)
                    balanceChanged.TrySetResult();
            });
            var payment = await RecordPartialBitcoinPaymentAsync(invoiceId);
            var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
            events.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
            await balanceChanged.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var model = JObject.Parse(await _server.PayTester.HttpClient.GetStringAsync(
                $"/i/{invoiceId}/PIX/status", cancellationToken));
            AssertPixQuoteHidden(model, 10.34m);
            await AssertPixBalanceChangeShownAsync(payer);
        }
        finally
        {
            releaseCheckout.TrySetResult();
        }

        await OpenCheckoutObserverSocketAsync(observer, socketOpened, cancellationToken);
        await Assertions.Expect(observer.Locator(copySelector)).ToBeVisibleAsync();
        await Assertions.Expect(observer.Locator("#AmountDue")).ToHaveTextAsync("12.34 BRL");

        // The native socket opened after the payment event, so the Pix refresh must reconcile the old QR.
        await observer.Clock.RunForAsync(5000);
        if (stallFirstStatusRequest)
        {
            await firstStatusRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await observer.Clock.RunForAsync(10000);
            var failed = await statusRequestFailed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.Equal("net::ERR_ABORTED", failed.Failure);
            await observer.Clock.RunForAsync(5000);
        }
        await AssertPixBalanceChangeShownAsync(observer);
        Assert.True(await observer.EvaluateAsync<bool>("window.checkoutSocket.readyState === WebSocket.OPEN"));
        Assert.Single(eulen.Deposits);
    }
}
