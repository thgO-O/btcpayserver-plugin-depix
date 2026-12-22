using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutReleasesClaimWhenFinalPartnerCooldownPreventsDispatch()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        var clock = new CooldownTestClock();
        await StartServerAsync(wallet, services => services.Replace(ServiceDescriptor.Singleton<EulenClient>(provider =>
            new EulenClient(provider.GetRequiredService<IHttpClientFactory>(), clock))));
        var auth = _server.PayTester.GetService<EulenClient>();
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };
        var client = _server.PayTester.HttpClient;
        for (var refusal = 1; refusal <= 2; refusal++)
        {
            eulen.NextDepositResponse = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = JsonContent.Create(new { response = new { messageCode = "BLOCKED_USER" } })
            };
            using var rejected = await client.PostAsJsonAsync(submitUrl, submission, options: null, cancellationToken);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.Equal(refusal, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);
        }

        var options = _server.PayTester.GetService<IOptionsMonitor<HttpClientFactoryOptions>>();
        // Keep the real memory cache entry alive throughout the test while controlling its logical deadline.
        var cooldown = TimeSpan.FromMinutes(15);
        var cooldownArmed = false;
        options.Get(EulenClient.HttpClientName).HttpClientActions.Add(_ =>
        {
            // The cached token lets the next client reach the final cooldown check without logging in.
            if (cooldownArmed) return;

            cooldownArmed = true;
            auth.DeferDeposits("other-client-on-same-partner", FixtureClientSecret, EulenStub.AccessToken, cooldown);
        });

        var corrected = new { endUserTaxNumber = "11.222.333/0001-81" };
        using var deferred = await client.PostAsJsonAsync(submitUrl, corrected, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, deferred.StatusCode);
        Assert.True(cooldownArmed);
        Assert.Equal(2, eulen.Deposits.Count);
        Assert.Equal(2, (await GetPixPromptDetailsAsync(invoiceId)).DefinitiveRefusals);

        var released = JObject.Parse(await client.GetStringAsync(statusUrl, cancellationToken));
        Assert.Equal("PayerIdentificationRequired", released.Value<string>("pixCheckoutState"));

        clock.Advance(cooldown);
        using var retried = await client.PostAsJsonAsync(submitUrl, corrected, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.Equal(3, eulen.Deposits.Count);
        var ready = JObject.Parse(await client.GetStringAsync(statusUrl, cancellationToken));
        Assert.Equal(EulenStub.CopyPaste, ready.Value<string>("invoiceBitcoinUrl"));
    }

    private sealed class CooldownTestClock : TimeProvider
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _utcTicks, elapsed.Ticks);
    }
}
