#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using BTCPayServer.Payments;

namespace BTCPayServer.Plugins.Depix.Errors;

public sealed class EulenDepositException : PaymentMethodUnavailableException
{
    private const string UncertainMessage =
        "Eulen did not confirm QR creation. The deposit may already exist. Check its status before trying again.";
    internal const string DepositFailedMessage = "Não foi possível gerar o Pix. Tente novamente ou escolha outro meio de pagamento.";
    internal const string DepositPendingMessage = "O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento.";

    private static readonly Regex ComplianceReference = new(
        @"\breference number:\s*([a-f0-9]{8})(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; }
    public bool OutcomeUnconfirmed { get; }
    public string DiagnosticMessage { get; }

    private EulenDepositException(string diagnosticMessage, HttpStatusCode? statusCode, TimeSpan? retryAfter = null,
        bool outcomeUnconfirmed = false)
        : base(DescribeForBuyer(retryAfter, outcomeUnconfirmed))
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
        OutcomeUnconfirmed = outcomeUnconfirmed;
        DiagnosticMessage = diagnosticMessage;
    }

    // BTCPay can include payment method exception messages in public invoice creation errors.
    private static string DescribeForBuyer(TimeSpan? retryAfter, bool outcomeUnconfirmed)
    {
        if (outcomeUnconfirmed)
            return DepositPendingMessage;
        if (retryAfter is not null)
            return "O Pix está temporariamente indisponível. Aguarde um pouco e tente novamente.";
        return DepositFailedMessage;
    }

    internal static EulenDepositException Uncertain(HttpResponseMessage? response = null) =>
        new(Describe(UncertainMessage, response), response?.StatusCode, outcomeUnconfirmed: true);

    internal static EulenDepositException LocalCooldown(TimeSpan remaining) =>
        new($"A local Eulen Pix deposit cooldown is active. Retry in {Math.Ceiling(remaining.TotalSeconds)} seconds.",
            statusCode: null, retryAfter: remaining);

    internal static EulenDepositException? FromHeaders(HttpResponseMessage response)
    {
        var status = response.StatusCode;
        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
            if (delay < TimeSpan.Zero)
                delay = TimeSpan.Zero;

            if (delay is null)
            {
                if (status == HttpStatusCode.ServiceUnavailable)
                    return Uncertain(response);

                delay = TimeSpan.FromMinutes(1);
            }

            var message = status == HttpStatusCode.TooManyRequests
                ? "Eulen's Pix request limit was reached."
                : "Eulen is temporarily not accepting new Pix deposits.";
            message += $" Try again in {Math.Ceiling(delay.Value.TotalSeconds)} seconds.";

            return new EulenDepositException(Describe(message, response), status, delay);
        }

        // HTTP 520 is an explicit business refusal. Other 5xx responses can occur after creation.
        if ((int)status is >= 500 and not 520 || status == HttpStatusCode.RequestTimeout)
            return Uncertain(response);

        var messageFromStatus = status switch
        {
            HttpStatusCode.Unauthorized => "Eulen rejected the access token. Verify the Pix credentials.",
            HttpStatusCode.Forbidden => "Eulen did not authorize the Pix deposit. Check the credential's deposit scope and account permissions.",
            _ => null
        };
        return messageFromStatus is null ? null : new EulenDepositException(Describe(messageFromStatus, response), status);
    }

    internal static EulenDepositException FromErrorBody(HttpResponseMessage response, ReadOnlyMemory<byte> body = default)
    {
        var status = response.StatusCode;
        var fallback = (int)status == 422
            ? "Eulen declined the Pix deposit after a compliance review."
            : "Eulen refused to create the Pix deposit.";
        if (body.IsEmpty)
            return new EulenDepositException(Describe(fallback, response), status);

        try
        {
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement;
            if (error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("response", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
                error = envelope;

            var code = ReadString(error, "messageCode");
            var messageForCode = DescribeCode(code, error);
            if (messageForCode is null)
            {
                code = ReadString(error, "denialCode");
                messageForCode = DescribeCode(code, error);
            }

            string? reference = null;
            if ((int)status == 422 && ReadString(error, "errorMessage") is { } rawMessage)
            {
                var match = ComplianceReference.Match(rawMessage);
                if (match.Success)
                    reference = match.Groups[1].Value;
            }

            return new EulenDepositException(
                Describe(messageForCode ?? fallback, response, messageForCode is null ? null : code, reference),
                status);
        }
        catch (JsonException)
        {
            return new EulenDepositException(Describe(fallback, response), status);
        }
    }

    internal static string? ReadString(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? DescribeCode(string? code, JsonElement error) => code switch
    {
        "BLOCKED_USER" => "Eulen blocked the payer from making the Pix deposit.",
        "BLOCKED_MERCHANT" or "MERCHANT_SUSPENDED" => "Eulen blocked Pix deposits for this merchant.",
        "COMPLIANCE_BLOCKED" => "Eulen declined the Pix deposit after a compliance review.",
        "IDENTIFICATION_REQUIRED" or "END_USER_NOT_FOUND" => "Eulen requires a valid payer identification to create the Pix deposit.",
        "END_USER_DEPOSIT_PER_TX_LIMIT_REACHED" => DescribeLimit("The deposit exceeds the payer's per-transaction limit.", error, "perTransactionLimitInCents"),
        "MERCHANT_TIER_PER_TX_CAP_EXCEEDED" => DescribeLimit("The deposit exceeds the merchant's per-transaction limit.", error, "perTransactionCapInCents"),
        "MERCHANT_TIER_DAILY_CAP_REACHED" => DescribeLimit("The deposit exceeds the merchant's remaining daily limit.", error, "maxAcceptableAmountInCents"),
        "END_USER_DEPOSIT_DAILY_LIMIT_REACHED" or "DEPOSIT_DAILY_LIMIT_REACHED" => "The payer's daily deposit limit was reached.",
        "DEPOSIT_ADDRESS_NETWORK_UNKNOWN" or "INVALID_DEPOSIT_ADDRESS" or "INVALID_SPLIT_ADDRESS" =>
            "Eulen rejected a DePix destination. Check the payout and split addresses.",
        "SPLIT_ADDRESS_NETWORK_MISMATCH" => "The payout and split addresses must use the same network.",
        "SPLIT_ADDRESS_CONFLICT" => "The payout and split addresses must be different.",
        "SPLIT_ADDRESS_REQUIRED" or "SPLIT_FEE_REQUIRED" => "Configure the split percentage and split address together.",
        "SPLIT_PORTION_TOO_LARGE" => "The split percentage is too high for this deposit amount.",
        "PERMISSION_NOT_ENABLED" => "An option in the Pix configuration is not enabled for this Eulen account.",
        "NO_BANKING_NODE_AVAILABLE" or "NETWORK_WALLET_UNAVAILABLE" => "Eulen cannot process this Pix deposit right now.",
        "MISSING_PARAMETER" or "INVALID_PARAMETER" or "CONFLICTING_PARAMETERS" => "Eulen rejected a Pix deposit parameter.",
        "UNKNOWN_API_CLIENT" => "The Eulen partner account for this credential is unavailable.",
        _ => null
    };

    private static string DescribeLimit(string message, JsonElement error, string name) =>
        error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var cents) && cents >= 0
            ? $"{message} Eulen's limit is {cents} BRL cents."
            : message;

    private static string Describe(
        string message, HttpResponseMessage? response, string? code = null, string? reference = null)
    {
        if (response is null)
            return message;

        var diagnostics = new List<string> { $"HTTP {(int)response.StatusCode}" };
        if (code is not null)
            diagnostics.Add(code);
        if (reference is not null)
            diagnostics.Add($"Eulen reference {reference}");
        AddTraceHeader(response, "X-Request-ID", diagnostics);
        AddTraceHeader(response, "X-Nonce", diagnostics);
        return $"{message} ({string.Join(", ", diagnostics)})";
    }

    private static void AddTraceHeader(HttpResponseMessage response, string name, List<string> diagnostics)
    {
        if (response.Headers.TryGetValues(name, out var values) &&
            Guid.TryParseExact(values.FirstOrDefault(), "D", out var id))
            diagnostics.Add($"{name}: {id:D}");
    }
}
