#nullable enable
namespace BTCPayServer.Plugins.Depix.Data.Models.ViewModels;

public class PixServerSettingsViewModel
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public bool CredentialsConfigured { get; set; }
    public bool RequiresCredentialMigration { get; set; }

    public string? WebhookUrl { get; set; }
    public string? WebhookSecretDisplay { get; set; }

    public string? OneShotSecretToDisplay { get; set; }
    public bool RegenerateWebhookSecret { get; set; }

    public string? TelegramRegisterCommand { get; set; }

    public bool UseWhitelist { get; set; }
    public bool PassFeeToCustomer { get; set; }
}
