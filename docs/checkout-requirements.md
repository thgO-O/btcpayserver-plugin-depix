# Checkout Requirements

Eulen requires every Pix deposit QR code to identify the payer. The plugin satisfies this by sending the payer CPF/CNPJ to `/deposit` as `endUserTaxNumber`.

## Required Field

Use the exact field name:

```text
endUserTaxNumber
```

The value must be a JSON string:

```json
{
  "endUserTaxNumber": "01234567890"
}
```

Use a JSON string to preserve leading zeros and letters in alphanumeric CNPJs.

The plugin removes formatting from values such as `012.345.678-90` and `12.345.678/0001-95` before sending them to Eulen. The Pix checkout checks the CPF/CNPJ format locally and leaves payer identification validation to Eulen.

The plugin does not require `endUserFullName` and does not send EUID.

## Invoices And API

For API-created or manually created invoices, include `endUserTaxNumber` in invoice metadata as a string:

```json
{
  "metadata": {
    "endUserTaxNumber": "01234567890"
  }
}
```

Pix will be unavailable for the invoice if the value is missing, blank, or sent as a JSON number.

## Point Of Sale

Use the same regular POS for Pix, Bitcoin and Lightning. When checkout opens on **Pix**, either by default or because the customer selects it, it asks for CPF/CNPJ and generates the QR after submission. Bitcoin and Lightning use their usual checkout screens. If the POS form already provides a CPF/CNPJ, the customer can open Pix without entering it again. Leaving an optional CPF/CNPJ field blank keeps the Pix checkout prompt available.

To ask only on Pix, edit your regular POS and clear **DePix payer identification** from its checkout form setting. If the POS uses a custom form for other information, keep it and remove its `endUserTaxNumber` field. The POS displays any attached form before the customer chooses a payment method.

The separate **DePix P2P** POS uses its own form to collect the buyer's DePix address and payer identification. [P2P Mode](p2p.md)

### Retry Limits

The Pix checkout accepts up to three definitive Eulen refusals per invoice, which gives the buyer two opportunities to correct the identification. After the third refusal, use another payment method or create a new invoice. Temporary provider responses with a retry interval keep the invoice eligible after that interval.

When a buyer submits CPF/CNPJ in checkout, the plugin checks that the invoice is still payable and the amount is unchanged before sending each deposit request. If Eulen rejects the access token, the checkout renews it and retries once within the same attempt, subject to the same check.

For Pix generated after payer identification in checkout, the plugin keeps confirmed payment instructions in a protected recovery record under the BTCPay data directory until the invoice update succeeds. If saving the QR fails, the background service retries that update, including after a restart, using the original confirmed deposit. The recovery record contains the payment instructions and omits the payer document and API credentials.

If an existing Pix QR code has a different amount from the remaining balance, checkout hides that code and directs the buyer to another payment method or to the store. The original deposit stays recorded for reconciliation.

Route public checkout traffic through a trusted reverse proxy that determines the client IP and forwards it to BTCPay. Restrict access to the BTCPay listener to that proxy so the additional per-IP limit uses a trusted address. [BTCPay deployment guide](https://docs.btcpayserver.org/Deployment/ManualDeployment/)

## Transactions And Balance

After a compliant Pix payment is created, customers see Pix as a payment method on the invoice.

* Go to **Wallets -> Pix** to track Pix deposits, status, ID, amount, and time.
* Go to **Wallets -> DePix** to track received DePix after successful Pix transactions.

![Pix Invoice](img/pix-invoice.png)
