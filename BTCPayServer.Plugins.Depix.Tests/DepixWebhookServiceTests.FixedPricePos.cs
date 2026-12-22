using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Services.Apps;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Xunit;
using PosViewType = BTCPayServer.Plugins.PointOfSale.PosViewType;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(PosViewType.Static, false)]
    [InlineData(PosViewType.Cart, true)]
    public async Task FixedPricePointOfSaleRequestsPayerIdentificationOnlyOnPix(PosViewType viewType, bool lazyPaymentMethods)
    {
        const decimal unitPrice = 6.17m;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        var settings = store.GetStoreBlob();
        settings.LazyPaymentMethods = lazyPaymentMethods;
        store.SetStoreBlob(settings);
        await ConfigureLiquidWalletAsync(store, wallet);
        var template = AppService.SerializeTemplate(
        [
            new AppItem { Id = "coffee", Title = "Coffee", PriceType = AppItemPriceType.Fixed, Price = unitPrice }
        ]);
        var appId = await CreatePointOfSaleAsync(store.Id, viewType, template);
        var expectedAmount = viewType == PosViewType.Cart ? 2 * unitPrice : unitPrice;

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var page = await browser.NewPageAsync();
        var url = new Uri(_server.PayTester.ServerUri, $"/apps/{appId}/pos/{viewType.ToString().ToLowerInvariant()}");
        await page.GotoAsync(url.AbsoluteUri);
        var taxNumber = page.GetByLabel("CPF/CNPJ do pagador");
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);

        var buy = page.Locator("#card_coffee button");
        await buy.ClickAsync();
        if (viewType == PosViewType.Cart)
        {
            await buy.ClickAsync();
            await Assertions.Expect(page.Locator("#CartItems input[type=number]")).ToHaveValueAsync("2");
            await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
            await page.Locator("#CartSubmit").ClickAsync();
        }

        await Assertions.Expect(page.Locator("#payment [data-qr-value^='bitcoin:'] svg")).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        Assert.Empty(eulen.Deposits);

        await page.GetByRole(AriaRole.Link, new() { Name = "Pix", Exact = true }).ClickAsync();
        await Assertions.Expect(taxNumber).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#AmountDue")).ToHaveTextAsync(FormattableString.Invariant($"{expectedAmount:F2} BRL"));
        Assert.Empty(eulen.Deposits);
        await taxNumber.FillAsync(FixtureTaxNumber);
        var submission = await SubmitPixInBrowserAsync(page);
        Assert.Equal(204, submission.Status);
        await Assertions.Expect(page.Locator("#payment .qr-container svg")).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);

        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal((int)(expectedAmount * 100m), deposit.Body.Value<int>("amountInCents"));
        Assert.Equal(FixtureTaxNumber, deposit.Body.Value<string>("endUserTaxNumber"));
        var invoiceId = new Uri(submission.Url).Segments[^2].TrimEnd('/');
        var invoice = await _server.PayTester.InvoiceRepository.GetInvoice(invoiceId);
        Assert.Equal(expectedAmount, invoice.Price);
    }
}
