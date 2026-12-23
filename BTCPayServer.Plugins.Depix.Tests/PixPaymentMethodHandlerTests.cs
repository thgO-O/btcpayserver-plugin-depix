using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.Data.Models;
using BTCPayServer.Plugins.Depix.Errors;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public class PixPaymentMethodHandlerTests
{
    private static readonly PaymentMethodId PixPmid = new("PIX");
    private const string TestEndUserTaxNumber = "01234567890";

    [Theory]
    [InlineData("0,5", "0.5%")]
    [InlineData("0.5", "0.5%")]
    [InlineData("5%", "5%")]
    [InlineData("5,25%", "5.25%")]
    public void TryNormalizeSplitFeeAcceptsDecimalCommaWithoutThousands(string raw, string expected)
    {
        Assert.True(DepixService.TryNormalizeSplitFee(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("1,000")]
    [InlineData("1.000")]
    [InlineData("1,000.00")]
    [InlineData("1.000,00")]
    [InlineData("5 percent")]
    public void TryNormalizeSplitFeeRejectsThousandsAndFreeText(string raw)
    {
        Assert.False(DepixService.TryNormalizeSplitFee(raw, out _));
    }

    [Theory]
    [InlineData("https://example.invalid/qr.png")]
    [InlineData(null)]
    public void ApplyPromptDetailsPersistsQrAndAmountWithOrWithoutImage(string? qrImageUrl)
    {
        var handler = new TestPixHandler();
        var invoice = new InvoiceEntity
        {
            Id = "invoice-prompt-details",
            Currency = "BRL",
            Price = 12.34m,
            Status = InvoiceStatus.New
        };
        var context = new PaymentMethodContext(
            new BTCPayServer.Data.StoreData { Id = "store-prompt-details" },
            new StoreBlob(),
            new JObject(),
            handler,
            invoice,
            new InvoiceLogs(),
            invoiceRepository: null!);
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        service.ApplyPromptDetails(
            context,
            new DepixDepositResponse("qr-prompt-details", qrImageUrl, "copy-paste"),
            "depix-address",
            1234);

        var details = Assert.IsType<DePixPaymentMethodDetails>(handler.ParsePaymentPromptDetails(context.Prompt.Details));
        Assert.Equal("qr-prompt-details", details.QrId);
        Assert.Equal("copy-paste", details.CopyPaste);
        Assert.Equal(qrImageUrl, details.QrImageUrl);
        Assert.Equal(qrImageUrl ?? "copy-paste", context.Prompt.Destination);
        Assert.Equal(1234, details.ValueInCents);
    }

    [Fact]
    public void ApplyPromptDetailsPersistsP2PCommissionDetails()
    {
        var handler = new TestPixHandler();
        var invoice = new InvoiceEntity
        {
            Id = "invoice-prompt-p2p-details",
            Currency = "BRL",
            Price = 12.34m,
            Status = InvoiceStatus.New
        };
        var context = new PaymentMethodContext(
            new BTCPayServer.Data.StoreData { Id = "store-prompt-p2p-details" },
            new StoreBlob(),
            new JObject(),
            handler,
            invoice,
            new InvoiceLogs(),
            invoiceRepository: null!);
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        service.ApplyPromptDetails(
            context,
            new DepixDepositResponse("qr-p2p-details", "https://example.invalid/qr.png", "copy-paste"),
            "buyer-depix-address",
            1234,
            p2PMode: true,
            depixSplitAddress: "fresh-store-commission-address",
            p2PCommissionPercent: "5%");

        var details = Assert.IsType<DePixPaymentMethodDetails>(handler.ParsePaymentPromptDetails(context.Prompt.Details));
        Assert.True(details.P2PMode);
        Assert.Equal("buyer-depix-address", details.DepixAddress);
        Assert.Equal("fresh-store-commission-address", details.DepixSplitAddress);
        Assert.Equal("5%", details.P2PCommissionPercent);
        Assert.Null(details.SplitFee);
    }

    [Fact]
    public void ApplyPromptDetailsClearsP2PCommissionDetailsForNormalPrompt()
    {
        var handler = new TestPixHandler();
        var invoice = new InvoiceEntity
        {
            Id = "invoice-prompt-normal-clears-p2p-details",
            Currency = "BRL",
            Price = 12.34m,
            Status = InvoiceStatus.New
        };
        var context = new PaymentMethodContext(
            new BTCPayServer.Data.StoreData { Id = "store-prompt-normal-clears-p2p-details" },
            new StoreBlob(),
            new JObject(),
            handler,
            invoice,
            new InvoiceLogs(),
            invoiceRepository: null!);
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        service.ApplyPromptDetails(
            context,
            new DepixDepositResponse("qr-p2p-details", "https://example.invalid/qr-p2p.png", "copy-paste-p2p"),
            "buyer-depix-address",
            1234,
            p2PMode: true,
            depixSplitAddress: "fresh-store-commission-address",
            p2PCommissionPercent: "5%");

        service.ApplyPromptDetails(
            context,
            new DepixDepositResponse("qr-normal-details", "https://example.invalid/qr-normal.png", "copy-paste-normal"),
            "store-depix-address",
            1234);

        var details = Assert.IsType<DePixPaymentMethodDetails>(handler.ParsePaymentPromptDetails(context.Prompt.Details));
        Assert.Null(details.P2PMode);
        Assert.Null(details.DepixSplitAddress);
        Assert.Null(details.P2PCommissionPercent);
        Assert.Null(details.SplitFee);
        Assert.Equal("store-depix-address", details.DepixAddress);
        Assert.Equal("qr-normal-details", details.QrId);
    }

    [Fact]
    public void RestrictInvoiceToPixIfP2PKeepsOnlyPixPrompt()
    {
        var invoice = new InvoiceEntity
        {
            Id = "invoice-p2p-restrict-payment-methods",
            Currency = "BRL",
            Price = 12.34m,
            Status = InvoiceStatus.New
        };
        invoice.AddRate(new CurrencyPair("BRL", "BRL"), 1m);
        var pixPrompt = new PaymentPrompt
        {
            PaymentMethodId = PixPmid,
            Currency = "BRL",
            Divisibility = 2,
            Destination = "https://example.invalid/pix.png",
            Details = JToken.FromObject(new DePixPaymentMethodDetails
            {
                QrId = "qr-p2p-restrict",
                P2PMode = true
            })
        };
        var bitcoinPrompt = new PaymentPrompt
        {
            PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId("BTC"),
            Currency = "BRL",
            Divisibility = 2,
            Destination = "bitcoin-address",
            Details = new JObject()
        };
        invoice.SetPaymentPrompts(new PaymentPromptDictionary([pixPrompt, bitcoinPrompt]));

        Assert.True(P2PInvoicePaymentMethodRestrictor.TryRestrictInvoiceToPixIfP2P(invoice));

        var prompt = Assert.Single(invoice.GetPaymentPrompts());
        Assert.Equal(PixPmid, prompt.PaymentMethodId);
    }

    [Fact]
    public async Task RequestDepositUsesConfiguredSplitWhenNoOverrideIsProvided()
    {
        var capture = new CaptureDepositRequestHandler();
        using var client = new HttpClient(capture) { BaseAddress = new Uri("https://example.invalid/api/") };
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        await service.RequestDepositAsync(
            client,
            10000,
            "merchant-depix-address",
            new PixPaymentMethodConfig
            {
                DepixSplitAddress = "configured-split-address",
                SplitFee = "3%"
            },
            useWhitelist: true,
            TestEndUserTaxNumber,
            CancellationToken.None);

        var payload = JObject.Parse(capture.Body!);
        Assert.Equal(10000, payload.Value<int>("amountInCents"));
        Assert.Equal("merchant-depix-address", payload.Value<string>("depixAddress"));
        Assert.Equal(TestEndUserTaxNumber, payload.Value<string>("endUserTaxNumber"));
        Assert.False(payload.ContainsKey("endUserFullName"));
        Assert.Equal("configured-split-address", payload.Value<string>("depixSplitAddress"));
        Assert.Equal("3%", payload.Value<string>("splitFee"));
        Assert.True(payload.Value<bool>("whitelist"));
    }

    [Theory]
    [InlineData(" 012.345.678-90 ", "01234567890")]
    [InlineData("12.345.678/0001-95", "12345678000195")]
    public async Task RequestDepositRemovesTaxNumberFormattingBeforeSending(string input, string expected)
    {
        var capture = new CaptureDepositRequestHandler();
        using var client = new HttpClient(capture) { BaseAddress = new Uri("https://example.invalid/api/") };
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        await service.RequestDepositAsync(
            client,
            10000,
            "merchant-depix-address",
            new PixPaymentMethodConfig(),
            useWhitelist: false,
            input,
            CancellationToken.None);

        var payload = JObject.Parse(capture.Body!);
        Assert.Equal(expected, payload.Value<string>("endUserTaxNumber"));
    }

    [Fact]
    public async Task RequestDepositDoesNotSendConfiguredSplitFeeWithoutConfiguredSplitAddress()
    {
        var capture = new CaptureDepositRequestHandler();
        using var client = new HttpClient(capture) { BaseAddress = new Uri("https://example.invalid/api/") };
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        await service.RequestDepositAsync(
            client,
            10000,
            "merchant-depix-address",
            new PixPaymentMethodConfig
            {
                P2PMode = true,
                P2PCommissionPercent = "5%"
            },
            useWhitelist: false,
            TestEndUserTaxNumber,
            CancellationToken.None);

        var payload = JObject.Parse(capture.Body!);
        Assert.Equal("merchant-depix-address", payload.Value<string>("depixAddress"));
        Assert.False(payload.ContainsKey("depixSplitAddress"));
        Assert.False(payload.ContainsKey("splitFee"));
    }

    [Fact]
    public async Task RequestDepositUsesP2PGeneratedSplitOverride()
    {
        var capture = new CaptureDepositRequestHandler();
        using var client = new HttpClient(capture) { BaseAddress = new Uri("https://example.invalid/api/") };
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);

        await service.RequestDepositAsync(
            client,
            10000,
            "buyer-depix-address",
            new PixPaymentMethodConfig
            {
                DepixSplitAddress = "configured-split-address",
                SplitFee = "3%"
            },
            useWhitelist: false,
            TestEndUserTaxNumber,
            CancellationToken.None,
            depixSplitAddressOverride: "fresh-store-commission-address",
            splitFeeOverride: "5%");

        var payload = JObject.Parse(capture.Body!);
        Assert.Equal("buyer-depix-address", payload.Value<string>("depixAddress"));
        Assert.Equal("fresh-store-commission-address", payload.Value<string>("depixSplitAddress"));
        Assert.Equal("5%", payload.Value<string>("splitFee"));
        Assert.False(payload.ContainsKey("whitelist"));
    }

    [Theory]
    [InlineData(""" ,"qrImageUrl":"" """)]
    [InlineData(""" ,"qrImageUrl":null """)]
    [InlineData("")]
    public async Task RequestDepositAcceptsValidQrWithoutHostedImage(string imageField)
    {
        var capture = new CaptureDepositRequestHandler(
            HttpStatusCode.OK,
            $$"""{"response":{"id":"qr-id","qrCopyPaste":"copy-paste"{{imageField}}},"async":false}""");

        var deposit = await RequestTestDepositAsync(capture);

        Assert.Equal("qr-id", deposit.QrId);
        Assert.Equal("copy-paste", deposit.QrCopyPaste);
        Assert.Null(deposit.QrImageUrl);
    }

    [Theory]
    [InlineData("""{"response":{"qrCopyPaste":"copy-paste"}}""")]
    [InlineData("""{"response":{"id":"qr-id"}}""")]
    [InlineData("""{"response":null}""")]
    [InlineData("<html>edge response</html>")]
    public async Task RequestDepositTreatsUnusableSuccessAsAnUnknownOutcome(string body)
    {
        var capture = new CaptureDepositRequestHandler(HttpStatusCode.OK, body);

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => RequestTestDepositAsync(capture));

        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
        Assert.Contains("deposit may already exist", error.DiagnosticMessage);
        Assert.Equal("O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento.", error.Message);
        Assert.Equal(1, capture.RequestCount);
    }

    [Fact]
    public async Task RequestDepositPreservesSafeDiagnosticsButOmitsProviderText()
    {
        const string requestId = "7896e56c-9c92-4e8c-b4da-2c9b21209d45";
        const string nonce = "130c8491-ca33-482b-a15d-15d8dc391d03";
        var capture = new CaptureDepositRequestHandler(
            (HttpStatusCode)422,
            $$"""
            {"response":{"denialCode":"COMPLIANCE_BLOCKED","errorMessage":"Payer {{TestEndUserTaxNumber}} rejected. Support reference number: a1b2c3d4"},"async":false}
            """,
            headers =>
            {
                headers.Add("X-Request-ID", requestId);
                headers.Add("X-Nonce", nonce);
            });

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => RequestTestDepositAsync(capture));

        Assert.Equal((HttpStatusCode)422, error.StatusCode);
        Assert.Contains("COMPLIANCE_BLOCKED", error.DiagnosticMessage);
        Assert.Contains("a1b2c3d4", error.DiagnosticMessage);
        Assert.Contains(requestId, error.DiagnosticMessage);
        Assert.Contains(nonce, error.DiagnosticMessage);
        Assert.DoesNotContain(TestEndUserTaxNumber, error.DiagnosticMessage);
        Assert.DoesNotContain("rejected", error.DiagnosticMessage);
        Assert.Equal("Não foi possível gerar o Pix. Tente novamente ou escolha outro meio de pagamento.", error.Message);
        Assert.Null(error.RetryAfter);
        Assert.Equal(1, capture.RequestCount);
    }

    [Fact]
    public async Task RequestDepositReportsKnownLimitFromDefinitiveBusinessRefusal()
    {
        var capture = new CaptureDepositRequestHandler(
            (HttpStatusCode)520,
            """{"response":{"messageCode":"END_USER_DEPOSIT_PER_TX_LIMIT_REACHED","perTransactionLimitInCents":600000}}""");

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => RequestTestDepositAsync(capture));

        Assert.Contains("END_USER_DEPOSIT_PER_TX_LIMIT_REACHED", error.DiagnosticMessage);
        Assert.Contains("600000 BRL cents", error.DiagnosticMessage);
        Assert.DoesNotContain("may already exist", error.DiagnosticMessage);
        Assert.Equal("Não foi possível gerar o Pix. Tente novamente ou escolha outro meio de pagamento.", error.Message);
        Assert.Equal(1, capture.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "access token")]
    [InlineData(HttpStatusCode.Forbidden, "deposit scope")]
    [InlineData(HttpStatusCode.TooManyRequests, "request limit")]
    [InlineData(HttpStatusCode.BadGateway, "deposit may already exist")]
    public async Task RequestDepositClassifiesFlatAndNonJsonFailuresWithoutExposingBody(
        HttpStatusCode status, string expectedMessage)
    {
        var body = status == HttpStatusCode.BadGateway
            ? $"<html>{TestEndUserTaxNumber}</html>"
            : $$"""{"errorMessage":"{{TestEndUserTaxNumber}}"}""";
        var capture = new CaptureDepositRequestHandler(status, body,
            headers => headers.Add("X-Request-ID", TestEndUserTaxNumber),
            charset: status == HttpStatusCode.BadGateway ? "invalid-charset" : null);

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => RequestTestDepositAsync(capture));

        Assert.Equal(status, error.StatusCode);
        Assert.Contains(expectedMessage, error.DiagnosticMessage);
        Assert.DoesNotContain(TestEndUserTaxNumber, error.DiagnosticMessage);
        Assert.DoesNotContain("HTTP", error.Message);
        Assert.DoesNotContain(expectedMessage, error.Message);
        Assert.Equal(1, capture.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 12, 12, "Try again in 12 seconds")]
    [InlineData(HttpStatusCode.TooManyRequests, null, 60, "Try again in 60 seconds")]
    [InlineData(HttpStatusCode.ServiceUnavailable, 300, 300, "temporarily not accepting")]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, null, "deposit may already exist")]
    public async Task RequestDepositDistinguishesRetryAfterFromAnUnconfirmedDepositWithUnreadableBody(
        HttpStatusCode status, int? delaySeconds, int? expectedDelaySeconds, string expectedMessage)
    {
        const string requestId = "7896e56c-9c92-4e8c-b4da-2c9b21209d45";
        var capture = new CaptureDepositRequestHandler(
            status,
            configureHeaders: headers =>
            {
                headers.Add("X-Request-ID", requestId);
                if (delaySeconds is { } seconds)
                    headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            },
            responseContent: new TestResponseContent(_ => throw new IOException("Response body ended unexpectedly.")));

        var error = await Assert.ThrowsAsync<EulenDepositException>(() => RequestTestDepositAsync(capture));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(expectedDelaySeconds is { } delay ? TimeSpan.FromSeconds(delay) : (TimeSpan?)null, error.RetryAfter);
        Assert.Contains(expectedMessage, error.DiagnosticMessage);
        Assert.Contains(requestId, error.DiagnosticMessage);
        Assert.Equal(expectedDelaySeconds is not null
            ? "O Pix está temporariamente indisponível. Aguarde um pouco e tente novamente."
            : "O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento.", error.Message);
        Assert.Equal(1, capture.RequestCount);
    }

    [Fact]
    public async Task RequestDepositBoundsStalledBodyReadsByClientTimeout()
    {
        var capture = new CaptureDepositRequestHandler(responseContent: new TestResponseContent(ct =>
            Task.Delay(Timeout.InfiniteTimeSpan, ct)));

        var error = await Assert.ThrowsAsync<EulenDepositException>(() =>
            RequestTestDepositAsync(capture, TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
        Assert.Contains("deposit may already exist", error.DiagnosticMessage);
        Assert.Equal("O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento.", error.Message);
        Assert.Equal(1, capture.RequestCount);
    }

    [Fact]
    public async Task RequestDepositPreservesCallerCancellationDuringBodyRead()
    {
        using var cancellation = new CancellationTokenSource();
        var bodyReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new CaptureDepositRequestHandler(responseContent: new TestResponseContent(ct =>
        {
            bodyReadStarted.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }));

        var pending = RequestTestDepositAsync(capture, ct: cancellation.Token);
        await bodyReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, capture.RequestCount);
    }

    [Fact]
    public void PayerTaxNumberReadsInvoiceMetadata()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "ResolvePayerTaxNumber",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            new Dictionary<string, JToken>
            {
                ["endUserTaxNumber"] = $" {TestEndUserTaxNumber} "
            },
            null
        ];

        var taxNumber = Assert.IsType<string>(method.Invoke(null, args));
        Assert.Equal(TestEndUserTaxNumber, taxNumber);
    }

    [Fact]
    public void PayerTaxNumberReadsPendingPosFormResponse()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "ResolvePayerTaxNumber",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            null,
            JObject.Parse($$"""{"endUserTaxNumber":"{{TestEndUserTaxNumber}}"}""")
        ];

        var taxNumber = Assert.IsType<string>(method.Invoke(null, args));
        Assert.Equal(TestEndUserTaxNumber, taxNumber);
    }

    [Fact]
    public void PayerTaxNumberRejectsNumericMetadata()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "ResolvePayerTaxNumber",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            new Dictionary<string, JToken>
            {
                ["endUserTaxNumber"] = new JValue(99999999999L)
            },
            null
        ];

        var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, args));
        var unavailable = Assert.IsType<PaymentMethodUnavailableException>(ex.InnerException);
        Assert.Contains("string", unavailable.Message);
    }

    [Fact]
    public void PayerTaxNumberIsRequired()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "ResolvePayerTaxNumber",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            new Dictionary<string, JToken>
            {
                ["buyerName"] = "Alice Buyer"
            },
            null
        ];

        var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, args));
        var unavailable = Assert.IsType<PaymentMethodUnavailableException>(ex.InnerException);
        Assert.Contains("CPF/CNPJ", unavailable.Message);
    }

    [Fact]
    public void P2PDestinationAddressRejectsNonStringMetadataAsUnavailable()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "TryGetP2PDestinationAddress",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            new Dictionary<string, JToken>
            {
                ["depixAddress"] = new JValue(123)
            },
            null,
            null
        ];

        var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, args));
        var unavailable = Assert.IsType<PaymentMethodUnavailableException>(ex.InnerException);
        Assert.Equal("P2P mode requires a DePix address", unavailable.Message);
    }

    [Fact]
    public void P2PDestinationAddressReadsPendingPosFormResponse()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "TryGetP2PDestinationAddress",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            null,
            JObject.Parse("""{"depixAddress":" buyer-depix-address "}"""),
            null
        ];

        var found = Assert.IsType<bool>(method.Invoke(null, args));

        Assert.True(found);
        Assert.Equal("buyer-depix-address", args[2]);
    }

    [Fact]
    public void P2PDestinationAddressPrefersInvoiceMetadataOverPendingPosFormResponse()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "TryGetP2PDestinationAddress",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            new Dictionary<string, JToken>
            {
                ["depixAddress"] = "metadata-depix-address"
            },
            JObject.Parse("""{"depixAddress":"form-depix-address"}"""),
            null
        ];

        var found = Assert.IsType<bool>(method.Invoke(null, args));

        Assert.True(found);
        Assert.Equal("metadata-depix-address", args[2]);
    }

    [Fact]
    public void P2PDestinationAddressRejectsNonStringFormResponseAsUnavailable()
    {
        var method = typeof(PixPaymentMethodHandler).GetMethod(
            "TryGetP2PDestinationAddress",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        object?[] args =
        [
            null,
            JObject.Parse("""{"depixAddress":123}"""),
            null
        ];

        var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, args));
        var unavailable = Assert.IsType<PaymentMethodUnavailableException>(ex.InnerException);
        Assert.Equal("P2P mode requires a DePix address", unavailable.Message);
    }

    private sealed class TestPixHandler : IPaymentMethodHandler
    {
        public PaymentMethodId PaymentMethodId => PixPmid;
        public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

        public Task ConfigurePrompt(PaymentMethodContext context)
        {
            return Task.CompletedTask;
        }

        public Task BeforeFetchingRates(PaymentMethodContext context)
        {
            return Task.CompletedTask;
        }

        public object ParsePaymentPromptDetails(JToken details)
        {
            return details.ToObject<DePixPaymentMethodDetails>(Serializer)!;
        }

        public object ParsePaymentMethodConfig(JToken config)
        {
            return new object();
        }

        public object ParsePaymentDetails(JToken details)
        {
            return details.ToObject<DePixPaymentData>(Serializer)!;
        }
    }

    private static async Task<DepixDepositResponse> RequestTestDepositAsync(
        HttpMessageHandler handler, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/api/") };
        if (timeout is { } duration)
            client.Timeout = duration;
        var service = new DepixService(null!, null!, null!, null!, null!, null!, null!, null!, null!);
        return await service.RequestDepositAsync(
            client,
            10000,
            "buyer-depix-address",
            new PixPaymentMethodConfig(),
            useWhitelist: false,
            TestEndUserTaxNumber,
            ct);
    }

    private sealed class TestResponseContent(Func<CancellationToken, Task> writeBody) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            writeBody(CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            writeBody(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CaptureDepositRequestHandler(
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string responseBody = """
                              {
                                "response": {
                                  "id": "qr-id",
                                  "qrImageUrl": "https://example.invalid/qr.png",
                                  "qrCopyPaste": "copy-paste"
                                }
                              }
                              """,
        Action<HttpResponseHeaders>? configureHeaders = null,
        string? charset = null,
        HttpContent? responseContent = null) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(statusCode)
            {
                Content = responseContent ?? new StringContent(responseBody)
            };
            if (charset is not null)
                response.Content.Headers.ContentType!.CharSet = charset;
            configureHeaders?.Invoke(response.Headers);
            return response;
        }
    }
}
