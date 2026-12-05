using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
public class PixCheckoutTests : PlaywrightBaseTest
{
    private static readonly PaymentMethodId PixPmid = new("PIX");
    private const string CopyPaste = "00020126580014br.gov.bcb.pix0136depix-checkout-fixture-copy-paste";

    public PixCheckoutTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CheckoutRendersLocalPixQrWhenProviderImageIsMissingOrUnavailable(bool hasBrokenImage)
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(isEnabled: true);
        var imageUrl = hasBrokenImage ? Tester.Link("/checkout-fixtures/unavailable-pix-qr.png") : null;
        var invoiceId = await CreatePixInvoiceAsync(imageUrl);
        var checkoutUrl = Tester.Link($"/i/{invoiceId}/PIX");

        await using var buyer = await Tester.Browser.NewContextAsync();
        var checkout = await buyer.NewPageAsync();
        if (imageUrl is not null)
        {
            await checkout.RouteAsync(imageUrl, route => route.FulfillAsync(new() { Status = 404 }));
            var imageResponse = await checkout.RunAndWaitForResponseAsync(
                () => checkout.GotoAsync(checkoutUrl), response => response.Url == imageUrl);
            Assert.Equal(404, imageResponse.Status);
        }
        else
        {
            await checkout.GotoAsync(checkoutUrl);
        }

        var qr = checkout.Locator("#payment .qr-container svg");
        await Assertions.Expect(qr).ToBeVisibleAsync();
        await Assertions.Expect(checkout.Locator("#payment .payment-box button[data-clipboard]"))
            .ToHaveAttributeAsync("data-clipboard", CopyPaste);
        await Assertions.Expect(checkout.Locator("#AmountDue")).ToHaveTextAsync("12.34 BRL");
        var reference = await RenderReferenceQrAsync(qr);
        await Assertions.Expect(qr.Locator("path[stroke]")).ToHaveAttributeAsync("d", reference.Path);
        await Assertions.Expect(qr).ToHaveAttributeAsync("viewBox", reference.ViewBox);
    }

    private static Task<QrReference> RenderReferenceQrAsync(ILocator qr) =>
        qr.EvaluateAsync<QrReference>(
            """
            (svg, payload) => {
                const path = svg.querySelector("path[stroke]").getAttribute("d");
                // The first dark module of the top-left finder starts at the inner edge of the margin.
                const margin = Number(/^M(\d+(?:\.\d+)?) /.exec(path)?.[1]);
                if (!(margin >= 4)) {
                    throw new Error("Expected a Pix QR quiet zone of at least four modules.");
                }
                const reference = new Vue({
                    render: h => h(VueQrcode, {
                        props: { value: payload, tag: "div", options: { margin, type: "svg" } }
                    })
                }).$mount();
                try {
                    const referenceSvg = reference.$el.querySelector("svg");
                    return {
                        Path: referenceSvg.querySelector("path[stroke]").getAttribute("d"),
                        ViewBox: referenceSvg.getAttribute("viewBox")
                    };
                } finally {
                    reference.$destroy();
                }
            }
            """, CopyPaste);

    private sealed class QrReference
    {
        public string Path { get; set; } = string.Empty;
        public string ViewBox { get; set; } = string.Empty;
    }

    private async Task<string> CreatePixInvoiceAsync(string? imageUrl)
    {
        var storeId = Tester.StoreId!;
        var store = await Server.PayTester.GetService<StoreRepository>().FindStore(storeId)
                    ?? throw new InvalidOperationException("Store not found.");
        var handlers = Server.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var repository = Server.PayTester.InvoiceRepository;
        var invoice = repository.CreateNewInvoice(storeId);
        invoice.Currency = "BRL";
        invoice.Price = 12.34m;
        invoice.ExpirationTime = invoice.InvoiceTime.AddMinutes(15);
        invoice.MonitoringExpiration = invoice.ExpirationTime.AddMinutes(60);
        invoice.AddRate(new CurrencyPair("BRL", "BRL"), 1m);
        invoice.SetPaymentPrompt(PixPmid, new PaymentPrompt
        {
            Currency = "BRL",
            Divisibility = 2,
            Destination = CopyPaste,
            Details = JToken.FromObject(new DePixPaymentMethodDetails
            {
                QrId = "fixture-checkout-qr",
                QrImageUrl = imageUrl,
                CopyPaste = CopyPaste,
                Status = "pending",
                ValueInCents = 1234
            }, handlers[PixPmid].Serializer)
        });
        await repository.CreateInvoiceAsync(new InvoiceCreationContext(
            store, store.GetStoreBlob(), invoice, new InvoiceLogs(), handlers,
            invoicePaymentMethodFilter: null, invoiceRepository: repository));

        return invoice.Id;
    }
}
