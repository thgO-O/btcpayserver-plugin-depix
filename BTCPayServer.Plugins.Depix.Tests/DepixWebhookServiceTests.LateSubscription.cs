using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PendingPixCheckoutRefreshesAfterMissingTheQrNotification()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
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
        await payer.Locator("#PixPayerTaxNumber").FillAsync(FixtureTaxNumber);

        var depositStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeposit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        eulen.BeforeRespondingToDepositAsync = cancellation =>
        {
            depositStarted.TrySetResult();
            return releaseDeposit.Task.WaitAsync(cancellation);
        };

        var loadingCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socketOpened = await PrepareCheckoutObserverAsync(observer);
        await DelayCheckoutScriptAsync(observer, loadingCheckout, releaseCheckout, cancellationToken);

        var submitted = SubmitPixInBrowserAsync(payer);
        try
        {
            await depositStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            var html = await observer.GotoAsync(checkoutUrl, new() { WaitUntil = WaitUntilState.Commit });
            Assert.NotNull(html);
            await loadingCheckout.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            Assert.Contains("\"pixCheckoutState\":\"DepositPending\"", await html.TextAsync());

            releaseDeposit.TrySetResult();
            Assert.Equal(204, (await submitted).Status);
        }
        finally
        {
            releaseDeposit.TrySetResult();
            releaseCheckout.TrySetResult();
        }

        await OpenCheckoutObserverSocketAsync(observer, socketOpened, cancellationToken);
        await Assertions.Expect(observer.GetByText("Aguardando a confirmação", new() { Exact = false }))
            .ToBeVisibleAsync();

        // The BTCPay fallback skips its status request now that the native socket is open.
        await observer.Clock.RunForAsync(2000);
        await Assertions.Expect(observer.Locator($"#payment button[data-clipboard='{EulenStub.CopyPaste}']"))
            .ToBeVisibleAsync(new() { Timeout = 10000 });
        Assert.True(await observer.EvaluateAsync<bool>("window.checkoutSocket.readyState === WebSocket.OPEN"));
        Assert.Single(eulen.Deposits);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task EditablePixCheckoutRefreshesAfterMissingTheFinalRefusalNotification()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var checkoutUrl = new Uri(_server.PayTester.ServerUri, $"/i/{invoiceId}/PIX").AbsoluteUri;

        async Task<HttpStatusCode> RefuseDocumentAsync()
        {
            eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = JsonContent.Create(new { response = new { messageCode = "END_USER_NOT_FOUND" } })
            };
            using var response = await _server.PayTester.HttpClient.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix",
                new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await RefuseDocumentAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await RefuseDocumentAsync());
        Assert.Equal(2, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var observer = await browser.NewPageAsync();
        var loadingCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socketOpened = await PrepareCheckoutObserverAsync(observer);
        await DelayCheckoutScriptAsync(observer, loadingCheckout, releaseCheckout, cancellationToken);

        try
        {
            var html = await observer.GotoAsync(checkoutUrl, new() { WaitUntil = WaitUntilState.Commit });
            Assert.NotNull(html);
            await loadingCheckout.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            Assert.Contains("\"pixCheckoutState\":\"PayerIdentificationRequired\"", await html.TextAsync());
            Assert.Equal(HttpStatusCode.TooManyRequests, await RefuseDocumentAsync());
            Assert.Equal(3, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);
        }
        finally
        {
            releaseCheckout.TrySetResult();
        }

        await OpenCheckoutObserverSocketAsync(observer, socketOpened, cancellationToken);
        await Assertions.Expect(observer.GetByLabel("CPF/CNPJ do pagador")).ToBeVisibleAsync();

        // The open native socket missed the refusal event, so only the plugin's status request can update this tab.
        await observer.Clock.RunForAsync(5000);
        await AssertPixRefusalLimitShownAsync(observer);
        Assert.True(await observer.EvaluateAsync<bool>("window.checkoutSocket.readyState === WebSocket.OPEN"));
        Assert.Equal(3, eulen.Deposits.Count);
    }

    private static Task DelayCheckoutScriptAsync(IPage page, TaskCompletionSource loadingCheckout,
        TaskCompletionSource releaseCheckout, CancellationToken cancellationToken) =>
        page.RouteAsync("**/checkout/checkout.js*", async route =>
        {
            loadingCheckout.TrySetResult();
            await releaseCheckout.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            await route.ContinueAsync();
        });

    private static async Task<TaskCompletionSource> PrepareCheckoutObserverAsync(IPage page)
    {
        var socketOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAt = DateTime.UtcNow;
        await page.Clock.InstallAsync(new() { Time = pausedAt.AddMinutes(-1).ToString("O") });
        await page.Clock.PauseAtAsync(pausedAt);
        await page.ExposeFunctionAsync("notifyCheckoutSocketOpened", () =>
        {
            socketOpened.TrySetResult();
        });
        await page.AddInitScriptAsync(script: """
            const NativeWebSocket = window.WebSocket;
            window.WebSocket = class extends NativeWebSocket {
                constructor(...args) {
                    super(...args);
                    if (this.url.includes("/status/ws")) {
                        window.checkoutSocket = this;
                        this.addEventListener("open", () => window.notifyCheckoutSocketOpened(), { once: true });
                    }
                }
            };
            """);
        return socketOpened;
    }

    private static async Task OpenCheckoutObserverSocketAsync(IPage observer, TaskCompletionSource socketOpened,
        CancellationToken cancellationToken)
    {
        await observer.WaitForLoadStateAsync(LoadState.Load);
        // Let checkout initialization complete without advancing any of the status polls.
        await observer.Clock.RunForAsync(100);
        await socketOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }
}
