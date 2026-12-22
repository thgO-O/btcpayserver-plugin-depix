using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Tests;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.NoContent, null)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, "PayerIdentificationAttemptsExhausted")]
    [InlineData(HttpStatusCode.BadGateway, HttpStatusCode.Conflict, "DepositPending")]
    public async Task PixCheckoutRefreshesRejectedTokenOnceWithinTheFinalCorrection(
        HttpStatusCode eulenRetryStatus, HttpStatusCode checkoutStatus, string? unavailableState)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (eulen, invoiceId) = await StartPixCheckoutWithTwoPayerRefusalsAsync(cancellationToken);
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var client = _server.PayTester.HttpClient;

        eulen.BeforeRespondingToDepositAsync = _ =>
        {
            if (eulen.Deposits.Count == 3)
                eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (eulen.Deposits.Count >= 4 && eulenRetryStatus != HttpStatusCode.OK)
                eulen.NextDepositResponse = new HttpResponseMessage(eulenRetryStatus);
            return Task.CompletedTask;
        };

        var correction = new { endUserTaxNumber = "11.222.333/0001-81" };
        using var corrected = await client.PostAsJsonAsync(submitUrl, correction, options: null, cancellationToken);
        Assert.Equal(checkoutStatus, corrected.StatusCode);
        Assert.Single(eulen.Logins);
        Assert.Equal(EulenStub.RefreshToken, Assert.Single(eulen.Refreshes).Body.Value<string>("refresh_token"));
        Assert.Equal(
            new[] { EulenStub.AccessToken, EulenStub.AccessToken, EulenStub.AccessToken, EulenStub.RefreshedAccessToken },
            eulen.Deposits.Select(deposit => deposit.Authorization?.Parameter));
        var original = eulen.Deposits[2].Body;
        Assert.Equal("11222333000181", original.Value<string>("endUserTaxNumber"));
        Assert.False(string.IsNullOrEmpty(original.Value<string>("depixAddress")));
        Assert.Equal(1234, original.Value<int>("amountInCents"));
        Assert.True(JToken.DeepEquals(original, eulen.Deposits[3].Body));

        var checkout = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", cancellationToken));
        if (unavailableState is null)
        {
            Assert.Equal(EulenStub.CopyPaste, checkout.Value<string>("invoiceBitcoinUrl"));
            return;
        }

        Assert.Equal(unavailableState, checkout.Value<string>("pixCheckoutState"));
        Assert.True(string.IsNullOrEmpty(checkout.Value<string>("invoiceBitcoinUrl")));
        using var resubmission = await client.PostAsJsonAsync(submitUrl, correction, options: null, cancellationToken);
        Assert.Equal(checkoutStatus, resubmission.StatusCode);
        Assert.Equal(4, eulen.Deposits.Count);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutKeepsTheFinalCorrectionWhenTokenRenewalIsThrottled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (eulen, invoiceId) = await StartPixCheckoutWithTwoPayerRefusalsAsync(cancellationToken);
        var client = _server.PayTester.HttpClient;
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var correction = new { endUserTaxNumber = "11.222.333/0001-81" };
        eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        eulen.NextRefreshResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) }
        };

        using var deferred = await client.PostAsJsonAsync(submitUrl, correction, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, deferred.StatusCode);
        Assert.Single(eulen.Refreshes);
        Assert.Equal(3, eulen.Deposits.Count);
        var retryable = await GetPixPromptDetailsAsync(invoiceId);
        Assert.Equal(PixCheckoutState.PayerIdentificationRequired, retryable.CheckoutState);
        Assert.Equal(2, retryable.DefinitiveRefusals);

        using var retried = await client.PostAsJsonAsync(submitUrl, correction, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.Single(eulen.Logins);
        Assert.Equal(2, eulen.Refreshes.Count);
        Assert.Equal(4, eulen.Deposits.Count);
        Assert.Equal(EulenStub.RefreshedAccessToken, eulen.Deposits[3].Authorization?.Parameter);
        var checkout = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", cancellationToken));
        Assert.Equal(EulenStub.CopyPaste, checkout.Value<string>("invoiceBitcoinUrl"));
    }

    private async Task<(EulenStub Eulen, string InvoiceId)> StartPixCheckoutWithTwoPayerRefusalsAsync(
        CancellationToken cancellationToken)
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var client = _server.PayTester.HttpClient;

        for (var refusal = 0; refusal < 2; refusal++)
        {
            eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = JsonContent.Create(new { response = new { messageCode = "END_USER_NOT_FOUND" } })
            };
            using var rejected = await client.PostAsJsonAsync(submitUrl, new { endUserTaxNumber = FixtureTaxNumber }, options: null, cancellationToken);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }

        return (eulen, invoiceId);
    }
}
