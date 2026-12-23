#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Altcoins;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.Errors;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Plugins.PointOfSale.Controllers;
using BTCPayServer.Services.Apps;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using JsonSerializer = Newtonsoft.Json.JsonSerializer;

namespace BTCPayServer.Plugins.Depix.PaymentHandlers;

/// <summary>
/// Handler for Pix payment method
/// </summary>
public class PixPaymentMethodHandler(
    BTCPayNetworkProvider networkProvider,
    DepixService depixService,
    IHttpContextAccessor httpContextAccessor,
    ISecretProtector secretProtector,
    EulenClient eulenClient,
    ILogger<PixPaymentMethodHandler> logger)
    : IPaymentMethodHandler, IHasNetwork
{
    private const string P2PDepixAddressMetadataKey = "depixAddress";
    private const string EndUserTaxNumberMetadataKey = "endUserTaxNumber";

    /// <summary>
    /// The payment method ID for Pix
    /// </summary>
    public PaymentMethodId PaymentMethodId => DePixPlugin.PixPmid;

    /// <summary>
    /// The network associated with this handler
    /// </summary>
    public BTCPayNetwork Network { get; } = networkProvider.GetNetwork<ElementsBTCPayNetwork>("DePix");

    /// <summary>
    /// Called before fetching rates to configure the prompt
    /// </summary>
    /// <param name="context">The payment method context</param>
    public async Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = "BRL";
        context.Prompt.Divisibility = 2;

        var cfgToken = context.Store.GetPaymentMethodConfigs().TryGetValue(PaymentMethodId, out var token) ? token : null;
        var pixCfg = cfgToken is null ? null : ParsePaymentMethodConfig(cfgToken) as PixPaymentMethodConfig;
        var effectiveConfig = await depixService.GetEffectiveConfigAsync(pixCfg);
        
        context.Prompt.PaymentMethodFee = effectiveConfig.CredentialsConfigured && effectiveConfig.PassFeeToCustomer
            ? 1.00m
            : 0.00m;

        // Validate open amounts and persist identification prompts during creation even in lazy mode.
        if (context.Prompt.Inactive &&
            (context.InvoiceEntity.IsUnsetTopUp() || CanCollectIdentificationAtCheckout(context.InvoiceEntity)))
            context.Prompt.Inactive = false;
    }

    /// <summary>
    /// Configures the payment prompt with Pix details
    /// </summary>
    /// <param name="context">The payment method context</param>
    /// <exception cref="PaymentMethodUnavailableException">Thrown if configuration is missing or invalid</exception>
    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        try
        {
            await ConfigurePromptAsync(context, null);
        }
        catch (EulenDepositException ex)
        {
            // The host may return invoice creation logs to the buyer; keep diagnostics in the server log.
            logger.LogWarning("Eulen could not complete a Pix deposit for invoice {InvoiceId}. {Reason}",
                context.InvoiceEntity.Id, ex.DiagnosticMessage);
            throw;
        }
    }

    internal Task<bool> TryConfigureIdentifiedPromptAsync(
        PaymentMethodContext context, string payerTaxNumber, Func<decimal, Task<bool>> canDispatchDeposit,
        Action<bool> setDepositMayExist) =>
        ConfigurePromptAsync(context, payerTaxNumber, canDispatchDeposit, setDepositMayExist);

    private async Task<bool> ConfigurePromptAsync(
        PaymentMethodContext context, string? payerTaxNumber, Func<decimal, Task<bool>>? canDispatchDeposit = null,
        Action<bool>? setDepositMayExist = null)
    {
        if (context.InvoiceEntity.IsUnsetTopUp())
            throw new PaymentMethodUnavailableException("Pix requires a fixed invoice amount.");

        var store = context.Store;
        if (ParsePaymentMethodConfig(store.GetPaymentMethodConfigs()[PaymentMethodId]) is not PixPaymentMethodConfig pixCfg)
            throw new PaymentMethodUnavailableException("DePix payment method not configured");

        var effectiveConfig = await depixService.GetEffectiveConfigAsync(pixCfg);
        if (effectiveConfig.RequiresCredentialMigration)
            throw new PaymentMethodUnavailableException("Replace the legacy Eulen API token with client credentials in Pix settings.");
        if (!effectiveConfig.CredentialsConfigured)
            throw new PaymentMethodUnavailableException("Eulen client credentials or webhook secret are missing in Pix settings.");

        var clientId = effectiveConfig.ClientId!;
        var clientSecret = secretProtector.Unprotect(effectiveConfig.EncryptedClientSecret!);
        if (string.IsNullOrWhiteSpace(clientSecret))
            throw new PaymentMethodUnavailableException("The stored Eulen client secret could not be read. Enter it again in Pix settings.");

        var metadata = context.InvoiceEntity.Metadata?.AdditionalData;
        var formValues = payerTaxNumber is null ? TryParseFormResponse(GetCurrentFormResponse()) : null;
        if (payerTaxNumber is null && CanCollectIdentificationAtCheckout(context.InvoiceEntity, formValues))
        {
            context.Prompt.Details = JToken.FromObject(new DePixPaymentMethodDetails
            {
                CheckoutState = PixCheckoutState.PayerIdentificationRequired
            }, Serializer);
            return true;
        }

        var endUserTaxNumber = payerTaxNumber ?? ResolvePayerTaxNumber(metadata, formValues);
        var amountDue = context.Prompt.Calculate().Due;
        var amountInCents = (int)Math.Round(amountDue * 100m, MidpointRounding.AwayFromZero);
        string? p2PDestinationAddress = null;
        var p2PMode = payerTaxNumber is null && pixCfg.P2PMode && TryGetP2PDestinationAddress(
            metadata,
            metadata?.ContainsKey(P2PDepixAddressMetadataKey) is true ? null : formValues,
            out p2PDestinationAddress);

        await eulenClient.PrepareDepositAsync(clientId, clientSecret, CancellationToken.None);
        string address;

        string? depixSplitAddress = null;
        string? p2PCommissionPercent = null;
        try
        {
            address = p2PMode
                ? p2PDestinationAddress!
                : await depixService.GenerateFreshDePixAddress(store.Id);

            if (p2PMode)
            {
                if (string.IsNullOrWhiteSpace(pixCfg.P2PCommissionPercent) ||
                    !DepixService.TryNormalizeSplitFee(pixCfg.P2PCommissionPercent, out p2PCommissionPercent))
                {
                    throw new PaymentMethodUnavailableException("P2P mode requires a seller commission percentage");
                }

                depixSplitAddress = await depixService.GenerateFreshDePixAddress(store.Id);
            }
        }
        catch (Exception ex) when (ex is PixPluginException or PixPaymentException)
        {
            throw new PaymentMethodUnavailableException(ex.Message);
        }
        Action? onDepositDispatch = setDepositMayExist is null ? null : () => setDepositMayExist(true);
        var retrying = false;
        DepixDepositResponse deposit;
        while (true)
        {
            using var client = await eulenClient.CreateDepositClientAsync(clientId, clientSecret, CancellationToken.None);
            if (canDispatchDeposit is not null && !await canDispatchDeposit(amountDue))
                return false;

            try
            {
                deposit = await depixService.RequestDepositAsync(
                    client,
                    amountInCents,
                    address,
                    pixCfg,
                    effectiveConfig.UseWhitelist,
                    endUserTaxNumber,
                    CancellationToken.None,
                    depixSplitAddress,
                    p2PCommissionPercent,
                    sendDepositAsync: (request, ct) =>
                        eulenClient.SendDepositAsync(client, clientId, clientSecret, request, ct, onDepositDispatch));
                break;
            }
            catch (EulenDepositException ex)
            {
                var accessToken = client.DefaultRequestHeaders.Authorization?.Parameter;
                if (ex.StatusCode == HttpStatusCode.Unauthorized && !ex.OutcomeUnconfirmed && accessToken is not null)
                {
                    eulenClient.InvalidateAccessToken(clientId, clientSecret, accessToken);
                    if (!retrying && canDispatchDeposit is not null)
                    {
                        retrying = true;
                        // The confirmed 401 leaves no deposit to reconcile while the token is renewed.
                        setDepositMayExist?.Invoke(false);
                        continue;
                    }
                }

                // A local cooldown already has a deadline. Only a new provider response may defer deposits again.
                if (ex.StatusCode is not null && ex.RetryAfter is { } retryAfter)
                    eulenClient.DeferDeposits(clientId, clientSecret, accessToken, retryAfter);

                throw;
            }
        }

        if (payerTaxNumber is not null)
            context.Prompt.Details = null;
        depixService.ApplyPromptDetails(context, deposit, address, amountInCents, p2PMode, depixSplitAddress, p2PCommissionPercent);
        return true;
    }

    private bool CanCollectIdentificationAtCheckout(InvoiceEntity invoice, JObject? formValues = null)
    {
        var action = httpContextAccessor.HttpContext?.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (action is null || action.ControllerTypeInfo.AsType() != typeof(UIPointOfSaleController) ||
            action.ActionName != nameof(UIPointOfSaleController.ViewPointOfSale) ||
            AppService.GetAppInternalTags(invoice).Length == 0 ||
            invoice.Metadata?.AdditionalData is not { } metadata ||
            !metadata.TryGetValue("receiptData", out var receiptData) || receiptData.Type != JTokenType.Object)
        {
            return false;
        }

        formValues ??= TryParseFormResponse(GetCurrentFormResponse());
        metadata.TryGetValue(EndUserTaxNumberMetadataKey, out var taxNumber);
        return !metadata.ContainsKey(P2PDepixAddressMetadataKey) && IsMissingPayerTaxNumber(taxNumber) &&
               formValues?.Property(P2PDepixAddressMetadataKey) is null &&
               IsMissingPayerTaxNumber(formValues?.GetValue(EndUserTaxNumberMetadataKey));
    }

    private static bool IsMissingPayerTaxNumber(JToken? token) =>
        token is null || token.Type == JTokenType.Null ||
        (token.Type == JTokenType.String && string.IsNullOrWhiteSpace(token.Value<string>()));

    private static bool TryGetP2PDestinationAddress(
        IDictionary<string, JToken>? metadata,
        JObject? formValues,
        out string? address)
    {
        address = null;
        var token = metadata is not null && metadata.TryGetValue(P2PDepixAddressMetadataKey, out var value)
            ? value
            : formValues?.GetValue(P2PDepixAddressMetadataKey);

        if (token is null)
            return false;

        if (token.Type != JTokenType.String)
            throw new PaymentMethodUnavailableException("P2P mode requires a DePix address");

        address = token.Value<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(address))
            throw new PaymentMethodUnavailableException("P2P mode requires a DePix address");

        return true;
    }

    private string? GetCurrentFormResponse()
    {
        var request = httpContextAccessor.HttpContext?.Request;
        if (request is null)
            return null;

        if (request.HasFormContentType && request.Form.TryGetValue("formResponse", out var formResponse))
            return formResponse.ToString();

        return request.Query.TryGetValue("formResponse", out var queryFormResponse)
            ? queryFormResponse.ToString()
            : null;
    }

    private static string ResolvePayerTaxNumber(IDictionary<string, JToken>? metadata, JObject? formValues) =>
        TryGetString(metadata, EndUserTaxNumberMetadataKey) ??
        TryGetString(formValues?.GetValue(EndUserTaxNumberMetadataKey)) ?? throw new PaymentMethodUnavailableException(
            "Pix requires payer CPF/CNPJ in invoice metadata or POS form field endUserTaxNumber. Send it as a string.");

    private static JObject? TryParseFormResponse(string? formResponse)
    {
        if (string.IsNullOrWhiteSpace(formResponse))
            return null;

        try
        {
            return JObject.Parse(formResponse);
        }
        catch (JsonReaderException)
        {
            return null;
        }
    }

    private static string? TryGetString(IDictionary<string, JToken>? values, string key)
    {
        if (values is null || !values.TryGetValue(key, out var token))
            return null;

        return TryGetString(token);
    }

    private static string? TryGetString(JToken? token)
    {
        if (token?.Type != JTokenType.String)
            return null;

        var value = token.Value<string>()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// JSON serializer for the handler
    /// </summary>
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    
    /// <summary>
    /// Parses payment prompt details from JSON
    /// </summary>
    /// <param name="details">The JSON details</param>
    /// <returns>The parsed DePixPaymentMethodDetails</returns>
    public object ParsePaymentPromptDetails(JToken details)
    {
        return details.ToObject<DePixPaymentMethodDetails>(Serializer);
    }

    /// <summary>
    /// Parses payment method configuration from JSON
    /// </summary>
    /// <param name="config">The JSON configuration</param>
    /// <returns>The parsed PixPaymentMethodConfig</returns>
    public object ParsePaymentMethodConfig(JToken config)
    {
        return config.ToObject<PixPaymentMethodConfig>(Serializer) ??
               throw new FormatException($"Invalid {nameof(PixPaymentMethodHandler)}");
    }

    /// <summary>
    /// Parses payment details from JSON
    /// </summary>
    /// <param name="details">The JSON details</param>
    /// <returns>The parsed DePixPaymentData</returns>
    public object ParsePaymentDetails(JToken details)
    {
        return details.ToObject<DePixPaymentData>(Serializer) ??
               throw new FormatException($"Invalid {nameof(PixPaymentMethodHandler)}");
    }
}

/// <summary>
/// Data model for DePix payment data
/// </summary>
public class DePixPaymentData
{
    /// <summary>
    /// The QR code ID
    /// </summary>
    public string? QrId { get; set; }
    /// <summary>
    /// The bank transaction ID
    /// </summary>
    public string? BankTxId { get; set; }
    /// <summary>
    /// The blockchain transaction ID
    /// </summary>
    public string? BlockchainTxId { get; set; }
    /// <summary>
    /// The status of the payment
    /// </summary>
    public string? Status { get; set; }
    /// <summary>
    /// The value in cents
    /// </summary>
    public int? ValueInCents { get; set; }
    /// <summary>
    /// The Pix key used
    /// </summary>
    public string? PixKey { get; set; }
    /// <summary>
    /// The payer's name
    /// </summary>
    public string? PayerName { get; set; }
    /// <summary>
    /// The payer's EUID
    /// </summary>
    public string? PayerEuid { get; set; }
    /// <summary>
    /// The payer's tax number
    /// </summary>
    public string? PayerTaxNumber { get; set; }
    /// <summary>
    /// Message from the customer
    /// </summary>
    public string? CustomerMessage { get; set; }
}

/// <summary>
/// Details for DePix payment method
/// </summary>
public class DePixPaymentMethodDetails
{
    [JsonProperty("checkoutState", NullValueHandling = NullValueHandling.Ignore)]
    public PixCheckoutState? CheckoutState { get; set; }

    [JsonProperty("definitiveRefusals", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public int DefinitiveRefusals { get; set; }

    /// <summary>
    /// The QR code ID
    /// </summary>
    public string? QrId { get; set; }
    /// <summary>
    /// The QR code image URL
    /// </summary>
    public string? QrImageUrl { get; set; }
    /// <summary>
    /// The copy-paste code for the QR
    /// </summary>
    public string? CopyPaste { get; set; }
    /// <summary>
    /// The DePix address
    /// </summary>
    public string? DepixAddress { get; set; }
    /// <summary>
    /// Whether this Pix deposit was created in P2P mode
    /// </summary>
    [JsonProperty("p2pMode")]
    public bool? P2PMode { get; set; }
    /// <summary>
    /// The DePix split address used for seller commission
    /// </summary>
    public string? DepixSplitAddress { get; set; }
    /// <summary>
    /// The seller commission percentage used for P2P sales
    /// </summary>
    [JsonProperty("p2pCommissionPercent")]
    public string? P2PCommissionPercent { get; set; }
    /// <summary>
    /// Legacy split percentage field used by older P2P prompt details
    /// </summary>
    public string? SplitFee { get; set; }
    /// <summary>
    /// The status of the payment
    /// </summary>
    public string? Status { get; set; }
    /// <summary>
    /// The value in cents
    /// </summary>
    public int? ValueInCents { get; set; }
    /// <summary>
    /// Expiration time
    /// </summary>
    public string? Expiration { get; set; }
    /// The Pix key
    /// </summary>
    public string? PixKey { get; set; }
    /// <summary>
    /// Payer details
    /// </summary>
    public PayerDetails? Payer { get; set; }

    /// <summary>
    /// Payer details class
    /// </summary>
    public class PayerDetails
    {
        /// <summary>
        /// Payer name
        /// </summary>
        public string? Name { get; set; }
        /// <summary>
        /// Payer EUID
        /// </summary>
        public string? Euid { get; set; }
        /// <summary>
        /// Payer tax number
        /// </summary>
        public string? TaxNumber { get; set; }
        /// <summary>
        /// Payer message
        /// </summary>
        public string? Message { get; set; }
    }
}

[JsonConverter(typeof(StringEnumConverter))]
public enum PixCheckoutState
{
    PayerIdentificationRequired,
    DepositPending,
    PayerIdentificationAttemptsExhausted
}
