namespace BTCPayServer.Plugins.Depix.Data.Models;

public sealed record PixConfigStatus(
    bool DePixActive,
    bool PixEnabled,
    bool CredentialsConfigured,
    bool RequiresCredentialMigration = false)
{
    public bool PixUsable => DePixActive && PixEnabled && CredentialsConfigured;
}
