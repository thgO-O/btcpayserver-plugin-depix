#nullable enable
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Depix.Services;

internal static class EulenCredentialSettings
{
    internal sealed record Replacement(string ClientId, string EncryptedClientSecret);

    internal static async Task<(Replacement? Credentials, string? Error)> PrepareAsync(
        string? currentClientId,
        string? clientId,
        string? clientSecret,
        EulenClient client,
        ISecretProtector protector,
        CancellationToken cancellationToken)
    {
        clientId = clientId?.Trim();
        clientSecret = clientSecret?.Trim();
        if ((clientId ?? "") == (currentClientId ?? "") && string.IsNullOrEmpty(clientSecret))
            return (null, null);

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            return (null, "Enter both the Eulen client ID and client secret to change credentials.");

        var error = await client.ValidateCredentialsAsync(clientId, clientSecret, cancellationToken);
        if (error is not null)
            return (null, error);

        return (new Replacement(clientId, protector.Protect(clientSecret)), null);
    }
}
