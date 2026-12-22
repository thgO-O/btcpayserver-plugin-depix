#nullable enable
using System;
using System.Globalization;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.Errors;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.Depix.Controllers;

[AllowAnonymous]
[Route("depix/checkout/{invoiceId}/pix")]
public class PixCheckoutController(
    InvoiceRepository invoiceRepository,
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    EventAggregator events,
    IRateLimitService rateLimits,
    ILogger<PixCheckoutController> logger) : Controller
{
    private const int MaxDefinitiveRefusals = 3;

    // The public checkout ID grants access to this invoice. JSON-only POSTs can also work in an embedded checkout.
    [HttpPost]
    [DisableCors]
    [IgnoreAntiforgeryToken]
    [Consumes("application/json")]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> SubmitPayerIdentification(string invoiceId, [FromBody] JObject? submission)
    {
        var token = submission?["endUserTaxNumber"];
        var taxNumber = token?.Type == JTokenType.String && token.Value<string>() is { Length: <= 24 } input
            ? DepixService.NormalizeEndUserTaxNumber(input)
            : null;
        if (taxNumber is null)
            return BadRequest(new { message = "Informe um CPF com 11 dígitos ou um CNPJ com 14 caracteres e dois dígitos no final." });

        // Share the POS rate policy, with a separate budget for the Pix step at each IP.
        var address = HttpContext.Connection.RemoteIpAddress;
        if (!await rateLimits.Throttle(ZoneLimits.PublicInvoices, $"pix-checkout:{address}", HttpContext.RequestAborted))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "Muitas tentativas de gerar o Pix. Aguarde um pouco e tente novamente." });
        }

        var paymentMethodId = DePixPlugin.PixPmid;
        if (!handlers.TryGetValue(paymentMethodId, out var paymentMethod) || paymentMethod is not PixPaymentMethodHandler handler)
            return NotFound();

        var (prompt, claimed) = await UpdatePromptAsync(invoiceId, handler,
            PixCheckoutState.PayerIdentificationRequired, current => new()
            {
                CheckoutState = PixCheckoutState.DepositPending,
                DefinitiveRefusals = current.DefinitiveRefusals
            });
        if (prompt is null)
            return NotFound(new { message = "O Pix não está disponível para esta cobrança." });
        if (claimed is null)
        {
            if (!string.IsNullOrEmpty(prompt.Destination))
                return NoContent();

            return handler.ParsePaymentPromptDetails(prompt.Details) is DePixPaymentMethodDetails
                { CheckoutState: PixCheckoutState.PayerIdentificationAttemptsExhausted }
                ? AttemptsExhausted()
                : Pending();
        }

        var depositMayExist = false;
        bool configured;
        try
        {
            var invoice = prompt.ParentEntity;
            var store = await storeRepository.FindStore(invoice.StoreId);
            var config = store?.GetPaymentMethodConfig(paymentMethodId, onlyEnabled: true);
            if (store is null || config is null)
                throw new PaymentMethodUnavailableException("Pix is disabled for the store.");

            var paymentContext = new PaymentMethodContext(store, store.GetStoreBlob(), config, handler, invoice,
                new InvoiceLogs(), invoiceRepository) { Prompt = prompt };
            configured = await handler.TryConfigureIdentifiedPromptAsync(paymentContext, taxNumber,
                amount => CanDispatchDepositAsync(invoiceId, handler, amount), mayExist => depositMayExist = mayExist);
        }
        catch (EulenDepositException ex) when (ex.OutcomeUnconfirmed)
        {
            // The provider may already have created a deposit. Keep the claim until this invoice expires.
            logger.LogWarning("Eulen did not confirm a Pix deposit for invoice {InvoiceId}. {Reason}", invoiceId, ex.Message);
            return Pending();
        }
        catch (EulenDepositException ex)
        {
            if (await ReleaseClaimAsync(invoiceId, handler, countRefusal: ex.RetryAfter is null))
                return AttemptsExhausted();

            if (ex.RetryAfter is { } retryAfter)
            {
                Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = ex.Message });
            }

            return UnprocessableEntity(new { message = ex.Message });
        }
        catch (Exception ex) when (!depositMayExist)
        {
            logger.LogWarning("Pix preparation failed for invoice {InvoiceId}. {ErrorType}", invoiceId, ex.GetType().Name);
            await ReleaseClaimAsync(invoiceId, handler);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Não foi possível gerar o Pix. Tente novamente ou escolha outro meio de pagamento." });
        }
        catch (Exception ex)
        {
            logger.LogError("Could not complete Pix deposit creation for invoice {InvoiceId}. {ErrorType}",
                invoiceId, ex.GetType().Name);
            return Pending();
        }

        if (!configured)
        {
            await ReleaseClaimAsync(invoiceId, handler);
            return Conflict(new { message = "A cobrança mudou. Confira a situação e o valor antes de tentar novamente." });
        }

        var details = (DePixPaymentMethodDetails)handler.ParsePaymentPromptDetails(prompt.Details);
        var (_, saved) = await UpdatePromptAsync(invoiceId, handler, PixCheckoutState.DepositPending, _ => details, prompt.Destination);
        if (saved is null)
            return Pending();

        events.Publish(new InvoiceNewPaymentDetailsEvent(invoiceId, details, paymentMethodId));
        return NoContent();
    }

    private async Task<bool> CanDispatchDepositAsync(string invoiceId, PixPaymentMethodHandler handler, decimal amountDue)
    {
        var invoice = await invoiceRepository.GetInvoice(invoiceId);
        if (invoice is null || !IsOpenForPayment(invoice) ||
            invoice.GetPaymentPrompt(handler.PaymentMethodId) is not { Activated: true, Details: not null } prompt)
            return false;

        var details = handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails;
        return details?.CheckoutState == PixCheckoutState.DepositPending && prompt.Calculate().Due == amountDue;
    }

    private static bool IsOpenForPayment(InvoiceEntity invoice) =>
        !invoice.Archived && invoice.Status == InvoiceStatus.New && !invoice.IsExpired();

    private ConflictObjectResult Pending() => Conflict(new
    {
        message = "O QR Pix está sendo gerado ou ainda aguarda confirmação. Se o QR não aparecer, use outro meio de pagamento."
    });

    private ObjectResult AttemptsExhausted() => StatusCode(StatusCodes.Status429TooManyRequests, new
    {
        message = "Limite de tentativas de Pix atingido nesta cobrança. Escolha outro meio de pagamento ou peça uma nova cobrança."
    });

    private async Task<bool> ReleaseClaimAsync(string invoiceId, PixPaymentMethodHandler handler, bool countRefusal = false)
    {
        var (_, updated) = await UpdatePromptAsync(invoiceId, handler, PixCheckoutState.DepositPending, current =>
        {
            var refusals = current.DefinitiveRefusals + (countRefusal ? 1 : 0);
            return new()
            {
                CheckoutState = refusals >= MaxDefinitiveRefusals
                    ? PixCheckoutState.PayerIdentificationAttemptsExhausted
                    : PixCheckoutState.PayerIdentificationRequired,
                DefinitiveRefusals = refusals
            };
        });
        if (updated is not null)
            events.Publish(new InvoiceNewPaymentDetailsEvent(invoiceId, updated, handler.PaymentMethodId));

        return updated?.CheckoutState == PixCheckoutState.PayerIdentificationAttemptsExhausted;
    }

    private async Task<(PaymentPrompt? Prompt, DePixPaymentMethodDetails? Updated)> UpdatePromptAsync(
        string invoiceId, PixPaymentMethodHandler handler, PixCheckoutState expectedState,
        Func<DePixPaymentMethodDetails, DePixPaymentMethodDetails> updateDetails, string? destination = null)
    {
        while (true)
        {
            await using var db = invoiceRepository.DbContextFactory.CreateContext();
            var row = await db.Invoices.Include(i => i.Payments).SingleOrDefaultAsync(i => i.Id == invoiceId);
            if (row is null)
                return (null, null);

            var invoice = row.GetBlob();
            var prompt = invoice.GetPaymentPrompt(handler.PaymentMethodId);
            if (prompt is not { Activated: true, Details: not null } || (expectedState == PixCheckoutState.PayerIdentificationRequired &&
                (!IsOpenForPayment(invoice) || prompt.Calculate().Due <= 0)))
                return (null, null);

            var current = handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails;
            if (current?.CheckoutState != expectedState)
                return (prompt, null);

            var details = updateDetails(current);
            prompt.Destination = destination;
            prompt.Details = JToken.FromObject(details, handler.Serializer);
            invoice.SetPaymentPrompt(handler.PaymentMethodId, prompt);
            row.SetBlob(invoice);
            if (destination is not null)
                InvoiceRepository.AddToTextSearch(db, row, destination);

            try
            {
                await db.SaveChangesAsync();
                return (prompt, details);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Re-read the invoice after another writer changed its row version before making the transition.
            }
        }
    }
}
