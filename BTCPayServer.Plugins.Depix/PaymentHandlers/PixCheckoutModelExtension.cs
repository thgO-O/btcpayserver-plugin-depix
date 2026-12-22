using System;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Depix.PaymentHandlers;
public class PixCheckoutModelExtension : ICheckoutModelExtension
{
    private const string CheckoutBodyComponentName = "PixCheckout";
    public PaymentMethodId PaymentMethodId => DePixPlugin.PixPmid;
    public string Image => "Resources/img/depix.svg";
    public string Badge => "🇧🇷";
    
    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler is not PixPaymentMethodHandler handler ||
            context.Prompt.Details is not { } promptDetails ||
            handler.ParsePaymentPromptDetails(promptDetails) is not DePixPaymentMethodDetails details)
            return;

        context.Model.CheckoutBodyComponentName = CheckoutBodyComponentName;
        context.Model.Activated = true;
        context.Model.ShowPayInWalletButton = false;
        context.Model.CelebratePayment = true;

        if (details.CheckoutState is { } state)
        {
            context.Model.AdditionalData["pixCheckoutState"] = state.ToString();
            if (state == PixCheckoutState.PayerIdentificationRequired)
            {
                context.Model.AdditionalData["pixPayerIdentificationUrl"] = context.UrlHelper.Action(
                    nameof(PixCheckoutController.SubmitPayerIdentification),
                    "PixCheckout",
                    new { invoiceId = context.InvoiceEntity.Id });
            }
            return;
        }

        if (details.ValueInCents is int amountInCents && amountInCents > 0 &&
            amountInCents != Math.Round(context.Prompt.Calculate().Due * 100m, MidpointRounding.AwayFromZero))
        {
            context.Model.AdditionalData["pixCheckoutState"] = "DepositAmountChanged";
            context.Model.Address = null;
            context.Model.InvoiceBitcoinUrl = null;
            context.Model.InvoiceBitcoinUrlQR = null;
            return;
        }

        context.Model.InvoiceBitcoinUrl = details.CopyPaste;
        context.Model.InvoiceBitcoinUrlQR = details.QrImageUrl;
    }
}
