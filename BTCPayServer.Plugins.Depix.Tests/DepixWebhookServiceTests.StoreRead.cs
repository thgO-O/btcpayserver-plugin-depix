using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutCanRetryTheSameInvoiceAfterStoreReadFails()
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

        var accessor = _server.PayTester.GetService<IHttpContextAccessor>();
        var commandExecuting = RelationalEventId.CommandExecuting.Name;
        var faults = 0;
        var commandObserver = new DiagnosticObserver<KeyValuePair<string, object?>>(entry =>
        {
            if (entry.Key == commandExecuting && entry.Value is CommandEventData command &&
                accessor.HttpContext?.Request.Path.Value == submitUrl &&
                command.Command.CommandText.Contains("FROM \"Stores\"", StringComparison.Ordinal) &&
                command.Command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, store.Id)) &&
                Interlocked.CompareExchange(ref faults, 1, 0) == 0)
            {
                // Fail the checkout's store lookup after the database provider's retry budget is exhausted.
                throw new RetryLimitExceededException("Simulated transient checkout store read failure.");
            }
        });
        var commandSubscriptions = new ConcurrentBag<IDisposable>();
        try
        {
            using var listeners = DiagnosticListener.AllListeners.Subscribe(new DiagnosticObserver<DiagnosticListener>(listener =>
            {
                if (listener.Name == DbLoggerCategory.Name)
                    commandSubscriptions.Add(listener.Subscribe(commandObserver, name => name == commandExecuting));
            }));
            using var failed = await client.PostAsJsonAsync(submitUrl, submission);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal(1, Volatile.Read(ref faults));
            Assert.Empty(eulen.Deposits);
        }
        finally
        {
            foreach (var subscription in commandSubscriptions)
                subscription.Dispose();
        }

        var statusUrl = $"/i/{invoiceId}/PIX/status";
        var released = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal("PayerIdentificationRequired", released.Value<string>("pixCheckoutState"));

        using var retried = await client.PostAsJsonAsync(submitUrl, submission);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        var ready = JObject.Parse(await client.GetStringAsync(statusUrl));
        Assert.Equal(EulenStub.CopyPaste, ready.Value<string>("invoiceBitcoinUrl"));
        Assert.Single(eulen.Deposits);
    }

    private sealed class DiagnosticObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);

        public void OnCompleted() { }

        public void OnError(Exception error) { }
    }
}
