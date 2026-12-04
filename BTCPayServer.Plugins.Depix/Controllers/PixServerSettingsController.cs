#nullable enable
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.Data.Models.ViewModels;
using BTCPayServer.Plugins.Depix.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Depix.Controllers;

[Route("server/depix")]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class PixServerSettingsController(
    ISettingsRepository settingsRepository,
    ISecretProtector protector,
    EulenClient eulenClient)
    : Controller
{
    private const string OneShotSecretKey = "ServerOneShotSecret";

    [HttpGet("settings")]
    public async Task<IActionResult> PixServerSettings()
    {
        var cfg = await settingsRepository.GetSettingAsync<PixServerConfig>() ?? new PixServerConfig();

        var webhookUrl = Utils.BuildWebhookUrl(Request);

        var oneShotSecret = TempData[OneShotSecretKey] as string;
        var credentialsConfigured = !string.IsNullOrEmpty(cfg.ClientId) && !string.IsNullOrEmpty(cfg.EncryptedClientSecret);

        string secretDisplay;
        if (!string.IsNullOrEmpty(oneShotSecret))
            secretDisplay = "";
        else if (!string.IsNullOrEmpty(cfg.WebhookSecretHashHex))
            secretDisplay = "<stored securely – regenerate to view a new one>";
        else
            secretDisplay = "<will be generated on Save>";

        var model = new PixServerSettingsViewModel
        {
            ClientId = cfg.ClientId,

            WebhookUrl = webhookUrl,
            WebhookSecretDisplay = secretDisplay,

            OneShotSecretToDisplay = oneShotSecret,
            RegenerateWebhookSecret = false,

            TelegramRegisterCommand = string.IsNullOrEmpty(oneShotSecret)
                ? null
                : $"/registerwebhook deposit {webhookUrl} {oneShotSecret}",

            CredentialsConfigured = credentialsConfigured,
            RequiresCredentialMigration = !credentialsConfigured && !string.IsNullOrEmpty(cfg.EncryptedApiKey),
            UseWhitelist = cfg.UseWhitelist,
            PassFeeToCustomer = cfg.PassFeeToCustomer
        };

        return View(model);
    }

    [HttpPost("settings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PixServerSettings(PixServerSettingsViewModel viewModel)
    {
        var cfg = await settingsRepository.GetSettingAsync<PixServerConfig>() ?? new PixServerConfig();
        var (credentials, credentialError) = await EulenCredentialSettings.PrepareAsync(
            cfg.ClientId, viewModel.ClientId, viewModel.ClientSecret, eulenClient, protector, HttpContext.RequestAborted);
        if (credentialError is not null)
        {
            TempData[WellKnownTempData.ErrorMessage] = credentialError;
            return RedirectToAction(nameof(PixServerSettings));
        }
        if (credentials is not null)
        {
            cfg.ClientId = credentials.ClientId;
            cfg.EncryptedClientSecret = credentials.EncryptedClientSecret;
            cfg.EncryptedApiKey = null;
        }

        if (string.IsNullOrEmpty(cfg.ClientId) || string.IsNullOrEmpty(cfg.EncryptedClientSecret))
        {
            TempData[WellKnownTempData.ErrorMessage] = "Enter the Eulen client ID and client secret first.";
            return RedirectToAction(nameof(PixServerSettings));
        }

        string? oneShotSecretToDisplay = null;
        if (string.IsNullOrEmpty(cfg.WebhookSecretHashHex) || viewModel.RegenerateWebhookSecret)
        {
            oneShotSecretToDisplay = Utils.GenerateHexSecret32();
            cfg.WebhookSecretHashHex = Utils.ComputeSecretHash(oneShotSecretToDisplay);
        }

        cfg.UseWhitelist = viewModel.UseWhitelist;
        cfg.PassFeeToCustomer = viewModel.PassFeeToCustomer;
        await settingsRepository.UpdateSetting(cfg);

        if (!string.IsNullOrEmpty(oneShotSecretToDisplay))
            TempData[OneShotSecretKey] = oneShotSecretToDisplay;

        TempData[WellKnownTempData.SuccessMessage] = "DePix server configuration applied";
        return RedirectToAction(nameof(PixServerSettings));
    }
}
