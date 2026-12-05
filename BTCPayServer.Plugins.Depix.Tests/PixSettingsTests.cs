using System.Net;
using System.Net.Http.Json;
using BTCPayServer.Abstractions.Form;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Forms;
using BTCPayServer.Plugins.Depix.Services;
using BTCPayServer.Plugins.PointOfSale;
using BTCPayServer.Plugins.Wallets;
using BTCPayServer.Services;
using BTCPayServer.Services.Apps;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Depix.Tests;

[Collection(SharedPluginTestCollection.CollectionName)]
public class PixSettingsTests : PlaywrightBaseTest
{
    public PixSettingsTests(SharedPluginTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task PixWalletNavigationRespectsStoreSettingsPermission()
    {
        await InitializeAdminAsync();
        await using var ownerPage = await Tester.SwitchPage();
        await Tester.GoToRegister();
        var ownerEmail = await Tester.RegisterNewUser();
        var (_, storeId) = await Tester.CreateNewStore();

        using var services = Server.PayTester.ServiceProvider.CreateScope();
        var userManager = services.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var storeRepository = services.ServiceProvider.GetRequiredService<StoreRepository>();
        var permissions = services.ServiceProvider.GetRequiredService<PermissionService>();
        var owner = await userManager.FindByEmailAsync(ownerEmail);
        Assert.NotNull(owner);
        Assert.False(await userManager.IsInRoleAsync(owner, Roles.ServerAdmin));
        var ownerStore = await storeRepository.FindStore(storeId, owner.Id);
        Assert.NotNull(ownerStore);
        Assert.True(ownerStore.HasPolicy(owner.Id, Policies.CanModifyStoreSettings, permissions));

        await Tester.AddDerivationScheme();
        var walletPath = $"/wallets/{new WalletId(storeId, "BTC")}";
        await Tester.GoToUrl(walletPath);
        await Assertions.Expect(Page.Locator("#WalletTransactions")).ToBeVisibleAsync();

        var walletsNav = Page.Locator("#Nav-Wallets");
        var pixLink = walletsNav.Locator("a").Filter(new() { Has = Page.GetByText("Pix", new() { Exact = true }) });
        var transactionsPath = $"/stores/{storeId}/pix/transactions";
        await Assertions.Expect(pixLink).ToHaveAttributeAsync("href", transactionsPath);
        await pixLink.ClickAsync();
        Assert.Contains(transactionsPath, Page.Url);

        await walletsNav.GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true }).ClickAsync();

        await Page.GetByRole(AriaRole.Heading, new() { Name = "Pix Settings" }).WaitForAsync();
        await Page.Locator("#ClientId").WaitForAsync();
        Assert.Equal("password", await Page.Locator("#ClientSecret").GetAttributeAsync("type"));
        await Page.GetByText("DePix is not configured.", new() { Exact = false }).WaitForAsync();

        Assert.Contains($"/stores/{storeId}/pix/settings", Page.Url);

        await using var viewerPage = await Tester.SwitchPage();
        await Tester.GoToRegister();
        var viewerEmail = await Tester.RegisterNewUser();
        var viewer = await userManager.FindByEmailAsync(viewerEmail);
        Assert.NotNull(viewer);
        Assert.False(await userManager.IsInRoleAsync(viewer, Roles.ServerAdmin));
        var viewerRole = new StoreRoleId(storeId, "Wallet viewer");
        await storeRepository.AddOrUpdateStoreRole(viewerRole, [WalletPolicies.CanViewWallet]);
        await storeRepository.AddOrUpdateStoreUser(storeId, viewer.Id, viewerRole);
        var viewerStore = await storeRepository.FindStore(storeId, viewer.Id);
        Assert.NotNull(viewerStore);
        Assert.True(viewerStore.HasPolicy(viewer.Id, WalletPolicies.CanViewWallet, permissions));
        Assert.False(viewerStore.HasPolicy(viewer.Id, Policies.CanModifyStoreSettings, permissions));

        await Tester.GoToUrl(walletPath);
        await Assertions.Expect(Page.Locator("#WalletTransactions")).ToBeVisibleAsync();
        var viewerWalletsNav = Page.Locator("#Nav-Wallets");
        await Assertions.Expect(viewerWalletsNav).ToBeVisibleAsync();
        await Assertions.Expect(viewerWalletsNav.GetByText("Pix", new() { Exact = true })).ToHaveCountAsync(0);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanSaveAndPersistPixStoreSettings()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();
        await GoToPixSettingsAsync();
        var previous = await GetStorePixConfigAsync();
        Assert.NotNull(previous);
        Assert.Equal(previous.ClientId, await Page.Locator("#ClientId").InputValueAsync());
        Assert.Empty(await Page.Locator("#ClientSecret").InputValueAsync());

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByText("Payment options").ClickAsync();
        await Page.Locator("#PassFeeToCustomer").SetCheckedAsync(true);
        await Page.Locator("#UseWhitelist").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "DePix payer identification form was created");

        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());
        await Page.GetByText("Payment options").ClickAsync();
        Assert.True(await Page.Locator("#PassFeeToCustomer").IsCheckedAsync());
        Assert.True(await Page.Locator("#UseWhitelist").IsCheckedAsync());
        var saved = await GetStorePixConfigAsync();
        Assert.NotNull(saved);
        Assert.Equal(previous.EncryptedClientSecret, saved.EncryptedClientSecret);
        Assert.Equal(previous.WebhookSecretHashHex, saved.WebhookSecretHashHex);
        await AssertPixIdentificationFormReady();
        await AssertNoPointOfSaleAppsCreated();
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanSaveP2PModeAndCreateIndependentP2PPointOfSale()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(
            depixSplitAddress: "saved-normal-split-address",
            splitFee: "2%");
        var appService = Server.PayTester.GetService<AppService>();
        var normalPos = new AppData
        {
            StoreDataId = Tester.StoreId!,
            Name = "Normal POS",
            AppType = PointOfSaleAppType.AppType
        };
        normalPos.SetSettings(new PointOfSaleSettings
        {
            Title = "Normal POS",
            Currency = "BRL"
        });
        await appService.UpdateOrCreateApp(normalPos);

        await GoToPixSettingsAsync();

        await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
        await Page.Locator("#P2PMode").SetCheckedAsync(true);
        await Page.Locator("#P2PCommissionPercent").FillAsync("5");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "DePix P2P POS app was created");

        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig);
        Assert.True(storeConfig!.P2PMode);
        Assert.Equal("5%", storeConfig.P2PCommissionPercent);
        Assert.Equal("2%", storeConfig.SplitFee);
        Assert.Equal("saved-normal-split-address", storeConfig.DepixSplitAddress);

        Assert.Equal(0, await Page.GetByRole(AriaRole.Heading, new() { Name = "Pix", Exact = true }).CountAsync());
        Assert.Equal(0, await Page.GetByRole(AriaRole.Heading, new() { Name = "Normal Pix" }).CountAsync());
        await Page.GetByText("Split", new() { Exact = true }).WaitForAsync();
        await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
        await Page.GetByText("P2P commission (%)").WaitForAsync();
        await Page.GetByText("Split", new() { Exact = true }).ClickAsync();
        await Page.GetByText("DePix address that receives the split portion", new() { Exact = false }).WaitForAsync();
        await Page.GetByText("Percentage of each regular Pix payment", new() { Exact = false }).WaitForAsync();
        Assert.Null(await Page.Locator("#DepixSplitAddress").GetAttributeAsync("readonly"));

        var apps = (await appService.GetApps(PointOfSaleAppType.AppType))
            .Where(app => app.StoreDataId == Tester.StoreId)
            .ToList();
        var persistedNormalPos = Assert.Single(apps, app => app.Name == "Normal POS");
        Assert.True(string.IsNullOrEmpty(persistedNormalPos.GetSettings<PointOfSaleSettings>().FormId));

        var p2PPos = Assert.Single(apps, app => app.Name == "DePix P2P");
        var p2PPosSettings = p2PPos.GetSettings<PointOfSaleSettings>();
        Assert.Equal("BRL", p2PPosSettings.Currency);
        Assert.Equal(PosViewType.Light, p2PPosSettings.DefaultView);
        Assert.True(p2PPosSettings.ShowCustomAmount);
        Assert.False(p2PPosSettings.ShowItems);
        Assert.False(string.IsNullOrEmpty(p2PPosSettings.FormId));

        var formDataService = Server.PayTester.GetService<FormDataService>();
        var formData = await formDataService.GetForm(Tester.StoreId!, p2PPosSettings.FormId);
        Assert.NotNull(formData);
        var form = Form.Parse(formData!.Config);
        AssertRequiredP2PFields(form);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanDisableP2PWithoutNormalSplit()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync(
            p2PMode: true,
            p2PCommissionPercent: "5.0%");
        await GoToPixSettingsAsync();

        await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
        await Page.Locator("#P2PMode").SetCheckedAsync(false);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");

        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig);
        Assert.False(storeConfig!.P2PMode);
        Assert.Equal("5%", storeConfig.P2PCommissionPercent);
        Assert.Null(storeConfig.SplitFee);
        Assert.Null(storeConfig.DepixSplitAddress);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task DoesNotCreatePixIdentificationFormWhenCompatibleFormExists()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();

        var formDataService = Server.PayTester.GetService<FormDataService>();
        var compatibleForm = new Form();
        compatibleForm.Fields.Add(Field.Create(
            "Customer note",
            "customerNote",
            null,
            false,
            "Optional note."));
        compatibleForm.Fields.Add(Field.Create(
            "CPF/CNPJ",
            "endUserTaxNumber",
            null,
            true,
            "CPF/CNPJ of the Pix payer."));
        var compatibleFormData = new FormData
        {
            StoreId = Tester.StoreId!,
            Name = "Existing checkout",
            Config = compatibleForm.ToString()
        };
        await formDataService.AddOrUpdateForm(compatibleFormData);

        await GoToPixSettingsAsync();

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");

        var forms = await formDataService.GetForms(Tester.StoreId!);
        Assert.DoesNotContain(forms, form => form.Name == "DePix payer identification");
        var existingForm = Assert.Single(forms, form => form.Name == "Existing checkout");
        AssertRequiredPayerTaxNumberField(Form.Parse(existingForm.Config));
        await AssertNoPointOfSaleAppsCreated();
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task RequiresP2PCommissionWhenP2PEnabled()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();
        await GoToPixSettingsAsync();

        await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
        await Page.Locator("#P2PMode").SetCheckedAsync(true);
        await Page.Locator("#P2PCommissionPercent").FillAsync("");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(StatusMessageModel.StatusSeverity.Error, "P2P commission is required in P2P mode");

        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig);
        Assert.False(storeConfig!.P2PMode);
        Assert.Null(storeConfig.P2PCommissionPercent);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task RejectsInvalidP2PCommissionValues()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();
        await GoToPixSettingsAsync();

        foreach (var invalidCommission in new[] { "0", "100", "5.123", "five" })
        {
            await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
            await Page.Locator("#P2PMode").SetCheckedAsync(true);
            await Page.Locator("#P2PCommissionPercent").FillAsync(invalidCommission);
            await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

            await Tester.FindAlertMessage(
                StatusMessageModel.StatusSeverity.Error,
                "P2P commission must be greater than 0 and less than 100, with up to 2 decimal places.");

            var storeConfig = await GetStorePixConfigAsync();
            Assert.NotNull(storeConfig);
            Assert.False(storeConfig!.P2PMode);
            Assert.Null(storeConfig.P2PCommissionPercent);
        }
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task RepairsExistingP2PFormAndUpdatesExistingP2PPointOfSale()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();

        var formDataService = Server.PayTester.GetService<FormDataService>();
        var customForm = new Form();
        customForm.Fields.Add(Field.Create(
            "Customer note",
            "customerNote",
            null,
            false,
            "Optional note."));
        var brokenForm = new FormData
        {
            StoreId = Tester.StoreId!,
            Name = "DePix P2P checkout",
            Config = customForm.ToString()
        };
        await formDataService.AddOrUpdateForm(brokenForm);

        var appService = Server.PayTester.GetService<AppService>();
        var p2PPos = new AppData
        {
            StoreDataId = Tester.StoreId!,
            Name = "DePix P2P",
            AppType = PointOfSaleAppType.AppType
        };
        p2PPos.SetSettings(new PointOfSaleSettings
        {
            Title = "DePix P2P",
            Currency = "BRL",
            FormId = "stale-form-id"
        });
        await appService.UpdateOrCreateApp(p2PPos);

        await GoToPixSettingsAsync();

        await Page.GetByText("P2P mode", new() { Exact = true }).ClickAsync();
        await Page.Locator("#P2PMode").SetCheckedAsync(true);
        await Page.Locator("#P2PCommissionPercent").FillAsync("5");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "DePix P2P POS app was updated");

        var forms = await formDataService.GetForms(Tester.StoreId!);
        var repairedForm = Assert.Single(forms, form => form.Name == "DePix P2P checkout");
        var parsedForm = Form.Parse(repairedForm.Config);
        AssertRequiredP2PFields(parsedForm);
        Assert.NotNull(parsedForm.GetFieldByFullName("customerNote"));

        var apps = (await appService.GetApps(PointOfSaleAppType.AppType))
            .Where(app => app.StoreDataId == Tester.StoreId && app.Name == "DePix P2P")
            .ToList();
        var updatedP2PPos = Assert.Single(apps);
        Assert.Equal(repairedForm.Id, updatedP2PPos.GetSettings<PointOfSaleSettings>().FormId);
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task RepairsExistingPixIdentificationForm()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidStorePixConfigAsync();

        var formDataService = Server.PayTester.GetService<FormDataService>();
        var customForm = new Form();
        customForm.Fields.Add(Field.Create(
            "Customer note",
            "customerNote",
            null,
            false,
            "Optional note."));
        var brokenForm = new FormData
        {
            StoreId = Tester.StoreId!,
            Name = "DePix payer identification",
            Config = customForm.ToString()
        };
        await formDataService.AddOrUpdateForm(brokenForm);

        await GoToPixSettingsAsync();

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "DePix payer identification form was updated");

        var forms = await formDataService.GetForms(Tester.StoreId!);
        var repairedForm = Assert.Single(forms, form => form.Name == "DePix payer identification");
        var parsedForm = Form.Parse(repairedForm.Config);
        AssertRequiredPayerTaxNumberField(parsedForm);
        Assert.NotNull(parsedForm.GetFieldByFullName("customerNote"));
        await AssertNoPointOfSaleAppsCreated();
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task CanEnablePixUsingServerLevelConfiguration()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidServerPixConfigAsync();
        await GoToPixSettingsAsync();

        await Page.GetByText("Server-level DePix configuration", new() { Exact = false }).WaitForAsync();
        Assert.Equal(0, await Page.Locator("#PassFeeToCustomer").CountAsync());
        Assert.Equal(0, await Page.Locator("#UseWhitelist").CountAsync());

        await Page.Locator("#IsEnabled").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");
        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());

        var storeConfig = await GetStorePixConfigAsync();
        Assert.NotNull(storeConfig);
        Assert.True(storeConfig!.IsEnabled);
        Assert.Null(storeConfig.ClientId);
        Assert.Null(storeConfig.EncryptedClientSecret);
        Assert.Null(storeConfig.EncryptedApiKey);
        Assert.Null(storeConfig.WebhookSecretHashHex);
        await AssertPixIdentificationFormReady();
        await AssertNoPointOfSaleAppsCreated();
    }

    [Fact(Timeout = TestUtils.TestTimeout)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task DisabledLegacyStoreRejectsWebhookRegenerationWithoutStoreCredentials()
    {
        await InitializeStoreOwnerAsync();
        await SeedValidServerPixConfigAsync();
        await SeedValidStorePixConfigAsync(useLegacyToken: true);
        var previous = await GetStorePixConfigAsync();
        Assert.NotNull(previous);
        Assert.NotNull(previous.WebhookSecretHashHex);
        Assert.False(previous.IsEnabled);
        await GoToPixSettingsAsync();

        await Page.GetByText("Webhook", new() { Exact = true }).ClickAsync();
        await Page.Locator("#RegenerateWebhookSecret").SetCheckedAsync(true);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(StatusMessageModel.StatusSeverity.Error,
            "Enter Eulen client credentials for this store before regenerating its webhook secret.");
        Assert.Equal(previous, await GetStorePixConfigAsync());
        Assert.Equal(0, await Page.Locator("#OneShotSecret").CountAsync());
        Assert.Contains("stored securely", await Page.Locator("#WebhookSecretDisplay").InputValueAsync());

        Assert.False(await Page.Locator("#RegenerateWebhookSecret").IsCheckedAsync());
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");
        Assert.Equal(previous, await GetStorePixConfigAsync());
    }

    [Theory(Timeout = TestUtils.TestTimeout)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "PlaywrightUITest")]
    public async Task ExistingStoreWithLegacyTokenCanMigrateWithoutUsingServerCredentials(bool regenerateWebhookSecret)
    {
        const string newClientId = "replacement-client-id";
        const string newClientSecret = "replacement-client-secret";
        var eulen = new StoreMigrationLoginStub();
        var options = Server.PayTester.GetService<IOptionsMonitor<HttpClientFactoryOptions>>();
        options.Get(EulenClient.HttpClientName).HttpMessageHandlerBuilderActions.Add(builder =>
        {
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = eulen;
        });

        await InitializeStoreOwnerAsync();
        await SeedValidServerPixConfigAsync();
        await SeedValidStorePixConfigAsync(isEnabled: true, useLegacyToken: true);
        var previous = await GetStorePixConfigAsync();
        Assert.NotNull(previous);
        Assert.NotNull(previous.EncryptedApiKey);
        Assert.NotNull(previous.WebhookSecretHashHex);
        await GoToPixSettingsAsync();

        await Page.GetByText("Eulen retired the legacy API token.", new() { Exact = false }).WaitForAsync();
        Assert.Equal(0, await Page.GetByText("Server-level DePix configuration is available for this store.").CountAsync());
        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());
        Assert.Empty(await Page.Locator("#ClientSecret").InputValueAsync());

        await Page.Locator("#ClientId").FillAsync(newClientId);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(StatusMessageModel.StatusSeverity.Error, "Enter both the Eulen client ID and client secret");
        Assert.Equal(previous, await GetStorePixConfigAsync());
        Assert.Empty(eulen.Logins);

        await Page.Locator("#ClientId").FillAsync(newClientId);
        await Page.Locator("#ClientSecret").FillAsync(newClientSecret);
        if (regenerateWebhookSecret)
        {
            await Page.GetByText("Webhook", new() { Exact = true }).ClickAsync();
            await Page.Locator("#RegenerateWebhookSecret").SetCheckedAsync(true);
        }
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Tester.FindAlertMessage(partialText: "Pix configuration applied");
        var login = Assert.Single(eulen.Logins);
        Assert.Equal(newClientId, login.Value<string>("client_id"));
        Assert.Equal(newClientSecret, login.Value<string>("client_secret"));

        var migrated = await GetStorePixConfigAsync();
        Assert.NotNull(migrated);
        Assert.Equal(newClientId, migrated.ClientId);
        Assert.NotNull(migrated.EncryptedClientSecret);
        Assert.Equal(newClientSecret, UnprotectSecret(migrated.EncryptedClientSecret));
        Assert.Null(migrated.EncryptedApiKey);
        if (regenerateWebhookSecret)
        {
            var secret = await Page.Locator("#OneShotSecret").InputValueAsync();
            Assert.Matches("^[0-9a-f]{64}$", secret);
            Assert.NotEqual(previous.WebhookSecretHashHex, migrated.WebhookSecretHashHex);
            Assert.Equal(BTCPayServer.Plugins.Depix.Services.Utils.ComputeSecretHash(secret), migrated.WebhookSecretHashHex);
        }
        else
        {
            Assert.Equal(previous.WebhookSecretHashHex, migrated.WebhookSecretHashHex);
        }
        Assert.True(migrated.IsEnabled);
        Assert.True(await Page.Locator("#IsEnabled").IsCheckedAsync());
        Assert.Empty(await Page.Locator("#ClientSecret").InputValueAsync());
    }

    private sealed class StoreMigrationLoginStub : HttpMessageHandler
    {
        public List<JObject> Logins { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/auth/login", request.RequestUri!.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            Logins.Add(JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    access_token = "fixture-store-access",
                    refresh_token = "fixture-store-refresh",
                    expires_in = 120,
                    refresh_expires_in = 3600,
                    scope = new[] { "deposit" }
                })
            };
        }
    }

    private async Task AssertPixIdentificationFormReady()
    {
        var formDataService = Server.PayTester.GetService<FormDataService>();
        var forms = await formDataService.GetForms(Tester.StoreId!);
        var formData = Assert.Single(forms, form => form.Name == "DePix payer identification");
        var form = Form.Parse(formData.Config);
        AssertRequiredPayerTaxNumberField(form);
    }

    private async Task AssertNoPointOfSaleAppsCreated()
    {
        var appService = Server.PayTester.GetService<AppService>();
        var apps = (await appService.GetApps(PointOfSaleAppType.AppType))
            .Where(app => app.StoreDataId == Tester.StoreId)
            .ToList();
        Assert.Empty(apps);
    }

    private static void AssertRequiredP2PFields(Form form)
    {
        var depixAddressField = form.GetFieldByFullName("depixAddress");
        Assert.NotNull(depixAddressField);
        Assert.True(depixAddressField!.Required);

        AssertRequiredPayerTaxNumberField(form);
    }

    private static void AssertRequiredPayerTaxNumberField(Form form)
    {
        var taxNumberField = form.GetFieldByFullName("endUserTaxNumber");
        Assert.NotNull(taxNumberField);
        Assert.True(taxNumberField!.Required);
    }
}
