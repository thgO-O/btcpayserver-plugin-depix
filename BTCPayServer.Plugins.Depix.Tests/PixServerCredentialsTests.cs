using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.Depix.Controllers;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.Data.Models.ViewModels;
using BTCPayServer.Plugins.Depix.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public class PixServerCredentialsTests
{
    [Fact]
    public async Task ReplacesLegacyTokenAndRotatesClientSecretWithoutChangingWebhook()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var settings = new PixServerConfig
        {
            EncryptedApiKey = protector.Protect("fixture-legacy-token"),
            WebhookSecretHashHex = "fixture-webhook-hash",
            UseWhitelist = true,
            PassFeeToCustomer = true
        };
        var repository = new SettingsRepository(settings);
        using var factory = new AuthClientFactory();
        using var eulen = new EulenClient(factory);
        var controller = CreateController(repository, protector, eulen);

        var legacy = Assert.IsType<PixServerSettingsViewModel>(Assert.IsType<ViewResult>(await controller.PixServerSettings()).Model);
        Assert.True(legacy.RequiresCredentialMigration);
        Assert.Null(legacy.ClientSecret);

        var posted = new PixServerSettingsViewModel
        {
            ClientId = " fixture-client-id ",
            ClientSecret = " fixture-client-secret ",
            UseWhitelist = true,
            PassFeeToCustomer = true
        };
        Assert.IsType<RedirectToActionResult>(await controller.PixServerSettings(posted));

        var migrated = Assert.IsType<PixServerConfig>(await repository.GetSettingAsync<PixServerConfig>());
        Assert.Null(migrated.EncryptedApiKey);
        Assert.Equal("fixture-client-id", migrated.ClientId);
        Assert.Equal("fixture-client-secret", protector.Unprotect(migrated.EncryptedClientSecret!));
        Assert.Equal("fixture-webhook-hash", migrated.WebhookSecretHashHex);
        Assert.True(migrated.UseWhitelist);
        Assert.True(migrated.PassFeeToCustomer);
        Assert.Equal(("fixture-client-id", "fixture-client-secret"), Assert.Single(factory.LoginRequests));

        var freshController = CreateController(repository, protector, eulen);
        var saved = Assert.IsType<PixServerSettingsViewModel>(Assert.IsType<ViewResult>(await freshController.PixServerSettings()).Model);
        Assert.Equal(migrated.ClientId, saved.ClientId);
        Assert.Null(saved.ClientSecret);
        Assert.False(saved.RequiresCredentialMigration);

        posted.ClientSecret = null;
        posted.UseWhitelist = false;
        await freshController.PixServerSettings(posted);
        var unchangedCredentials = Assert.IsType<PixServerConfig>(await repository.GetSettingAsync<PixServerConfig>());
        Assert.Equal(migrated.EncryptedClientSecret, unchangedCredentials.EncryptedClientSecret);
        Assert.False(unchangedCredentials.UseWhitelist);
        Assert.Single(factory.LoginRequests);

        posted.ClientSecret = "fixture-new-secret";
        await freshController.PixServerSettings(posted);
        var rotated = Assert.IsType<PixServerConfig>(await repository.GetSettingAsync<PixServerConfig>());
        Assert.Equal("fixture-new-secret", protector.Unprotect(rotated.EncryptedClientSecret!));
        Assert.Equal("fixture-webhook-hash", rotated.WebhookSecretHashHex);
        Assert.Equal(2, factory.LoginRequests.Count);
        Assert.Equal(("fixture-client-id", "fixture-new-secret"), factory.LoginRequests[1]);
    }

    [Fact]
    public async Task ChangingClientIdRequiresAnExplicitNewSecret()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var encrypted = protector.Protect("fixture-client-secret");
        var settings = new PixServerConfig
        {
            ClientId = "original-client-id",
            EncryptedClientSecret = encrypted,
            WebhookSecretHashHex = "fixture-webhook-hash"
        };
        var repository = new SettingsRepository(settings);
        using var factory = new AuthClientFactory();
        using var eulen = new EulenClient(factory);
        var controller = CreateController(repository, protector, eulen);

        Assert.IsType<RedirectToActionResult>(await controller.PixServerSettings(new PixServerSettingsViewModel
        {
            ClientId = "replacement-client-id",
            RegenerateWebhookSecret = true
        }));

        Assert.NotNull(controller.TempData[WellKnownTempData.ErrorMessage]);
        Assert.Empty(factory.LoginRequests);
        Assert.Equal(0, repository.Updates);
        var existing = Assert.IsType<PixServerConfig>(await repository.GetSettingAsync<PixServerConfig>());
        Assert.Equal("original-client-id", existing.ClientId);
        Assert.Equal(encrypted, existing.EncryptedClientSecret);
        Assert.Equal("fixture-webhook-hash", existing.WebhookSecretHashHex);
    }

    private static PixServerSettingsController CreateController(
        ISettingsRepository repository, ISecretProtector protector, EulenClient eulen)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.invalid");
        return new PixServerSettingsController(repository, protector, eulen)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new EmptyTempDataProvider())
        };
    }

    private sealed class SettingsRepository(PixServerConfig config) : ISettingsRepository
    {
        private byte[] _stored = JsonSerializer.SerializeToUtf8Bytes(config);

        public int Updates { get; private set; }

        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class =>
            Task.FromResult(JsonSerializer.Deserialize<T>(_stored));

        public Task UpdateSetting<T>(T obj, string? name = null) where T : class
        {
            _stored = JsonSerializer.SerializeToUtf8Bytes(obj);
            Updates++;
            return Task.CompletedTask;
        }

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            throw new NotSupportedException();
    }

    private sealed class EmptyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values) => throw new NotSupportedException();
    }

    private sealed class AuthClientFactory : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string ClientId, string ClientSecret)> LoginRequests { get; } = new();

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(EulenClient.HttpClientName, name);
            return new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid/api/") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/auth/login", request.RequestUri!.AbsolutePath);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            LoginRequests.Add((
                payload.RootElement.GetProperty("client_id").GetString()!,
                payload.RootElement.GetProperty("client_secret").GetString()!));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    access_token = "fixture-access-token",
                    token_type = "Bearer",
                    expires_in = 900,
                    refresh_token = "fixture-refresh-token",
                    refresh_expires_in = 3600,
                    scope = new[] { "deposit" }
                })
            };
        }
    }
}
