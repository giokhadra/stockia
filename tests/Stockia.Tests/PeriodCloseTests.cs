using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>SR-5 / UC-13, task 21.1 (d2, written first): the chief accountant closes a period and reopens it with
/// a reason; nothing can be posted into a closed period, whether a manual entry, an automatic posting or a
/// reversal. Only an Administrator or a Chief accountant closes or reopens, and both are written to the audit log.</summary>
public class PeriodCloseTests
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
    }

    private sealed class StubRule : IPostingRule
    {
        public string DocumentType => "Test";
        public IReadOnlyList<PostingLine> Build(PostableDocument document) => new[]
        {
            new PostingLine(PostingAccount.Receivable, 110m, 0m),
            new PostingLine(PostingAccount.Sales, 0m, 100m),
            new PostingLine(PostingAccount.VatCollected, 0m, 10m),
        };
    }

    private record Setup(StockiaDbContext Db, CompanyService Companies, JournalService Journal,
        PostingService Posting, JournalReversalService Reversals,
        int CompanyId, int OtherCompanyId, int AdminId, int ChiefId, int AccountantId, int ViewerId,
        int CashId, int SalesId)
    {
        public FiscalPeriod Period(int month, int? companyId = null) =>
            Db.FiscalPeriods.AsNoTracking().Single(p => p.CompanyId == (companyId ?? CompanyId)
                                                        && p.StartDate == new DateOnly(2026, month, 1));

        public NewJournalEntry Entry(DateTime date, string reference = "JE-1") => new(date, reference, "Test",
            new[] { new NewJournalLine(CashId, 50m, 0m), new NewJournalLine(SalesId, 0m, 50m) });
    }

    private static async Task<Setup> Build()
    {
        var db = new StockiaDbContext(new DbContextOptionsBuilder<StockiaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var clock = new FixedClock();

        foreach (var name in CompanyRoles.Readers) db.Roles.Add(new Role { Name = name });
        await db.SaveChangesAsync();

        var companies = new CompanyService(db, clock);
        var (company, _) = await companies.CreateAsync("Cedar Foods SARL", null, "USD");   // twelve months of 2026
        var (other, _) = await companies.CreateAsync("Byblos Pharma SAL", null, "USD");

        int AddUser(string username, string role)
        {
            var user = new AppUser { CompanyId = company!.Id, Username = username, PasswordHash = "x", DisplayName = username };
            db.AppUsers.Add(user);
            db.SaveChanges();
            db.Assignments.Add(new Assignment
            {
                UserId = user.Id, CompanyId = company.Id, RoleId = db.Roles.Single(r => r.Name == role).Id
            });
            db.SaveChanges();
            return user.Id;
        }
        var admin = AddUser("admin", CompanyRoles.Administrator);
        var chief = AddUser("chief", CompanyRoles.ChiefAccountant);
        var accountant = AddUser("accountant", CompanyRoles.Accountant);
        var viewer = AddUser("viewer", CompanyRoles.Viewer);

        foreach (var role in Enum.GetValues<PostingAccount>())
            db.Accounts.Add(new Account
            {
                CompanyId = company!.Id, Code = PostingAccountCodes.CodeOf(role), Name = role.ToString(), Type = "Asset"
            });
        await db.SaveChangesAsync();
        var cash = db.Accounts.Single(a => a.CompanyId == company!.Id && a.Code == PostingAccountCodes.CodeOf(PostingAccount.Cash));
        var sales = db.Accounts.Single(a => a.CompanyId == company!.Id && a.Code == PostingAccountCodes.CodeOf(PostingAccount.Sales));

        var journal = new JournalService(new EfJournalRepository(db));
        var posting = new PostingService(journal, new EfPostedDocuments(db), new IPostingRule[] { new StubRule() },
            new AuditService(db, clock));
        return new Setup(db, companies, journal, posting, new JournalReversalService(db, clock),
            company!.Id, other!.Id, admin, chief, accountant, viewer, cash.Id, sales.Id);
    }

    // ---- an entry dated in a closed period is refused ----

    [Fact]
    public async Task A_manual_entry_dated_in_a_closed_period_is_refused()
    {
        var s = await Build();
        Assert.True((await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id)).Succeeded);

        var result = await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 3, 15)));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("March 2026") && e.Contains("closed"));
        Assert.Empty(s.Db.JournalEntries);
    }

    [Fact]
    public async Task The_first_and_last_day_of_a_closed_period_are_refused_and_the_days_around_it_are_accepted()
    {
        var s = await Build();
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id);

        Assert.False((await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 3, 1), "A"))).Succeeded);
        Assert.False((await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 3, 31), "B"))).Succeeded);
        Assert.True((await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 2, 28), "C"))).Succeeded);
        Assert.True((await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 4, 1), "D"))).Succeeded);
    }

    [Fact]
    public async Task An_automatic_posting_dated_in_a_closed_period_is_refused()
    {
        var s = await Build();
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id);

        var result = await s.Posting.PostAsync(s.CompanyId, s.AccountantId,
            new PostableDocument("Test", 1, "INV-1", new DateTime(2026, 3, 10), null, Array.Empty<DocumentLine>()));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("March 2026") && e.Contains("closed"));
        Assert.Empty(s.Db.JournalEntries);
        Assert.DoesNotContain(s.Db.AuditLogs, l => l.Action == AuditActions.EntryPostedAutomatically);
    }

    [Fact]
    public async Task A_reversal_dated_in_a_closed_period_is_refused()
    {
        var s = await Build();
        var posted = await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 2, 10)));
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id);

        var result = await s.Reversals.ReverseAsync(s.CompanyId, s.AccountantId, posted.EntryId, new DateTime(2026, 3, 20));

        Assert.False(result.Succeeded);
        Assert.Contains("March 2026", result.Error);
        Assert.Contains("closed", result.Error);
        Assert.Equal(1, s.Db.JournalEntries.Count());
    }

    [Fact]
    public async Task An_entry_of_a_closed_period_can_still_be_reversed_into_an_open_period()
    {
        var s = await Build();
        var posted = await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 3, 10)));
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id);

        var result = await s.Reversals.ReverseAsync(s.CompanyId, s.AccountantId, posted.EntryId, new DateTime(2026, 4, 2));

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task Closing_one_company_does_not_block_another_company()
    {
        var s = await Build();
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id);

        Assert.Null(await s.Companies.ClosedPeriodOnAsync(s.OtherCompanyId, new DateTime(2026, 3, 15)));
        Assert.Equal(FiscalPeriod.Open, s.Period(3, s.OtherCompanyId).Status);
    }

    [Fact]
    public async Task After_reopening_an_entry_in_that_period_is_accepted_again()
    {
        var s = await Build();
        var march = s.Period(3).Id;
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);
        Assert.True((await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, "Late supplier invoice")).Succeeded);

        Assert.True((await s.Journal.PostAsync(s.CompanyId, s.Entry(new DateTime(2026, 3, 15)))).Succeeded);
    }

    // ---- only an Administrator or Chief accountant closes or reopens ----

    [Fact]
    public async Task The_chief_accountant_and_the_administrator_can_close_a_period()
    {
        var s = await Build();

        Assert.True((await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, s.Period(3).Id)).Succeeded);
        Assert.True((await s.Companies.CloseAsync(s.CompanyId, s.AdminId, s.Period(4).Id)).Succeeded);
        Assert.Equal(FiscalPeriod.Closed, s.Period(3).Status);
        Assert.Equal(FiscalPeriod.Closed, s.Period(4).Status);
    }

    [Fact]
    public async Task An_accountant_or_a_viewer_cannot_close_or_reopen()
    {
        var s = await Build();
        var march = s.Period(3).Id;

        Assert.False((await s.Companies.CloseAsync(s.CompanyId, s.AccountantId, march)).Succeeded);
        Assert.False((await s.Companies.CloseAsync(s.CompanyId, s.ViewerId, march)).Succeeded);
        Assert.Equal(FiscalPeriod.Open, s.Period(3).Status);

        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);
        Assert.False((await s.Companies.ReopenAsync(s.CompanyId, s.AccountantId, march, "Please")).Succeeded);
        Assert.False((await s.Companies.ReopenAsync(s.CompanyId, s.ViewerId, march, "Please")).Succeeded);
        Assert.Equal(FiscalPeriod.Closed, s.Period(3).Status);
    }

    [Fact]
    public async Task A_period_of_another_company_cannot_be_closed()
    {
        var s = await Build();
        var theirs = s.Period(3, s.OtherCompanyId).Id;

        var result = await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, theirs);

        Assert.False(result.Succeeded);
        Assert.Equal(FiscalPeriod.Open, s.Period(3, s.OtherCompanyId).Status);
    }

    [Fact]
    public async Task A_closed_period_cannot_be_closed_again_and_an_open_one_cannot_be_reopened()
    {
        var s = await Build();
        var march = s.Period(3).Id;

        Assert.False((await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, "Nothing to reopen")).Succeeded);
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);
        Assert.False((await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march)).Succeeded);
    }

    // ---- reopening needs a reason, written to the audit log ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reopening_without_a_reason_is_refused(string? reason)
    {
        var s = await Build();
        var march = s.Period(3).Id;
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);

        var result = await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, reason);

        Assert.False(result.Succeeded);
        Assert.Contains("reason", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FiscalPeriod.Closed, s.Period(3).Status);
        Assert.DoesNotContain(s.Db.AuditLogs, l => l.Action == AuditActions.PeriodReopened);
    }

    [Fact]
    public async Task A_reason_longer_than_300_characters_is_refused()
    {
        var s = await Build();
        var march = s.Period(3).Id;
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);

        Assert.False((await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, new string('x', 301))).Succeeded);
        Assert.True((await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, new string('x', 300))).Succeeded);
    }

    [Fact]
    public async Task Reopening_writes_who_which_period_and_the_reason_to_the_audit_log()
    {
        var s = await Build();
        var march = s.Period(3).Id;
        await s.Companies.CloseAsync(s.CompanyId, s.ChiefId, march);

        await s.Companies.ReopenAsync(s.CompanyId, s.ChiefId, march, "  Late supplier invoice from Libnor  ");

        var log = s.Db.AuditLogs.Single(l => l.Action == AuditActions.PeriodReopened);
        Assert.Equal(s.CompanyId, log.CompanyId);
        Assert.Equal(s.ChiefId, log.UserId);
        Assert.Null(log.EntryId);
        Assert.Equal(new DateTime(2026, 12, 2, 9, 0, 0), log.LogTime);
        Assert.Contains("March 2026", log.Details);
        Assert.Contains("Reason: Late supplier invoice from Libnor", log.Details);
    }

    [Fact]
    public async Task Closing_is_written_to_the_audit_log()
    {
        var s = await Build();

        await s.Companies.CloseAsync(s.CompanyId, s.AdminId, s.Period(3).Id);

        var log = s.Db.AuditLogs.Single(l => l.Action == AuditActions.PeriodClosed);
        Assert.Equal(s.CompanyId, log.CompanyId);
        Assert.Equal(s.AdminId, log.UserId);
        Assert.Contains("March 2026", log.Details);
    }

    [Fact]
    public async Task A_refused_close_writes_nothing_to_the_audit_log()
    {
        var s = await Build();

        await s.Companies.CloseAsync(s.CompanyId, s.AccountantId, s.Period(3).Id);

        Assert.Empty(s.Db.AuditLogs);
    }
}
