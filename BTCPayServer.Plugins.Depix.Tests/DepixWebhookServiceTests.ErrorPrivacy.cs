using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BTCPayServer.Abstractions.Form;
using BTCPayServer.Data;
using BTCPayServer.Forms;
using BTCPayServer.Plugins.Depix.Controllers;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    private const string PixRefusalMessage = "Não foi possível gerar o Pix. Tente novamente ou escolha outro meio de pagamento.";
    private const string PixCooldownMessage = "O Pix está temporariamente indisponível. Aguarde um pouco e tente novamente.";
    private const string PrivateProviderData = "fixture-private-provider-body";

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutKeepsProviderErrorDetailsInServerLogs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var logs = new CheckoutErrorLogger<PixCheckoutController>();
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet, services => services.AddSingleton<ILogger<PixCheckoutController>>(logs));
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var client = _server.PayTester.HttpClient;
        var submission = new { endUserTaxNumber = FixtureTaxNumber };

        var invalidInvoiceId = await CreatePosInvoiceAsync(appId);
        using var invalid = await client.PostAsJsonAsync($"/depix/checkout/{invalidInvoiceId}/pix",
            new { endUserTaxNumber = "123" }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        AssertPublicErrorMessage(await invalid.Content.ReadAsStringAsync(cancellationToken),
            "Informe um CPF com 11 dígitos ou um CNPJ com 14 caracteres e dois dígitos no final.");
        Assert.Empty(eulen.Deposits);

        async Task VerifyErrorAsync(HttpStatusCode providerStatus, object providerBody, HttpStatusCode expectedStatus,
            string expectedMessage, string[] diagnosticParts, TimeSpan? retryAfter = null)
        {
            var invoiceId = await CreatePosInvoiceAsync(appId);
            using var providerResponse = new HttpResponseMessage(providerStatus) { Content = JsonContent.Create(providerBody) };
            if (retryAfter is { } delay)
                providerResponse.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
            var (requestId, nonce) = AddProviderTraceHeaders(providerResponse);
            var previousDeposits = eulen.Deposits.Count;
            eulen.NextDepositResponse = providerResponse;

            using var response = await client.PostAsJsonAsync($"/depix/checkout/{invoiceId}/pix", submission, options: null, cancellationToken);
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.Equal(retryAfter, response.Headers.RetryAfter?.Delta);
            var publicBody = await response.Content.ReadAsStringAsync(cancellationToken);
            AssertPublicErrorMessage(publicBody, expectedMessage);
            Assert.Equal(previousDeposits + 1, eulen.Deposits.Count);

            var serverLog = Assert.Single(logs.Messages, message => message.Contains(invoiceId, StringComparison.Ordinal) &&
                message.Contains(requestId, StringComparison.Ordinal));
            AssertPrivateProviderDiagnostics(publicBody, serverLog,
                [requestId, nonce, $"HTTP {(int)providerStatus}", .. diagnosticParts]);
        }

        await VerifyErrorAsync((HttpStatusCode)520,
            new { response = new { messageCode = "INVALID_PARAMETER", errorMessage = PrivateProviderData } },
            HttpStatusCode.UnprocessableEntity, PixRefusalMessage,
            ["INVALID_PARAMETER", "Eulen rejected a Pix deposit parameter."]);

        await VerifyErrorAsync(HttpStatusCode.UnprocessableEntity,
            new
            {
                response = new
                {
                    messageCode = "MERCHANT_TIER_DAILY_CAP_REACHED",
                    maxAcceptableAmountInCents = 432100,
                    errorMessage = $"reference number: deadbeef. {PrivateProviderData}"
                }
            },
            HttpStatusCode.UnprocessableEntity, PixRefusalMessage,
            ["MERCHANT_TIER_DAILY_CAP_REACHED", "432100", "deadbeef", "merchant's remaining daily limit"]);

        // Rejected identification must have the same public body as other definitive refusals.
        await VerifyErrorAsync(HttpStatusCode.BadRequest,
            new { response = new { messageCode = "END_USER_NOT_FOUND", errorMessage = PrivateProviderData } },
            HttpStatusCode.UnprocessableEntity, PixRefusalMessage, ["END_USER_NOT_FOUND"]);

        await VerifyErrorAsync(HttpStatusCode.BadGateway, new { errorMessage = PrivateProviderData },
            HttpStatusCode.Conflict,
            "O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento.",
            ["Eulen did not confirm QR creation."]);

        await VerifyErrorAsync(HttpStatusCode.TooManyRequests, new { errorMessage = PrivateProviderData },
            HttpStatusCode.TooManyRequests, PixCooldownMessage,
            ["Eulen's Pix request limit was reached.", "Try again in 17 seconds."], TimeSpan.FromSeconds(17));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PrefilledPosDoesNotExposeProviderDiagnosticsWhenPixIsUnavailable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var logs = new CheckoutErrorLogger<PixPaymentMethodHandler>();
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet, services => services.AddSingleton<ILogger<PixPaymentMethodHandler>>(logs));
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var settings = store.GetStoreBlob();
        settings.LazyPaymentMethods = false;
        // Keep the DePix wallet configured for payouts without offering its on-chain method for this invoice.
        settings.PaymentMethodCriteria.Add(new PaymentMethodCriteria
        {
            PaymentMethod = DePixPlugin.DePixPmid,
            Above = true,
            Value = new CurrencyValue { Currency = "BRL", Value = 1000m }
        });
        store.SetStoreBlob(settings);
        await _server.PayTester.GetService<StoreRepository>().UpdateStoreBlob(store);
        var form = new FormData
        {
            StoreId = store.Id,
            Name = "Prefilled payer document",
            Config = new Form { Fields = [Field.Create("CPF/CNPJ", "endUserTaxNumber", "", true, null)] }.ToString()
        };
        await _server.PayTester.GetService<FormDataService>().AddOrUpdateForm(form);
        var appId = await CreatePointOfSaleAsync(store.Id, formId: form.Id);

        async Task<string> SubmitOrderAsync()
        {
            using var order = new HttpRequestMessage(HttpMethod.Post, $"/apps/{appId}/pos/light")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["amount"] = "12.34",
                    ["formResponse"] = new JObject { ["endUserTaxNumber"] = FixtureTaxNumber }.ToString()
                })
            };
            order.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _server.PayTester.HttpClient.SendAsync(order, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        using var providerResponse = new HttpResponseMessage((HttpStatusCode)520)
        {
            Content = JsonContent.Create(new { response = new { messageCode = "INVALID_PARAMETER", errorMessage = PrivateProviderData } })
        };
        var (requestId, nonce) = AddProviderTraceHeaders(providerResponse);
        eulen.NextDepositResponse = providerResponse;
        var publicBody = await SubmitOrderAsync();
        var error = Assert.Single(JObject.Parse(publicBody).Properties());
        Assert.Equal("error", error.Name);
        Assert.Contains(PixRefusalMessage, error.Value.Value<string>());
        Assert.Equal(FixtureTaxNumber, Assert.Single(eulen.Deposits).Body.Value<string>("endUserTaxNumber"));

        var serverLog = Assert.Single(logs.Messages, message => message.Contains(requestId, StringComparison.Ordinal));
        AssertPrivateProviderDiagnostics(publicBody, serverLog,
            requestId, nonce, "HTTP 520", "INVALID_PARAMETER", "Eulen rejected a Pix deposit parameter.");

        var auth = _server.PayTester.GetService<EulenClient>();
        auth.DeferDeposits(FixtureClientId, FixtureClientSecret, EulenStub.AccessToken, TimeSpan.FromMinutes(1));
        var deferredBody = await SubmitOrderAsync();
        var deferredError = Assert.Single(JObject.Parse(deferredBody).Properties());
        Assert.Equal("error", deferredError.Name);
        Assert.Contains(PixCooldownMessage, deferredError.Value.Value<string>());
        const string cooldownDiagnostic = "A local Eulen Pix deposit cooldown is active.";
        var cooldownLog = Assert.Single(logs.Messages, message => message.Contains(cooldownDiagnostic, StringComparison.Ordinal));
        AssertPrivateProviderDiagnostics(deferredBody, cooldownLog, cooldownDiagnostic);
        Assert.Single(eulen.Deposits);
        Assert.Single(eulen.Logins);
        Assert.Empty(eulen.Refreshes);
    }

    private static (string RequestId, string Nonce) AddProviderTraceHeaders(HttpResponseMessage response)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var nonce = Guid.NewGuid().ToString("D");
        response.Headers.Add("X-Request-ID", requestId);
        response.Headers.Add("X-Nonce", nonce);
        return (requestId, nonce);
    }

    private static void AssertPublicErrorMessage(string publicBody, string expectedMessage)
    {
        var message = Assert.Single(JObject.Parse(publicBody).Properties());
        Assert.Equal("message", message.Name);
        Assert.Equal(expectedMessage, message.Value.Value<string>());
    }

    private static void AssertPrivateProviderDiagnostics(string publicBody, string serverLog, params string[] diagnosticParts)
    {
        foreach (var diagnostic in diagnosticParts)
        {
            Assert.Contains(diagnostic, serverLog, StringComparison.Ordinal);
            Assert.DoesNotContain(diagnostic, publicBody, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(PrivateProviderData, publicBody, StringComparison.Ordinal);
        Assert.DoesNotContain(FixtureTaxNumber, publicBody, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateProviderData, serverLog, StringComparison.Ordinal);
        Assert.DoesNotContain(FixtureTaxNumber, serverLog, StringComparison.Ordinal);
    }

    private sealed class CheckoutErrorLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
