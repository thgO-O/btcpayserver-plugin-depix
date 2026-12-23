using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.Errors;
using BTCPayServer.Plugins.Depix.Services;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public class EulenClientTests
{
    private const string ClientId = "test-client";
    private const string ClientSecret = "test-secret";

    [Fact]
    public async Task LoginUsesDocumentedFieldsAndCachesByCredentialPair()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        server.Enqueue(Tokens("second-access", "second-refresh"));
        using var eulen = new EulenClient(server);

        Assert.Null(await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default));
        Assert.Equal("first-access", await GetTokenAsync(eulen));
        using var rotatedClient = await eulen.CreateDepositClientAsync(ClientId, "replacement-secret", default);
        Assert.Equal("second-access", rotatedClient.DefaultRequestHeaders.Authorization?.Parameter);

        var requests = server.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal("/api/v2/auth/login", requests[0].Path);
        Assert.Equal("application/json", requests[0].ContentType);
        Assert.Null(requests[0].Authorization);
        Assert.Equal(ClientId, requests[0].Body.GetProperty("client_id").GetString());
        Assert.Equal(ClientSecret, requests[0].Body.GetProperty("client_secret").GetString());
        Assert.Equal("replacement-secret", requests[1].Body.GetProperty("client_secret").GetString());
    }

    [Fact]
    public async Task ConcurrentCheckoutPreparationAndDepositShareTheFirstValidatedSession()
    {
        using var server = new EulenStub();
        var loginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue(async ct =>
        {
            loginStarted.SetResult();
            await releaseLogin.Task.WaitAsync(ct);
            return Tokens("first-access", "first-refresh");
        });
        using var eulen = new EulenClient(server);

        var prepare = eulen.PrepareDepositAsync(ClientId, ClientSecret, default);
        await loginStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deposit = GetTokenAsync(eulen);
        releaseLogin.SetResult();

        await prepare;
        Assert.Equal("first-access", await deposit);
        Assert.Equal("first-access", await GetTokenAsync(eulen));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ConcurrentCallersReuseOneRefreshAndTheRotatedToken()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue(async ct =>
        {
            refreshStarted.SetResult();
            await releaseRefresh.Task.WaitAsync(ct);
            return Tokens("second-access", "second-refresh");
        });
        server.Enqueue(Tokens("third-access", "third-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(90));
        var first = GetTokenAsync(eulen);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = GetTokenAsync(eulen);
        releaseRefresh.SetResult();
        Assert.All(await Task.WhenAll(first, second), token => Assert.Equal("second-access", token));

        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal("third-access", await GetTokenAsync(eulen));

        var requests = server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal("/api/v2/auth/refresh", requests[1].Path);
        Assert.Equal("first-refresh", requests[1].Body.GetProperty("refresh_token").GetString());
        Assert.Equal("second-refresh", requests[2].Body.GetProperty("refresh_token").GetString());
    }

    [Fact]
    public async Task InvalidGrantUsesFreshLoginInsteadOfRetryingTheRefreshToken()
    {
        using var server = new EulenStub();
        var clock = new TestTimeProvider();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        server.Enqueue(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = JsonContent.Create(new { error = "invalid_grant" })
            });
        });
        server.Enqueue(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return Task.FromResult(Tokens("second-access", "second-refresh"));
        });
        server.Enqueue(Tokens("third-access", "third-refresh"));
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.Equal("second-access", await GetTokenAsync(eulen));
        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/refresh", "/api/v2/auth/login" },
            server.Requests.Select(request => request.Path));

        // The replacement login started at second 130 and its renewal begins at second 220.
        clock.Advance(TimeSpan.FromSeconds(84));
        Assert.Equal("second-access", await GetTokenAsync(eulen));
        Assert.Equal(3, server.Requests.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("third-access", await GetTokenAsync(eulen));
        var renewal = server.Requests.Last();
        Assert.Equal("/api/v2/auth/refresh", renewal.Path);
        Assert.Equal("second-refresh", renewal.Body.GetProperty("refresh_token").GetString());
    }

    [Fact]
    public async Task CancellationDoesNotReplayAConsumedRefreshToken()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue(async ct =>
        {
            refreshStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected the request to be canceled.");
        });
        server.Enqueue(Tokens("second-access", "second-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(120));
        using var ct = new CancellationTokenSource();
        var pending = GetTokenAsync(eulen, ct.Token);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Equal("second-access", await GetTokenAsync(eulen));
        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/refresh", "/api/v2/auth/login" },
            server.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task AuthenticationRateLimitIsSharedAndHonorsRetryAfter()
    {
        using var server = new EulenStub();
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        server.Enqueue(limited);
        server.Enqueue(Tokens("access", "refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        var firstError = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        Assert.Contains("45 seconds", firstError.Message);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Contains("35 seconds", await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default));
        Assert.Single(server.Requests);
        clock.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal("access", await GetTokenAsync(eulen));
    }

    [Fact]
    public async Task FullSettingsBudgetDoesNotBlockColdCheckout()
    {
        using var server = new EulenStub();
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);
        var retryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));

        server.Enqueue(Tokens("existing-access", "existing-refresh"));
        Assert.Equal("existing-access", await GetTokenAsync(eulen));

        // Leave one settings slot free to verify outright refusals release it.
        for (var i = 0; i < 31; i++)
        {
            server.Enqueue(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = retryAfter }
            });
            Assert.Contains("120 seconds", await eulen.ValidateCredentialsAsync($"pending-{i}", ClientSecret, default));
        }

        server.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.Contains("rejected", await eulen.ValidateCredentialsAsync("rejected", ClientSecret, default));
        server.Enqueue(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = retryAfter }
        });
        Assert.Contains("120 seconds", await eulen.ValidateCredentialsAsync("last-pending", ClientSecret, default));

        Assert.Contains("awaiting authentication", await eulen.ValidateCredentialsAsync("new", ClientSecret, default));
        var sharedCooldown = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() =>
            eulen.CreateDepositClientAsync("pending-0", ClientSecret, default));
        Assert.Contains("120 seconds", sharedCooldown.Message);

        server.Enqueue(Tokens("cold-checkout-access", "cold-checkout-refresh"));
        using var coldCheckout = await eulen.CreateDepositClientAsync("persisted-store", ClientSecret, default);
        Assert.Equal("cold-checkout-access", coldCheckout.DefaultRequestHeaders.Authorization?.Parameter);
        Assert.Equal("existing-access", await GetTokenAsync(eulen));
        Assert.Equal(35, server.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(90));
        server.Enqueue(Tokens("rotated-access", "rotated-refresh"));
        Assert.Equal("rotated-access", await GetTokenAsync(eulen));
        Assert.Equal("/api/v2/auth/refresh", server.Requests.Last().Path);
        Assert.Contains("30 seconds", await eulen.ValidateCredentialsAsync("pending-0", ClientSecret, default));

        clock.Advance(TimeSpan.FromSeconds(30));
        server.Enqueue(Tokens("new-access", "new-refresh"));
        Assert.Null(await eulen.ValidateCredentialsAsync("new", ClientSecret, default));
        Assert.Equal("new", server.Requests.Last().Body.GetProperty("client_id").GetString());
        Assert.Equal(37, server.Requests.Count);
    }

    [Fact]
    public async Task ColdCheckoutHasItsOwnPendingLimit()
    {
        using var server = new EulenStub();
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);
        for (var i = 0; i < 32; i++)
        {
            server.Enqueue(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45)) }
            });
            var cooldown = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() =>
                eulen.CreateDepositClientAsync($"persisted-{i}", ClientSecret, default));
            Assert.Contains("45 seconds", cooldown.Message);
        }

        var limit = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        Assert.Contains("awaiting authentication", limit.Message);
        Assert.Equal(32, server.Requests.Count);

        server.Enqueue(Tokens("settings-access", "settings-refresh"));
        Assert.Null(await eulen.ValidateCredentialsAsync("new-settings-pair", ClientSecret, default));
        clock.Advance(TimeSpan.FromSeconds(45));
        server.Enqueue(Tokens("checkout-access", "checkout-refresh"));
        Assert.Equal("checkout-access", await GetTokenAsync(eulen));
        Assert.Equal(34, server.Requests.Count);
    }

    [Fact]
    public async Task ColdCheckoutSharesAPendingSettingsLoginForTheSamePair()
    {
        using var server = new EulenStub();
        var loginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue(async ct =>
        {
            loginStarted.SetResult();
            await releaseLogin.Task.WaitAsync(ct);
            return Tokens("shared-access", "shared-refresh");
        });
        using var eulen = new EulenClient(server);

        var validation = eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default);
        await loginStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var checkout = GetTokenAsync(eulen);
        releaseLogin.SetResult();

        Assert.Null(await validation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("shared-access", await checkout.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task RefreshRateLimitKeepsTheAccessTokenUntilItsActualExpiry()
    {
        using var server = new EulenStub();
        var clock = new TestTimeProvider();
        server.Enqueue(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return Task.FromResult(Tokens("first-access", "first-refresh"));
        });
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        server.Enqueue(limited);
        server.Enqueue(Tokens("rotated-access", "rotated-refresh"));
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(85));
        Assert.Equal("first-access", await GetTokenAsync(eulen));
        Assert.Equal(2, server.Requests.Count);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(1));
        var expired = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        Assert.Contains("15 seconds", expired.Message);
        Assert.Equal(2, server.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal("rotated-access", await GetTokenAsync(eulen));
        var requests = server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal("/api/v2/auth/refresh", requests[2].Path);
        Assert.Equal("first-refresh", requests[2].Body.GetProperty("refresh_token").GetString());
    }

    [Fact]
    public async Task RefreshResponseThatArrivesAtExpiryRequiresAFreshLogin()
    {
        using var server = new EulenStub();
        var clock = new TestTimeProvider();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        server.Enqueue(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return Task.FromResult(Tokens("expired-access", "rotated-refresh", expiresIn: 5));
        });
        server.Enqueue(Tokens("replacement-access", "replacement-refresh"));
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(90));
        var error = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        Assert.Contains("too late to use", error.Message);
        Assert.Equal("replacement-access", await GetTokenAsync(eulen));
        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/refresh", "/api/v2/auth/login" },
            server.Requests.Select(request => request.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRefreshOnlyFallsBackToAnAccessTokenThatWasNotInvalidated(bool invalidate)
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Enqueue(async ct =>
        {
            refreshStarted.SetResult();
            await releaseRefresh.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        server.Enqueue(Tokens("second-access", "second-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(90));
        var pending = GetTokenAsync(eulen);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (invalidate)
            eulen.InvalidateAccessToken(ClientId, ClientSecret, "first-access");
        releaseRefresh.SetResult();

        if (invalidate)
        {
            await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => pending);
            await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        }
        else
        {
            Assert.Equal("first-access", await pending);
            Assert.Equal("first-access", await GetTokenAsync(eulen));
        }
        Assert.Equal(2, server.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("second-access", await GetTokenAsync(eulen));
        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/refresh", "/api/v2/auth/login" },
            server.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task DepositCooldownDoesNotShortenOrAffectOtherCredentials()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        server.Enqueue(Tokens("store-access", "store-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        eulen.DeferDeposits(ClientId, ClientSecret, "first-access", TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(5.25));
        eulen.DeferDeposits(ClientId, ClientSecret, "first-access", TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<EulenDepositException>(() => GetTokenAsync(eulen));
        AssertDepositCooldown(error, TimeSpan.FromSeconds(24.75), 25);
        Assert.Single(server.Requests);
        using var otherStore = await eulen.CreateDepositClientAsync("other-store", ClientSecret, default);
        Assert.Equal("store-access", otherStore.DefaultRequestHeaders.Authorization?.Parameter);

        clock.Advance(TimeSpan.FromSeconds(24.75));
        Assert.Equal("first-access", await GetTokenAsync(eulen));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task DepositCooldownIsSharedByDifferentCredentialsForTheSamePartner()
    {
        using var server = new EulenStub();
        var firstToken = PartnerToken("shared-partner", "first");
        var secondToken = PartnerToken("shared-partner", "second");
        var independentToken = PartnerToken("other-partner", "third");
        server.Enqueue(Tokens(firstToken, "first-refresh"));
        server.Enqueue(Tokens(secondToken, "second-refresh"));
        server.Enqueue(Tokens(independentToken, "independent-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal(firstToken, await GetTokenAsync(eulen));
        eulen.DeferDeposits(ClientId, ClientSecret, firstToken, TimeSpan.FromSeconds(30));
        var samePartner = await Assert.ThrowsAsync<EulenDepositException>(async () =>
        {
            using var unexpected = await eulen.CreateDepositClientAsync("second-client", "second-secret", default);
        });
        AssertDepositCooldown(samePartner, TimeSpan.FromSeconds(30), 30);
        Assert.Equal(2, server.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(7));
        var knownPartner = await Assert.ThrowsAsync<EulenDepositException>(() =>
            eulen.PrepareDepositAsync("second-client", "second-secret", default));
        AssertDepositCooldown(knownPartner, TimeSpan.FromSeconds(23), 23);
        Assert.Equal(2, server.Requests.Count);

        using var independent = await eulen.CreateDepositClientAsync("independent-client", "independent-secret", default);
        Assert.Equal(independentToken, independent.DefaultRequestHeaders.Authorization?.Parameter);

        clock.Advance(TimeSpan.FromSeconds(23));
        using var second = await eulen.CreateDepositClientAsync("second-client", "second-secret", default);
        Assert.Equal(secondToken, second.DefaultRequestHeaders.Authorization?.Parameter);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task DelayedRejectionDoesNotInvalidateAReplacementAccessToken()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("first-access", "first-refresh"));
        server.Enqueue(Tokens("second-access", "second-refresh"));
        using var eulen = new EulenClient(server);

        Assert.Equal("first-access", await GetTokenAsync(eulen));
        eulen.InvalidateAccessToken(ClientId, ClientSecret, "first-access");
        Assert.Equal("second-access", await GetTokenAsync(eulen));
        eulen.InvalidateAccessToken(ClientId, ClientSecret, "first-access");
        Assert.Equal("second-access", await GetTokenAsync(eulen));

        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/refresh" }, server.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task ExplicitValidationUsesFreshLoginWhenAnAccessTokenIsCached()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("cached-access", "cached-refresh"));
        server.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = JsonContent.Create(new { error = "invalid_client" })
        });
        server.Enqueue(Tokens("replacement-access", "replacement-refresh"));
        server.Enqueue(Tokens("refreshed-access", "refreshed-refresh"));
        var clock = new TestTimeProvider();
        using var eulen = new EulenClient(server, clock);

        Assert.Equal("cached-access", await GetTokenAsync(eulen));
        Assert.Contains("Eulen rejected", await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default));
        Assert.Equal("cached-access", await GetTokenAsync(eulen));
        Assert.Null(await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default));
        Assert.Equal("replacement-access", await GetTokenAsync(eulen));
        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal("refreshed-access", await GetTokenAsync(eulen));

        var requests = server.Requests.ToArray();
        Assert.Equal(new[] { "/api/v2/auth/login", "/api/v2/auth/login", "/api/v2/auth/login", "/api/v2/auth/refresh" },
            requests.Select(request => request.Path));
        Assert.Equal("replacement-refresh", requests[^1].Body.GetProperty("refresh_token").GetString());
    }

    [Fact]
    public async Task ValidationRequiresDepositScopeAndOmitsProviderErrorText()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("access", "refresh", "withdrawal"));
        server.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = JsonContent.Create(new { error = "invalid_client", errorMessage = ClientSecret })
        });
        using var eulen = new EulenClient(server);

        Assert.Contains("deposit scope", await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default));
        var error = await eulen.ValidateCredentialsAsync(ClientId, ClientSecret, default);
        Assert.Contains("Eulen rejected", error);
        Assert.DoesNotContain(ClientSecret, error);
    }

    [Fact]
    public async Task RejectsMalformedAccessTokenBeforeCreatingAnAuthorizationHeader()
    {
        using var server = new EulenStub();
        server.Enqueue(Tokens("malformed\r\naccess", "refresh"));
        using var eulen = new EulenClient(server);

        var error = await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => GetTokenAsync(eulen));
        Assert.Equal("Eulen returned an invalid authentication response.", error.Message);
    }

    private static async Task<string?> GetTokenAsync(EulenClient eulen, CancellationToken ct = default)
    {
        using var client = await eulen.CreateDepositClientAsync(ClientId, ClientSecret, ct);
        Assert.Equal("Bearer", client.DefaultRequestHeaders.Authorization?.Scheme);
        return client.DefaultRequestHeaders.Authorization?.Parameter;
    }

    private static void AssertDepositCooldown(EulenDepositException error, TimeSpan remaining, int roundedSeconds)
    {
        Assert.Null(error.StatusCode);
        Assert.Equal(remaining, error.RetryAfter);
        Assert.False(error.OutcomeUnconfirmed);
        Assert.Equal("O Pix está temporariamente indisponível. Aguarde um pouco e tente novamente.", error.Message);
        Assert.Equal($"A local Eulen Pix deposit cooldown is active. Retry in {roundedSeconds} seconds.", error.DiagnosticMessage);
    }

    private static string PartnerToken(string partnerId, string tokenId) =>
        $"e30.{Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { sub = partnerId, jti = tokenId }))}.fixture";

    private static HttpResponseMessage Tokens(string access, string refresh, string scope = "deposit", int expiresIn = 120) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                access_token = access,
                expires_in = expiresIn,
                refresh_token = refresh,
                refresh_expires_in = 600,
                scope = new[] { scope }
            })
        };

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed record AuthRequest(string Path, string? ContentType, string? Authorization, JsonElement Body);

    private sealed class EulenStub : HttpMessageHandler, IHttpClientFactory
    {
        private readonly ConcurrentQueue<Func<CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        public ConcurrentQueue<AuthRequest> Requests { get; } = new();

        public void Enqueue(HttpResponseMessage response) => Enqueue(_ => Task.FromResult(response));
        public void Enqueue(Func<CancellationToken, Task<HttpResponseMessage>> response) => _responses.Enqueue(response);

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(EulenClient.HttpClientName, name);
            return new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid/api/") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var content = Assert.IsAssignableFrom<HttpContent>(request.Content);
            using var body = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
            Requests.Enqueue(new AuthRequest(request.RequestUri!.AbsolutePath, content.Headers.ContentType?.MediaType,
                request.Headers.Authorization?.Parameter, body.RootElement.Clone()));
            Assert.True(_responses.TryDequeue(out var respond), "Unexpected Eulen request");
            return await respond(ct);
        }
    }
}
