using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Abstractions.Form;
using BTCPayServer.Data;
using BTCPayServer.Forms;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

public sealed partial class DepixWebhookServiceTests
{
    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false, "", "11.222.333/0001-81", "11222333000181")]
    [InlineData(true, "   ", "01.ab2.345/01de-01", "01AB234501DE01")]
    public async Task RegularPosCollectsBlankOptionalTaxNumberOnlyOnPixAndReusesPrefilledValue(
        bool lazyPaymentMethods, string blankTaxNumber, string prefilledTaxNumber, string normalizedTaxNumber)
    {
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false, configureBitcoin: true);
        var settings = store.GetStoreBlob();
        settings.LazyPaymentMethods = lazyPaymentMethods;
        store.SetStoreBlob(settings);
        await ConfigureLiquidWalletAsync(store, wallet);

        var formData = new FormData
        {
            StoreId = store.Id,
            Name = "Optional payer document",
            Config = new Form
            {
                Fields = [Field.Create("CPF/CNPJ", "endUserTaxNumber", "", false, null)]
            }.ToString()
        };
        await _server.PayTester.GetService<FormDataService>().AddOrUpdateForm(formData);
        var appId = await CreatePointOfSaleAsync(store.Id, formId: formData.Id);
        var posUrl = new Uri(_server.PayTester.ServerUri, $"/apps/{appId}/pos/light?simple");

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchCheckoutBrowserAsync(playwright);
        var page = await browser.NewPageAsync();
        var taxNumber = page.Locator("#PixPayerTaxNumber");
        var pix = page.GetByRole(AriaRole.Link, new() { Name = "Pix", Exact = true });
        var pixQr = page.Locator("#payment .qr-container svg");
        var pixCopyPaste = page.Locator($"#payment button[data-clipboard='{EulenStub.CopyPaste}']");

        await SubmitOptionalPosTaxNumberAsync(page, posUrl, blankTaxNumber);
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        Assert.Empty(eulen.Deposits);
        await Assertions.Expect(pix).ToBeVisibleAsync();
        await pix.ClickAsync();
        await Assertions.Expect(taxNumber).ToBeVisibleAsync();
        Assert.Empty(eulen.Deposits);
        var expectedCheckoutTaxNumber = FixtureTaxNumber;
        if (lazyPaymentMethods)
        {
            Assert.Contains(await taxNumber.GetAttributeAsync("inputmode"), new string?[] { null, "text" });
            await taxNumber.FocusAsync();
            await page.Keyboard.InsertTextAsync(" 12.abc.345/01de-35 ");
            expectedCheckoutTaxNumber = "12ABC34501DE35";
        }
        else
        {
            await taxNumber.FillAsync(FixtureTaxNumber);
        }
        Assert.Equal(204, (await SubmitPixInBrowserAsync(page)).Status);
        await Assertions.Expect(pixCopyPaste).ToBeVisibleAsync();
        await Assertions.Expect(pixQr).ToBeVisibleAsync();
        var deposit = Assert.Single(eulen.Deposits);
        Assert.Equal(expectedCheckoutTaxNumber, deposit.Body.Value<string>("endUserTaxNumber"));

        await SubmitOptionalPosTaxNumberAsync(page, posUrl, prefilledTaxNumber);
        await pix.ClickAsync();
        await Assertions.Expect(pixCopyPaste).ToBeVisibleAsync();
        await Assertions.Expect(pixQr).ToBeVisibleAsync();
        await Assertions.Expect(taxNumber).ToHaveCountAsync(0);
        Assert.Equal(2, eulen.Deposits.Count);
        Assert.Equal(normalizedTaxNumber, eulen.Deposits[1].Body.Value<string>("endUserTaxNumber"));
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    public async Task PixCheckoutAcceptsAlphanumericCnpjWithNumericCheckDigits()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var wallet = new LiquidWalletStub();
        await StartServerAsync(wallet);
        var eulen = StubEulen();
        var store = await CreatePixStoreAsync(p2pMode: false);
        await ConfigureLiquidWalletAsync(store, wallet);
        var appId = await CreatePointOfSaleAsync(store.Id);
        var invoiceId = await CreatePosInvoiceAsync(appId);

        var client = _server.PayTester.HttpClient;
        var submitUrl = $"/depix/checkout/{invoiceId}/pix";
        using var invalid = await client.PostAsJsonAsync(submitUrl,
            new { endUserTaxNumber = "12.abc.345/01de-3a" }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(eulen.Deposits);

        using var valid = await client.PostAsJsonAsync(submitUrl,
            new { endUserTaxNumber = "12.abc.345/01de-35" }, options: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, valid.StatusCode);
        Assert.Equal("12ABC34501DE35", Assert.Single(eulen.Deposits).Body.Value<string>("endUserTaxNumber"));
    }

    private static async Task SubmitOptionalPosTaxNumberAsync(IPage page, Uri posUrl, string taxNumber)
    {
        await page.GotoAsync(posUrl.AbsoluteUri);
        await page.Locator("input[name=amount]").FillAsync("12.34");
        await page.GetByRole(AriaRole.Button, new() { Name = "Pay", Exact = true }).ClickAsync();
        await page.Locator("#FormView input[name=endUserTaxNumber]").FillAsync(taxNumber);
        await page.Locator("#FormView #page-primary").ClickAsync();
        await Assertions.Expect(page.Locator("#payment [data-qr-value^='bitcoin:'] svg")).ToBeVisibleAsync();
    }
}
