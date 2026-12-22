using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task CompetingPixClaimsSendOnlyOneDeposit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var claims = new CompetingPixClaimInterceptor();
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet, services => services.Replace(ServiceDescriptor.Singleton<ApplicationDbContextFactory>(provider =>
            new ClaimGateDbContextFactory(provider.GetRequiredService<IOptions<DatabaseOptions>>(),
                provider.GetRequiredService<ILoggerFactory>(), claims))));
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var client = _server.PayTester.HttpClient;
        var invoiceId = await CreatePosInvoiceAsync(appId);
        claims.Arm(invoiceId);

        var depositCount = 0;
        eulen.BeforeRespondingToDepositAsync = _ =>
        {
            Interlocked.Increment(ref depositCount);
            return Task.CompletedTask;
        };
        var url = $"/depix/checkout/{invoiceId}/pix";
        var submission = new { endUserTaxNumber = FixtureTaxNumber };
        // The barrier deadline must not cancel accepted HTTP requests while the host is disposing its store.
        var first = client.PostAsJsonAsync(url, submission, options: null, CancellationToken.None);
        var second = client.PostAsJsonAsync(url, submission, options: null, CancellationToken.None);
        try
        {
            try
            {
                await claims.BothClaimsReady.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
                var originalVersions = claims.OriginalVersions;
                Assert.Equal(2, originalVersions.Length);
                Assert.Equal(originalVersions[0], originalVersions[1]);
                Assert.Equal(0, Volatile.Read(ref depositCount));
            }
            finally
            {
                claims.Release();
                await Task.WhenAll(first, second);
            }

            var statuses = new[] { (await first).StatusCode, (await second).StatusCode };
            Assert.Contains(HttpStatusCode.NoContent, statuses);
            Assert.All(statuses, status => Assert.True(status is HttpStatusCode.NoContent or HttpStatusCode.Conflict));
            Assert.True(claims.ConcurrencyConflicts > 0);
            Assert.Equal(1, depositCount);

            var checkout = JObject.Parse(await client.GetStringAsync($"/i/{invoiceId}/PIX/status", cancellationToken));
            Assert.Equal(EulenStub.CopyPaste, checkout.Value<string>("invoiceBitcoinUrl"));
        }
        finally
        {
            if (first.IsCompletedSuccessfully)
                (await first).Dispose();
            if (second.IsCompletedSuccessfully)
                (await second).Dispose();
        }
    }

    private sealed class ClaimGateDbContextFactory(IOptions<DatabaseOptions> options, ILoggerFactory loggerFactory,
        CompetingPixClaimInterceptor claims) : ApplicationDbContextFactory(options, loggerFactory)
    {
        public override ApplicationDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null) =>
            base.CreateContext(npgsql =>
            {
                npgsqlOptionsAction?.Invoke(npgsql);
                // Preserve the host's existing EF options and interceptors while adding this per-test barrier.
                ((IRelationalDbContextOptionsBuilderInfrastructure)npgsql).OptionsBuilder.AddInterceptors(claims);
            });
    }

    private sealed class CompetingPixClaimInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _bothClaimsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<Guid, uint> _originalVersions = new();
        private string? _invoiceId;
        private int _concurrencyConflicts;

        public Task BothClaimsReady => _bothClaimsReady.Task;
        public uint[] OriginalVersions => _originalVersions.Values.ToArray();
        public int ConcurrencyConflicts => Volatile.Read(ref _concurrencyConflicts);

        public void Arm(string invoiceId) => Volatile.Write(ref _invoiceId, invoiceId);
        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var invoiceId = Volatile.Read(ref _invoiceId);
            if (invoiceId is null || eventData.Context is not { } context)
                return result;

            var entry = context.ChangeTracker.Entries<InvoiceData>().SingleOrDefault(candidate =>
                candidate.Entity.Id == invoiceId && candidate.State == EntityState.Modified);
            if (entry is null || !HasCheckoutState(entry.Entity, PixCheckoutState.DepositPending))
                return result;

            // Both requests must have independently read the editable prompt before either persists its claim.
            var original = (InvoiceData)entry.OriginalValues.ToObject();
            if (!HasCheckoutState(original, PixCheckoutState.PayerIdentificationRequired))
                return result;

            _originalVersions.TryAdd(context.ContextId.InstanceId, original.XMin);
            if (_originalVersions.Count >= 2)
                _bothClaimsReady.TrySetResult();

            await _release.Task.WaitAsync(cancellationToken);
            return result;
        }

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context && _originalVersions.ContainsKey(context.ContextId.InstanceId))
                Interlocked.Increment(ref _concurrencyConflicts);

            return new ValueTask<InterceptionResult>(result);
        }

        private static bool HasCheckoutState(InvoiceData invoice, PixCheckoutState state) =>
            invoice.GetBlob().GetPaymentPrompt(PixPmid)?.Details?["checkoutState"]?.Value<string>() == state.ToString();
    }
}
