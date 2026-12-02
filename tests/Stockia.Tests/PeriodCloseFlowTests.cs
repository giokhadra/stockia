using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of SR-5 / UC-13 (d3), task 21.2, through the pages: after November is closed, saving an
/// entry dated in November is refused; reopening November with a reason shows in the audit log. Also the
/// acceptance scenario shown to Team ARCS (d4) with March, and d5: login, the user's company and role.</summary>
public class PeriodCloseFlowTests : IClassFixture<StockiaFactory>
{
    private const int Year = 2026;
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;

    public PeriodCloseFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "period");
        EnsurePeriodsAndAccounts();
    }

    private void EnsurePeriodsAndAccounts()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        foreach (var companyId in new[] { _data.CompanyAId, _data.CompanyBId })
            if (!db.FiscalPeriods.Any(p => p.CompanyId == companyId))
            {
                var company = db.Companies.Single(c => c.Id == companyId);
                db.FiscalPeriods.AddRange(FiscalPeriod.MonthsOf(company, Year));
            }
        foreach (var (code, name) in new[] { ("PC-CASH", "Period cash"), ("PC-REV", "Period revenue") })
            if (!db.Accounts.Any(a => a.CompanyId == _data.CompanyAId && a.Code == code))
                db.Accounts.Add(new Account { CompanyId = _data.CompanyAId, Code = code, Name = name, Type = "Asset" });
        db.SaveChanges();
    }

    private T Read<T>(Func<StockiaDbContext, T> query)
    {
        using var scope = _factory.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<StockiaDbContext>());
    }

    private int PeriodId(int month, int? companyId = null) => Read(db => db.FiscalPeriods
        .Single(p => p.CompanyId == (companyId ?? _data.CompanyAId) && p.StartDate == new DateOnly(Year, month, 1)).Id);

    private string Status(int month) => Read(db => db.FiscalPeriods.AsNoTracking()
        .Single(p => p.CompanyId == _data.CompanyAId && p.StartDate == new DateOnly(Year, month, 1)).Status);

    private int AccountId(string code) =>
        Read(db => db.Accounts.Single(a => a.CompanyId == _data.CompanyAId && a.Code == code).Id);

    private string PeriodsPage => $"/Company/Periods/{_data.CompanyAId}";

    private async Task<HttpClient> LoginAsync(string role)
    {
        var client = TestClient.Https(_factory);
        var response = await TestClient.LoginAsync(client, "period-" + role, AccessSeeding.Password);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private Task<HttpResponseMessage> CloseAsync(HttpClient client, int month) =>
        TestClient.PostFormAsync(client, "/Journal/New", $"/Company/Close/{PeriodId(month)}", new Dictionary<string, string>());

    private Task<HttpResponseMessage> ReopenAsync(HttpClient client, int month, string reason) =>
        TestClient.PostFormAsync(client, "/Journal/New", $"/Company/Reopen/{PeriodId(month)}",
            new Dictionary<string, string> { ["reason"] = reason });

    private Task<HttpResponseMessage> PostEntryAsync(HttpClient client, string date, string reference) =>
        TestClient.PostFormAsync(client, "/Journal/New", new Dictionary<string, string>
        {
            ["Date"] = date, ["Reference"] = reference, ["Description"] = "Period system test",
            ["Lines[0].AccountId"] = AccountId("PC-CASH").ToString(), ["Lines[0].Debit"] = "75.50", ["Lines[0].Credit"] = "",
            ["Lines[1].AccountId"] = AccountId("PC-REV").ToString(), ["Lines[1].Debit"] = "", ["Lines[1].Credit"] = "75.50"
        });

    private static string NewReference() => "PC-" + Guid.NewGuid().ToString("N")[..8];

    // d3: the system test of SR-5
    [Fact]
    public async Task After_November_is_closed_an_entry_dated_in_November_is_refused_and_reopening_shows_in_the_audit_log()
    {
        var chief = await LoginAsync("chief");

        var close = await CloseAsync(chief, 11);
        Assert.Equal(HttpStatusCode.Redirect, close.StatusCode);
        Assert.Equal(FiscalPeriod.Closed, Status(11));
        Assert.Contains("Closed", await chief.GetStringAsync(PeriodsPage));

        var accountant = await LoginAsync("accountant");
        var refusedReference = NewReference();
        var refused = await PostEntryAsync(accountant, $"{Year}-11-18", refusedReference);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);   // the form comes back with the reason
        var html = await refused.Content.ReadAsStringAsync();
        Assert.Contains("November 2026 is closed", html);
        Assert.False(Read(db => db.JournalEntries.Any(e => e.Reference == refusedReference)));

        var reopen = await ReopenAsync(chief, 11, "Late supplier invoice from Libnor");
        Assert.Equal(HttpStatusCode.Redirect, reopen.StatusCode);
        Assert.Equal(FiscalPeriod.Open, Status(11));

        var audit = await chief.GetStringAsync("/Audit");
        Assert.Contains(AuditActions.PeriodReopened, audit);
        Assert.Contains("Reopened November 2026. Reason: Late supplier invoice from Libnor", audit);
        Assert.Contains("Access Chief", audit);

        var accepted = await PostEntryAsync(accountant, $"{Year}-11-18", NewReference());
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
    }

    // d4: the acceptance test with Team ARCS (BRD wording, with March)
    [Fact]
    public async Task Acceptance_after_March_is_closed_saving_an_entry_in_March_is_refused_and_reopening_is_logged_with_its_reason()
    {
        var chief = await LoginAsync("chief");
        Assert.Equal(HttpStatusCode.Redirect, (await CloseAsync(chief, 3)).StatusCode);

        var reference = NewReference();
        var refused = await PostEntryAsync(chief, $"{Year}-03-31", reference);
        Assert.Contains("March 2026 is closed", await refused.Content.ReadAsStringAsync());
        Assert.False(Read(db => db.JournalEntries.Any(e => e.Reference == reference)));

        Assert.Equal(HttpStatusCode.Redirect,
            (await ReopenAsync(chief, 3, "Correction requested by the external auditor")).StatusCode);
        var log = Read(db => db.AuditLogs.Where(l => l.CompanyId == _data.CompanyAId && l.Action == AuditActions.PeriodReopened)
            .AsEnumerable().Last(l => l.Details!.Contains("March 2026")));
        Assert.Equal(_data.ChiefUserId, log.UserId);
        Assert.Contains("Reason: Correction requested by the external auditor", log.Details);
    }

    [Fact]
    public async Task Reopening_without_a_reason_is_refused_on_the_page()
    {
        var admin = await LoginAsync("admin");
        await CloseAsync(admin, 5);

        var response = await ReopenAsync(admin, 5, "   ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Give the reason for reopening May 2026", await response.Content.ReadAsStringAsync());
        Assert.Equal(FiscalPeriod.Closed, Status(5));
    }

    [Fact]
    public async Task The_periods_page_shows_close_and_reopen_buttons_to_the_chief_accountant()
    {
        var chief = await LoginAsync("chief");
        await CloseAsync(chief, 1);

        var withoutId = await chief.GetAsync("/Company/Periods");   // no id: the chosen company
        Assert.Equal(HttpStatusCode.Redirect, withoutId.StatusCode);
        Assert.Equal(PeriodsPage, LoginRedirect.PathOf(withoutId));

        var html = await chief.GetStringAsync(PeriodsPage);
        Assert.Contains(">Close</button>", html);
        Assert.Contains(">Reopen</button>", html);
        Assert.Contains("name=\"reason\"", html);
    }

    // d5 / SR-33: only an Administrator or Chief accountant closes or reopens
    [Theory]
    [InlineData("accountant")]
    [InlineData("viewer")]
    public async Task An_accountant_or_a_viewer_gets_403_and_the_period_stays_open(string role)
    {
        var client = await LoginAsync(role);

        var close = await CloseAsync(client, 7);

        Assert.Equal(HttpStatusCode.Forbidden, close.StatusCode);
        Assert.Equal(FiscalPeriod.Open, Status(7));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(PeriodsPage)).StatusCode);
    }

    // d5 / SR-33: a period of another company cannot be closed from the chosen company
    [Fact]
    public async Task A_period_of_another_company_is_not_found_and_stays_open()
    {
        var chief = await LoginAsync("chief");
        var periodOfB = PeriodId(8, _data.CompanyBId);

        var close = await TestClient.PostFormAsync(chief, "/Journal/New", $"/Company/Close/{periodOfB}",
            new Dictionary<string, string>());

        Assert.Equal(HttpStatusCode.NotFound, close.StatusCode);
        Assert.Equal(FiscalPeriod.Open, Read(db => db.FiscalPeriods.AsNoTracking().Single(p => p.Id == periodOfB).Status));
    }

    [Fact]
    public async Task The_periods_page_and_the_buttons_require_login()
    {
        var anonymous = TestClient.Https(_factory);

        var page = await anonymous.GetAsync(PeriodsPage);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("/Account/Login", LoginRedirect.PathOf(page));

        var post = await anonymous.PostAsync($"/Company/Close/{PeriodId(9)}", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal(FiscalPeriod.Open, Status(9));
    }
}
