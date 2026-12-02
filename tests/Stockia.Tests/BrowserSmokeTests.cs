using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Xunit;

namespace Stockia.Tests;

/// <summary>Runs only when STOCKIA_BROWSER_TESTS is set: the browsers must be installed first
/// (playwright.ps1 install chromium firefox msedge). The browser-smoke workflow on GitHub does both.</summary>
public sealed class BrowserTheoryAttribute : TheoryAttribute
{
    public BrowserTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STOCKIA_BROWSER_TESTS")))
            Skip = "STOCKIA_BROWSER_TESTS is not set (browser smoke test, SR-41).";
    }
}

/// <summary>The app on a real Kestrel server over HTTPS (a self-signed certificate made for the test), so a real
/// browser can open it. The sign-in cookie is HTTPS-only (SR-34), so plain http would not do. The browser host has its
/// own in-memory database, seeded like the real app (admin / Demo Company).</summary>
public class BrowserAppFactory : WebApplicationFactory<Program>
{
    private IHost? _kestrel;

    /// <summary>The https address the browsers open, such as https://127.0.0.1:51234.</summary>
    public string ServerAddress { get; private set; } = "";

    /// <summary>The services of the host the browsers talk to (to seed data).</summary>
    public IServiceProvider BrowserServices => _kestrel?.Services ?? throw new InvalidOperationException("Start the server first.");

    public void EnsureStarted() => _ = Services;   // builds both hosts once

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            var old = services.Single(d => d.ServiceType == typeof(DbContextOptions<StockiaDbContext>));
            services.Remove(old);
            var name = "browser-" + Guid.NewGuid().ToString("N");   // one database per host
            services.AddDbContext<StockiaDbContext>(o => o.UseInMemoryDatabase(name));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // The TestServer host first (WebApplicationFactory needs it), then the same app on Kestrel for the browsers.
        var testHost = builder.Build();
        var certificate = SelfSignedCertificate();
        builder.ConfigureWebHost(web => web.UseKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate))));
        _kestrel = builder.Build();
        _kestrel.Start();
        ServerAddress = _kestrel.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        testHost.Start();
        return testHost;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _kestrel?.StopAsync().GetAwaiter().GetResult();
            _kestrel?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        // exported and imported again so Kestrel can use the private key on Windows too
        return new X509Certificate2(certificate.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }
}

/// <summary>Item 24, SR-41 (d3), task 24.1: the system runs in the latest Chrome (Chromium), Edge and Firefox on a
/// 1366 × 768 screen. Each browser signs in, opens the main pages and saves a journal entry, with no page error, no
/// script error and no horizontal scroll. There are no unit tests: this requirement is measured, not coded.</summary>
public class BrowserSmokeTests : IClassFixture<BrowserAppFactory>
{
    private const int Width = 1366, Height = 768;

    /// <summary>The main pages of the menu, as the seeded administrator sees them.</summary>
    private static readonly string[] MainPages =
    {
        "/", "/Accounts", "/Journal/New", "/Ledger", "/ExchangeRates", "/Items", "/Warehouses", "/Suppliers",
        "/PurchaseInvoices", "/PurchaseInvoices/New", "/Customers", "/SalesInvoices", "/SalesInvoices/New",
        "/Receipts", "/Receipts/New", "/Reports", "/Audit", "/Company", "/User"
    };

    private readonly BrowserAppFactory _factory;
    public BrowserSmokeTests(BrowserAppFactory factory) => _factory = factory;

    private (int Cash, int Sales) EnsureAccounts()
    {
        using var scope = _factory.BrowserServices.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var companyId = db.AppUsers.Single(u => u.Username == DbSeeder.SeedUsername).CompanyId;
        foreach (var (code, name, type) in new[] { ("531", "Cash", "Asset"), ("701", "Sales", "Revenue") })
            if (!db.Accounts.Any(a => a.CompanyId == companyId && a.Code == code))
                db.Accounts.Add(new Account { CompanyId = companyId, Code = code, Name = name, Type = type });
        db.SaveChanges();
        return (db.Accounts.Single(a => a.CompanyId == companyId && a.Code == "531").Id,
                db.Accounts.Single(a => a.CompanyId == companyId && a.Code == "701").Id);
    }

    private static Task<IBrowser> LaunchAsync(IPlaywright playwright, string browser) => browser switch
    {
        "chromium" => playwright.Chromium.LaunchAsync(new() { Headless = true }),
        "firefox" => playwright.Firefox.LaunchAsync(new() { Headless = true }),
        "msedge" => playwright.Chromium.LaunchAsync(new() { Headless = true, Channel = "msedge" }),
        _ => throw new ArgumentOutOfRangeException(nameof(browser))
    };

    [BrowserTheory]
    [InlineData("chromium")]
    [InlineData("firefox")]
    [InlineData("msedge")]
    public async Task Signs_in_opens_the_main_pages_and_saves_an_entry_at_1366x768_with_no_error_and_no_horizontal_scroll(string browserName)
    {
        _factory.EnsureStarted();
        var (cash, sales) = EnsureAccounts();
        var baseUrl = _factory.ServerAddress;

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright, browserName);
        await using var context = await browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = Width, Height = Height },
            IgnoreHTTPSErrors = true          // the test certificate is self-signed
        });
        var page = await context.NewPageAsync();

        var problems = new List<string>();
        page.Console += (_, message) =>
        {
            if (message.Type == "error" && !message.Text.Contains("favicon", StringComparison.OrdinalIgnoreCase))
                problems.Add($"console error on {page.Url}: {message.Text}");
        };
        page.PageError += (_, error) => problems.Add($"script error on {page.Url}: {error}");

        // sign in
        await page.GotoAsync(baseUrl + "/Account/Login");
        await page.FillAsync("#Username", DbSeeder.SeedUsername);
        await page.FillAsync("#Password", DbSeeder.SeedPassword);
        await Task.WhenAll(page.WaitForURLAsync(url => !url.Contains("/Account/Login")), page.ClickAsync("button[type=submit]"));
        Assert.Contains("Welcome", await page.InnerTextAsync("body"));

        // every main page opens, without an error and without a horizontal scroll bar
        foreach (var path in MainPages)
        {
            var response = await page.GotoAsync(baseUrl + path);
            Assert.True(response is not null && response.Status < 400, $"{browserName}: {path} answered {response?.Status}");
            Assert.DoesNotContain("/Account/Login", page.Url);
            await AssertNoHorizontalScrollAsync(page, browserName, path);
        }

        // save a journal entry
        var reference = $"SMOKE-{browserName}-{Guid.NewGuid().ToString("N")[..6]}";
        await page.GotoAsync(baseUrl + "/Journal/New");
        await page.FillAsync("#Date", "2026-12-02");
        await page.FillAsync("#Reference", reference);
        await page.FillAsync("#Description", "Browser smoke test (SR-41)");
        await page.SelectOptionAsync("select[name='Lines[0].AccountId']", cash.ToString());
        await page.FillAsync("input[name='Lines[0].Debit']", "125.50");
        await page.SelectOptionAsync("select[name='Lines[1].AccountId']", sales.ToString());
        await page.FillAsync("input[name='Lines[1].Credit']", "125.50");
        await Task.WhenAll(page.WaitForURLAsync(url => url.Contains("/Journal/Details/")), page.ClickAsync("text=Save entry"));
        var details = await page.InnerTextAsync("body");
        Assert.Contains(reference, details);
        Assert.Contains("125.50", details);
        await AssertNoHorizontalScrollAsync(page, browserName, "/Journal/Details");

        Assert.True(problems.Count == 0, $"{browserName}: " + string.Join(" | ", problems));
    }

    private static async Task AssertNoHorizontalScrollAsync(IPage page, string browser, string path)
    {
        var widths = await page.EvaluateAsync<int[]>(
            "() => [document.documentElement.scrollWidth, document.documentElement.clientWidth]");
        var (scrollWidth, clientWidth) = (widths[0], widths[1]);
        Assert.True(scrollWidth <= clientWidth,
            $"{browser}: {path} scrolls horizontally at {Width}x{Height} (content {scrollWidth}px, window {clientWidth}px)");
    }
}
