using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public class DepixCredentialConfigurationTests
{
    [Fact]
    public async Task LegacyStoreDoesNotInheritAnotherPartnersCredentials()
    {
        var settings = new ServerSettings(ReadyServer());
        var service = CreateService(settings);
        var store = new PixPaymentMethodConfig
        {
            EncryptedApiKey = "old-ciphertext",
            WebhookSecretHashHex = "store-webhook-hash"
        };

        var effective = await service.GetEffectiveConfigAsync(store);

        Assert.Equal(DepixService.DepixConfigSource.Store, effective.Source);
        Assert.True(effective.RequiresCredentialMigration);
        Assert.False(effective.CredentialsConfigured);
        Assert.Equal("store-webhook-hash", effective.WebhookSecretHashHex);
        Assert.Null(effective.EncryptedClientSecret);
    }

    [Fact]
    public async Task MigratedStoreKeepsItsOwnWebhookAndCredentials()
    {
        var service = CreateService(new ServerSettings(ReadyServer()));
        var store = new PixPaymentMethodConfig
        {
            ClientId = "store-client",
            EncryptedClientSecret = "store-ciphertext",
            WebhookSecretHashHex = "store-webhook-hash",
            EncryptedApiKey = "old-ciphertext",
            UseWhitelist = true
        };

        var effective = await service.GetEffectiveConfigAsync(store);

        Assert.Equal(DepixService.DepixConfigSource.Store, effective.Source);
        Assert.True(effective.CredentialsConfigured);
        Assert.False(effective.RequiresCredentialMigration);
        Assert.Equal("store-client", effective.ClientId);
        Assert.Equal("store-ciphertext", effective.EncryptedClientSecret);
        Assert.Equal("store-webhook-hash", effective.WebhookSecretHashHex);
        Assert.True(effective.UseWhitelist);
    }

    [Fact]
    public async Task InheritingStoreFollowsTheServerMigration()
    {
        var settings = new ServerSettings(new PixServerConfig
        {
            EncryptedApiKey = "old-server-ciphertext",
            WebhookSecretHashHex = "server-webhook-hash"
        });
        var service = CreateService(settings);
        var store = new PixPaymentMethodConfig();

        var legacy = await service.GetEffectiveConfigAsync(store);
        Assert.Equal(DepixService.DepixConfigSource.Server, legacy.Source);
        Assert.True(legacy.RequiresCredentialMigration);
        Assert.False(legacy.CredentialsConfigured);

        await settings.UpdateSetting(ReadyServer());
        var migrated = await service.GetEffectiveConfigAsync(store);
        Assert.Equal(DepixService.DepixConfigSource.Server, migrated.Source);
        Assert.True(migrated.CredentialsConfigured);
        Assert.False(migrated.RequiresCredentialMigration);
        Assert.Equal(legacy.WebhookSecretHashHex, migrated.WebhookSecretHashHex);
    }

    private static PixServerConfig ReadyServer() => new()
    {
        ClientId = "server-client",
        EncryptedClientSecret = "server-ciphertext",
        WebhookSecretHashHex = "server-webhook-hash"
    };

    private static DepixService CreateService(ISettingsRepository settings) =>
        new(null!, null!, null!, null!, null!, null!, null!, null!, settings);

    private sealed class ServerSettings(PixServerConfig config) : ISettingsRepository
    {
        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class => Task.FromResult(config as T);

        public Task UpdateSetting<T>(T obj, string? name = null) where T : class
        {
            config = (PixServerConfig)(object)obj;
            return Task.CompletedTask;
        }

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            throw new NotSupportedException();
    }
}
