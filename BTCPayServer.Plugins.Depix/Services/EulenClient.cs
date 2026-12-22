#nullable enable
using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Payments;
using Microsoft.Extensions.Caching.Memory;

namespace BTCPayServer.Plugins.Depix.Services;

public sealed class EulenClient(IHttpClientFactory clientFactory, TimeProvider? timeProvider = null) : IDisposable
{
    public const string HttpClientName = "BTCPay.Depix.Eulen";
    private const int PendingSessionsPerSourceLimit = 32;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, Session> _pendingSessions = new();

    public Task PrepareDepositAsync(string clientId, string clientSecret, CancellationToken ct) =>
        GetDepositTokenAsync(clientId, clientSecret, ct);

    public async Task<HttpClient> CreateDepositClientAsync(string clientId, string clientSecret, CancellationToken ct)
    {
        var token = await GetDepositTokenAsync(clientId, clientSecret, ct);
        var client = clientFactory.CreateClient(HttpClientName);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        return client;
    }

    internal Task<HttpResponseMessage> SendDepositAsync(
        HttpClient client, string clientId, string clientSecret, HttpRequestMessage request, CancellationToken ct,
        Action? onDepositDispatch)
    {
        var key = DepositCooldownKey(CredentialKey(clientId, clientSecret),
            ReadPartnerId(client.DefaultRequestHeaders.Authorization?.Parameter));
        lock (_cacheLock)
        {
            CheckDepositCooldown(key);
            // Share admission with DeferDeposits and release the lock before awaiting HTTP.
            onDepositDispatch?.Invoke();
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    private async Task<AccessToken> GetDepositTokenAsync(string clientId, string clientSecret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var credentialKey = CredentialKey(clientId, clientSecret);
        _cache.TryGetValue(credentialKey, out Session? cached);
        CheckDepositCooldown(DepositCooldownKey(credentialKey, cached is null ? null : Volatile.Read(ref cached.AccessToken)?.PartnerId));
        var token = await GetAccessTokenAsync(credentialKey, clientId, clientSecret, ct);
        CheckDepositCooldown(DepositCooldownKey(credentialKey, token.PartnerId));
        return token;
    }

    public async Task<string?> ValidateCredentialsAsync(string clientId, string clientSecret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await GetAccessTokenAsync(CredentialKey(clientId, clientSecret), clientId, clientSecret, ct, validateLogin: true);
            return null;
        }
        catch (PaymentMethodUnavailableException ex)
        {
            return ex.Message;
        }
    }

    public void InvalidateAccessToken(string clientId, string clientSecret, string token)
    {
        if (!_cache.TryGetValue(CredentialKey(clientId, clientSecret), out Session? session) || session is null)
            return;

        var current = Volatile.Read(ref session.AccessToken);
        if (current?.Value == token)
            Interlocked.CompareExchange(ref session.AccessToken, null, current);
    }

    public void DeferDeposits(string clientId, string clientSecret, string? accessToken, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return;

        var key = DepositCooldownKey(CredentialKey(clientId, clientSecret), ReadPartnerId(accessToken));
        var now = _timeProvider.GetUtcNow();
        var deadline = now + ClampDelay(delay, now);
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(key, out DateTimeOffset current) || current < deadline)
                _cache.Set(key, deadline, ClampDelay(delay, DateTimeOffset.UtcNow));
        }
    }

    private Session AcquireSession(string credentialKey, bool fromSettings)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(credentialKey, out Session? cached) && cached is not null)
                return cached;

            if (!_pendingSessions.TryGetValue(credentialKey, out var session))
            {
                var now = _timeProvider.GetUtcNow();
                foreach (var (key, pending) in _pendingSessions)
                {
                    // Unvalidated sessions only need to survive their callers or an upstream cooldown.
                    if (pending.PendingCalls == 0 && pending.AuthDeferredUntil <= now)
                        _pendingSessions.Remove(key);
                }

                // A pair keeps one gate even when both callers use it. Only new pairs use a slot.
                if (_pendingSessions.Values.Count(pending => pending.FromSettings == fromSettings) >= PendingSessionsPerSourceLimit)
                    throw new PaymentMethodUnavailableException("Too many Eulen credentials are awaiting authentication. Try again shortly.");

                session = new Session(fromSettings);
                _pendingSessions.Add(credentialKey, session);
            }

            session.PendingCalls++;
            return session;
        }
    }

    private void CacheValidatedSession(string credentialKey, Session session)
    {
        lock (_cacheLock)
        {
            if (!_pendingSessions.TryGetValue(credentialKey, out var pending) || pending != session)
                return;

            _cache.Set(credentialKey, session, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromDays(1) });
            _pendingSessions.Remove(credentialKey);
        }
    }

    private void ReleaseSession(string credentialKey, Session session)
    {
        lock (_cacheLock)
        {
            if (!_pendingSessions.TryGetValue(credentialKey, out var pending) || pending != session)
                return;

            pending.PendingCalls--;
            if (pending.PendingCalls == 0 && pending.AuthDeferredUntil <= _timeProvider.GetUtcNow())
                _pendingSessions.Remove(credentialKey);
        }
    }

    private static string CredentialKey(string clientId, string clientSecret)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new PaymentMethodUnavailableException("Eulen client ID and client secret are required.");

        var framedPair = string.Concat(clientId.Length.ToString(CultureInfo.InvariantCulture), ":", clientId, clientSecret);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(framedPair)));
    }

    private static string DepositCooldownKey(string credentialKey, string? partnerId) =>
        partnerId is null ? $"deposit:credential:{credentialKey}" : $"deposit:partner:{partnerId}";

    private void CheckDepositCooldown(string key)
    {
        if (!_cache.TryGetValue(key, out DateTimeOffset deadline))
            return;

        var remaining = deadline - _timeProvider.GetUtcNow();
        if (remaining > TimeSpan.Zero)
            throw new PaymentMethodUnavailableException($"Eulen deposits are temporarily unavailable. Retry in {Math.Ceiling(remaining.TotalSeconds)} seconds.");
    }

    private async Task<AccessToken> GetAccessTokenAsync(
        string credentialKey, string clientId, string clientSecret, CancellationToken ct, bool validateLogin = false)
    {
        var session = AcquireSession(credentialKey, fromSettings: validateLogin);
        try
        {
            return await AuthenticateSessionAsync(credentialKey, session, clientId, clientSecret, ct, validateLogin);
        }
        finally
        {
            ReleaseSession(credentialKey, session);
        }
    }

    private async Task<AccessToken> AuthenticateSessionAsync(
        string credentialKey, Session session, string clientId, string clientSecret, CancellationToken ct, bool validateLogin)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var cached = Volatile.Read(ref session.AccessToken);
            if (!validateLogin && cached is not null && now < cached.RenewAt)
                return cached;

            if (now < session.AuthDeferredUntil)
                throw new TransientAuthenticationFailure(DescribeAuthCooldown(session.AuthDeferredUntil - now));

            var refreshToken = !validateLogin && now < session.RefreshExpiresAt ? session.RefreshToken : null;
            // Once sent, a refresh token might be consumed even if its response is lost.
            if (refreshToken is not null)
                session.RefreshToken = null;

            using var client = clientFactory.CreateClient(HttpClientName);
            var (tokens, requestedAt) = await RequestTokensAsync(client, session, clientId, clientSecret, refreshToken, ct)
                ?? await RequestTokensAsync(client, session, clientId, clientSecret, null, ct)
                ?? throw new PaymentMethodUnavailableException("Eulen returned an invalid authentication response.");

            if (string.IsNullOrWhiteSpace(tokens.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken) ||
                tokens.ExpiresIn <= 0 || tokens.RefreshExpiresIn <= 0 ||
                tokens.AccessToken.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            {
                throw new PaymentMethodUnavailableException("Eulen returned an invalid authentication response.");
            }

            if (tokens.Scope is null || !Array.Exists(tokens.Scope, scope => scope == "deposit"))
                throw new PaymentMethodUnavailableException("The Eulen credential needs the deposit scope to accept Pix.");

            var expiresAt = requestedAt.AddSeconds(tokens.ExpiresIn);
            if (_timeProvider.GetUtcNow() >= expiresAt)
                throw new PaymentMethodUnavailableException("Eulen returned an access token too late to use safely.");

            var renewInSeconds = tokens.ExpiresIn - Math.Min(30, tokens.ExpiresIn / 2.0);
            var access = new AccessToken(
                tokens.AccessToken,
                requestedAt.AddSeconds(renewInSeconds),
                expiresAt);
            Volatile.Write(ref session.AccessToken, access);
            session.RefreshToken = tokens.RefreshToken;
            session.RefreshExpiresAt = requestedAt.AddSeconds(tokens.RefreshExpiresIn);
            CacheValidatedSession(credentialKey, session);
            return access;
        }
        catch (TransientAuthenticationFailure ex)
        {
            ct.ThrowIfCancellationRequested();
            var current = Volatile.Read(ref session.AccessToken);
            if (!validateLogin && current is not null && _timeProvider.GetUtcNow() < current.ExpiresAt)
                return current;

            throw new PaymentMethodUnavailableException(ex.Message);
        }
        catch (JsonException)
        {
            throw new PaymentMethodUnavailableException("Eulen returned an invalid authentication response.");
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async Task<(TokenResponse Tokens, DateTimeOffset RequestedAt)?> RequestTokensAsync(
        HttpClient client, Session session, string clientId, string clientSecret, string? refreshToken, CancellationToken ct)
    {
        try
        {
            var path = refreshToken is null ? "v2/auth/login" : "v2/auth/refresh";
            using var content = refreshToken is null
                ? JsonContent.Create(new { client_id = clientId, client_secret = clientSecret })
                : JsonContent.Create(new { refresh_token = refreshToken });
            // Count the reported lifetimes without adding the time spent in transit.
            var requestedAt = _timeProvider.GetUtcNow();
            using var response = await client.PostAsync(path, content, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized && refreshToken is not null)
                return null;

            var retryAfter = response.Headers.RetryAfter;
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                (response.StatusCode == HttpStatusCode.ServiceUnavailable && retryAfter is not null))
            {
                // An explicitly rate-limited refresh did not rotate the session.
                if (response.StatusCode == HttpStatusCode.TooManyRequests && refreshToken is not null)
                    session.RefreshToken = refreshToken;

                var now = _timeProvider.GetUtcNow();
                var delay = ClampDelay(retryAfter?.Delta ?? (retryAfter?.Date is { } time ? time - now : TimeSpan.FromMinutes(1)), now);
                session.AuthDeferredUntil = now + delay;
                throw new TransientAuthenticationFailure(DescribeAuthCooldown(delay));
            }

            if ((int)response.StatusCode >= 500)
                throw DeferUnavailableAuthentication(session, $"Eulen authentication failed (HTTP {(int)response.StatusCode}).");

            if (!response.IsSuccessStatusCode)
            {
                var message = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Eulen rejected the client ID or client secret.",
                    HttpStatusCode.Forbidden => "Eulen denied access for this credential.",
                    _ => $"Eulen authentication failed (HTTP {(int)response.StatusCode})."
                };
                throw new PaymentMethodUnavailableException(message);
            }

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var tokens = await JsonSerializer.DeserializeAsync<TokenResponse>(body, cancellationToken: ct)
                ?? throw new PaymentMethodUnavailableException("Eulen returned an invalid authentication response.");
            return (tokens, requestedAt);
        }
        catch (HttpRequestException)
        {
            throw DeferUnavailableAuthentication(session, "Could not reach Eulen to authenticate.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw DeferUnavailableAuthentication(session, "Eulen authentication timed out.");
        }
    }

    private TransientAuthenticationFailure DeferUnavailableAuthentication(Session session, string message)
    {
        var now = _timeProvider.GetUtcNow();
        session.AuthDeferredUntil = now + ClampDelay(TimeSpan.FromSeconds(5), now);
        return new TransientAuthenticationFailure(message);
    }

    // The token came from Eulen. The subject groups deposit cooldowns only.
    private static string? ReadPartnerId(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        var separator = token.IndexOf('.');
        if (separator < 0)
            return null;

        var payloadEnd = token.IndexOf('.', separator + 1);
        var payloadLength = payloadEnd - separator - 1;
        if (payloadLength <= 0 || payloadLength > 8192)
            return null;

        try
        {
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(token.AsSpan(separator + 1, payloadLength)));
            if (payload.RootElement.ValueKind == JsonValueKind.Object &&
                payload.RootElement.TryGetProperty("sub", out var sub) && sub.ValueKind == JsonValueKind.String &&
                sub.GetString() is { Length: > 0 and <= 128 } partnerId && !string.IsNullOrWhiteSpace(partnerId))
            {
                return partnerId;
            }
        }
        catch (FormatException) { }
        catch (JsonException) { }

        return null;
    }

    private static TimeSpan ClampDelay(TimeSpan delay, DateTimeOffset now) =>
        TimeSpan.FromTicks(Math.Clamp(delay.Ticks, 0, DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks));

    private static string DescribeAuthCooldown(TimeSpan delay) =>
        $"Eulen authentication is temporarily unavailable. Retry in {Math.Ceiling(delay.TotalSeconds)} seconds.";

    public void Dispose() => _cache.Dispose();

    private sealed class TransientAuthenticationFailure(string message) : Exception(message);

    private sealed class Session(bool fromSettings)
    {
        public bool FromSettings { get; } = fromSettings;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public AccessToken? AccessToken;
        public string? RefreshToken;
        public DateTimeOffset RefreshExpiresAt;
        public DateTimeOffset AuthDeferredUntil;
        public int PendingCalls;
    }

    private sealed class AccessToken(string value, DateTimeOffset renewAt, DateTimeOffset expiresAt)
    {
        public string Value { get; } = value;
        public DateTimeOffset RenewAt { get; } = renewAt;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public string? PartnerId { get; } = ReadPartnerId(value);
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; init; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }

        [JsonPropertyName("refresh_expires_in")]
        public int RefreshExpiresIn { get; init; }

        [JsonPropertyName("scope")]
        public string[]? Scope { get; init; }
    }
}
