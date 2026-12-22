using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutLetsPayerCorrectTaxNumberWithinThePublicRateLimit()
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var nextInvoiceId = await CreatePosInvoiceAsync(appId);
        var lastInvoiceId = await CreatePosInvoiceAsync(appId);

        // Allow an initial attempt and one immediate correction without waiting for a budget refill.
        _server.PayTester.GetService<IRateLimitService>().SetZone(
            $"zone={ZoneLimits.PublicInvoices} rate=1r/d burst=2 nodelay");
        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { response = new { errorMessage = "Invalid payer identification" } })
        };

        var client = _server.PayTester.HttpClient;
        var checkoutUrl = $"/depix/checkout/{invoiceId}/pix";
        using var refused = await client.PostAsJsonAsync(checkoutUrl, new { endUserTaxNumber = FixtureTaxNumber });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var correctedTaxNumber = new { endUserTaxNumber = "11.222.333/0001-81" };
        using var corrected = await client.PostAsJsonAsync(checkoutUrl, correctedTaxNumber);
        Assert.Equal(HttpStatusCode.NoContent, corrected.StatusCode);

        using var throttled = await client.PostAsJsonAsync($"/depix/checkout/{nextInvoiceId}/pix", correctedTaxNumber);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.Equal(2, eulen.Deposits.Count);
        var nextCheckout = JObject.Parse(await client.GetStringAsync($"/i/{nextInvoiceId}/PIX/status"));
        Assert.Equal("PayerIdentificationRequired", nextCheckout.Value<string>("pixCheckoutState"));

        using var otherOrigin = CreateSecondLoopbackCheckoutClient();
        using var admitted = await otherOrigin.PostAsJsonAsync($"/depix/checkout/{nextInvoiceId}/pix", correctedTaxNumber);
        Assert.Equal(HttpStatusCode.NoContent, admitted.StatusCode);
        var readyCheckout = JObject.Parse(await otherOrigin.GetStringAsync($"/i/{nextInvoiceId}/PIX/status"));
        Assert.Equal(EulenStub.CopyPaste, readyCheckout.Value<string>("invoiceBitcoinUrl"));

        using var stillThrottled = await client.PostAsJsonAsync($"/depix/checkout/{lastInvoiceId}/pix", correctedTaxNumber);
        Assert.Equal(HttpStatusCode.TooManyRequests, stillThrottled.StatusCode);
        Assert.Equal(3, eulen.Deposits.Count);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutLimitsDefinitiveRefusalsPerInvoiceAcrossOrigins()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var nextInvoiceId = await CreatePosInvoiceAsync(appId);
        var checkoutUrl = $"/depix/checkout/{invoiceId}/pix";
        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var client = _server.PayTester.HttpClient;
        using var otherOrigin = CreateSecondLoopbackCheckoutClient();
        var submission = new { endUserTaxNumber = FixtureTaxNumber };

        async Task<HttpStatusCode> RefuseDocumentAsync(HttpClient origin)
        {
            eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = JsonContent.Create(new { response = new { errorMessage = "Invalid payer identification" } })
            };
            using var response = await origin.PostAsJsonAsync(checkoutUrl, submission, options: null, cancellationToken);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await RefuseDocumentAsync(client));
        Assert.Equal(1, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);

        var temporaryRefusal = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        temporaryRefusal.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        eulen.NextDepositResponse = temporaryRefusal;
        using var deferred = await otherOrigin.PostAsJsonAsync(checkoutUrl, submission, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, deferred.StatusCode);
        Assert.Equal(TimeSpan.Zero, deferred.Headers.RetryAfter?.Delta);
        var retryable = JObject.Parse(await client.GetStringAsync(statusUrl, cancellationToken));
        Assert.Equal("PayerIdentificationRequired", retryable.Value<string>("pixCheckoutState"));
        Assert.Equal(1, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await RefuseDocumentAsync(otherOrigin));
        Assert.Equal(2, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var pageUrl = new Uri(_server.PayTester.ServerUri, $"/i/{invoiceId}/PIX").AbsoluteUri;
        var observer = await browser.NewPageAsync();
        var serverPingReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        observer.WebSocket += (_, socket) =>
        {
            if (!new Uri(socket.Url).AbsolutePath.EndsWith("/status/ws", StringComparison.Ordinal))
                return;

            socket.FrameReceived += (_, frame) =>
            {
                if (frame.Text == "ping")
                    serverPingReceived.TrySetResult();
            };
        };
        var socketOpened = await PrepareCheckoutObserverAsync(observer);
        await observer.GotoAsync(pageUrl);
        await OpenCheckoutObserverSocketAsync(observer, socketOpened, cancellationToken);
        await Assertions.Expect(observer.GetByLabel("CPF/CNPJ do pagador")).ToBeVisibleAsync();
        // After subscribing, BTCPay sends its first ping at 30 seconds. The page ignores it without fetching status.
        await serverPingReceived.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, await RefuseDocumentAsync(client));
        // The observer's clock is still paused, so neither checkout poll can cover a lost event.
        await AssertPixRefusalLimitShownAsync(observer);
        Assert.Equal(3, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);
        Assert.Equal(4, eulen.Deposits.Count);

        var exhausted = JObject.Parse(await otherOrigin.GetStringAsync(statusUrl, cancellationToken));
        Assert.Equal("PayerIdentificationAttemptsExhausted", exhausted.Value<string>("pixCheckoutState"));
        Assert.Null(exhausted.Value<string>("pixPayerIdentificationUrl"));
        Assert.True(string.IsNullOrEmpty(exhausted.Value<string>("invoiceBitcoinUrl")));
        using var blocked = await otherOrigin.PostAsJsonAsync(checkoutUrl, submission, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(4, eulen.Deposits.Count);

        var page = await browser.NewPageAsync();
        await page.GotoAsync(pageUrl);
        await AssertPixRefusalLimitShownAsync(page);

        using var admitted = await otherOrigin.PostAsJsonAsync($"/depix/checkout/{nextInvoiceId}/pix", submission, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, admitted.StatusCode);
        Assert.Equal(5, eulen.Deposits.Count);
        var ready = JObject.Parse(await otherOrigin.GetStringAsync($"/i/{nextInvoiceId}/PIX/status", cancellationToken));
        Assert.Equal(EulenStub.CopyPaste, ready.Value<string>("invoiceBitcoinUrl"));
    }

    private static async Task AssertPixRefusalLimitShownAsync(IPage page)
    {
        var payment = page.Locator("#payment");
        var limitMessage = payment.GetByRole(AriaRole.Status)
            .Filter(new() { HasTextString = "Limite de tentativas de Pix atingido nesta cobrança." });
        await Assertions.Expect(limitMessage).ToBeVisibleAsync();
        await Assertions.Expect(limitMessage).ToContainTextAsync("Escolha outro meio de pagamento ou peça uma nova cobrança.");
        await Assertions.Expect(payment.GetByLabel("CPF/CNPJ do pagador")).ToHaveCountAsync(0);
        await Assertions.Expect(payment.Locator(".qr-container")).ToHaveCountAsync(0);
        await Assertions.Expect(payment.GetByRole(AriaRole.Img, new() { Name = "QR Code Pix" })).ToHaveCountAsync(0);
    }

    // Connect from a second loopback address so Kestrel sees a distinct remote IP.
    private HttpClient CreateSecondLoopbackCheckoutClient() =>
        new(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }) { BaseAddress = _server.PayTester.ServerUriWithIP };
}
