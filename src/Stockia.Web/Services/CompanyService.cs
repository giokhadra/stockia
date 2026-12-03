using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;

namespace Stockia.Web.Services;

/// <summary>SR-5: the answer to closing or reopening a period. Error is null when it succeeded.</summary>
public record PeriodChangeResult(bool Succeeded, FiscalPeriod? Period, string? Error)
{
    public static PeriodChangeResult Ok(FiscalPeriod period) => new(true, period, null);
    public static PeriodChangeResult Fail(string error) => new(false, null, error);
}

/// <summary>SR-18: create companies, each with its own books, base currency and fiscal periods.
/// SR-5 / UC-13: close a period and reopen it with a reason.</summary>
public class CompanyService
{
    public static readonly string[] Currencies = { "LBP", "USD", "EUR" };

    private readonly StockiaDbContext _db;
    private readonly TimeProvider _clock;

    public CompanyService(StockiaDbContext db) : this(db, TimeProvider.System) { }

    public CompanyService(StockiaDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task<List<Company>> ListAsync() =>
        _db.Companies.OrderBy(c => c.Name).ToListAsync();

    /// <summary>SR-20: a user sees only the companies assigned to them.</summary>
    public Task<List<Company>> ListForUserAsync(int userId) =>
        _db.Assignments.Where(a => a.UserId == userId).Select(a => a.Company!)
            .OrderBy(c => c.Name).ToListAsync();

    /// <summary>SR-5: only these roles close or reopen a period.</summary>
    public static readonly string[] PeriodClosers = { CompanyRoles.Administrator, CompanyRoles.ChiefAccountant };

    /// <summary>SR-5: a reopening reason is written to the audit log (Details holds 400 characters).</summary>
    public const int ReasonMaxLength = 300;

    public ValueTask<Company?> FindAsync(int id) => _db.Companies.FindAsync(id);

    /// <summary>The periods of one company only, oldest first.</summary>
    public Task<List<FiscalPeriod>> PeriodsOfAsync(int companyId) =>
        _db.FiscalPeriods.Where(p => p.CompanyId == companyId).OrderBy(p => p.StartDate).ToListAsync();

    /// <summary>Number of fiscal periods per company id.</summary>
    public Task<Dictionary<int, int>> PeriodCountsAsync() =>
        _db.FiscalPeriods.GroupBy(p => p.CompanyId)
            .Select(g => new { CompanyId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.CompanyId, x => x.Count);

    public Task<Dictionary<int, int>> PeriodCountsForUserAsync(int userId)
    {
        var companyIds = _db.Assignments.Where(a => a.UserId == userId).Select(a => a.CompanyId);
        return _db.FiscalPeriods.Where(p => companyIds.Contains(p.CompanyId))
            .GroupBy(p => p.CompanyId)
            .Select(g => new { CompanyId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.CompanyId, x => x.Count);
    }

    public async Task<(Company? Company, string? Error)> CreateAsync(
        string? name, string? taxNumber, string? baseCurrency, int? creatorUserId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, "The company name is required.");
        if (baseCurrency is null || !Currencies.Contains(baseCurrency))
            return (null, "Choose a base currency from the list.");

        var company = new Company
        {
            Name = name.Trim(),
            TaxNumber = string.IsNullOrWhiteSpace(taxNumber) ? null : taxNumber.Trim(),
            BaseCurrency = baseCurrency
        };
        _db.Companies.Add(company);
        // The company and its twelve periods are saved together, in one SaveChanges.
        _db.FiscalPeriods.AddRange(FiscalPeriod.MonthsOf(company, _clock.GetUtcNow().Year));

        if (creatorUserId is not null)
        {
            var administrator = await _db.Roles.FirstOrDefaultAsync(r => r.Name == CompanyRoles.Administrator);
            if (administrator is not null)
                _db.Assignments.Add(new Assignment
                {
                    UserId = creatorUserId.Value, Company = company, RoleId = administrator.Id
                });
        }

        await _db.SaveChangesAsync();
        return (company, null);
    }

    /// <summary>SR-5: the closed period of the company that contains <paramref name="date"/>, or null.</summary>
    public Task<FiscalPeriod?> ClosedPeriodOnAsync(int companyId, DateTime date) =>
        _db.ClosedPeriodOnAsync(companyId, date);

    /// <summary>SR-5 / UC-13: closes one period of the company, so nothing dated in it can be posted any more.
    /// Only an Administrator or a Chief accountant of this company may do it; it is written to the audit log.</summary>
    public async Task<PeriodChangeResult> CloseAsync(int companyId, int userId, int periodId)
    {
        var (period, error) = await FindForChangeAsync(companyId, userId, periodId);
        if (period is null) return PeriodChangeResult.Fail(error!);
        if (period.IsClosed) return PeriodChangeResult.Fail($"{period.Label} is already closed.");

        period.Status = FiscalPeriod.Closed;
        AddAudit(companyId, userId, AuditActions.PeriodClosed, $"Closed {period.Label}");
        await _db.SaveChangesAsync();   // the status and its audit line are saved together
        return PeriodChangeResult.Ok(period);
    }

    /// <summary>SR-5 / UC-13: reopens a closed period. A reason is required and is written to the audit log
    /// with who reopened it and when.</summary>
    public async Task<PeriodChangeResult> ReopenAsync(int companyId, int userId, int periodId, string? reason)
    {
        var (period, error) = await FindForChangeAsync(companyId, userId, periodId);
        if (period is null) return PeriodChangeResult.Fail(error!);
        if (!period.IsClosed) return PeriodChangeResult.Fail($"{period.Label} is not closed.");

        var why = reason?.Trim() ?? "";
        if (why.Length == 0)
            return PeriodChangeResult.Fail($"Give the reason for reopening {period.Label}.");
        if (why.Length > ReasonMaxLength)
            return PeriodChangeResult.Fail($"The reason can have at most {ReasonMaxLength} characters.");

        period.Status = FiscalPeriod.Open;
        AddAudit(companyId, userId, AuditActions.PeriodReopened, $"Reopened {period.Label}. Reason: {why}");
        await _db.SaveChangesAsync();
        return PeriodChangeResult.Ok(period);
    }

    /// <summary>The period, when it belongs to the company (SR-33) and the user's role there may close it.</summary>
    private async Task<(FiscalPeriod? Period, string? Error)> FindForChangeAsync(int companyId, int userId, int periodId)
    {
        var role = await (from a in _db.Assignments
                          join r in _db.Roles on a.RoleId equals r.Id
                          where a.UserId == userId && a.CompanyId == companyId
                          select r.BasedOn ?? r.Name).FirstOrDefaultAsync();   // an added role has its base role's rights
        if (role is null || !PeriodClosers.Contains(role))
            return (null, "Only an administrator or the chief accountant can close or reopen a period.");

        var period = await _db.FiscalPeriods.FirstOrDefaultAsync(p => p.CompanyId == companyId && p.Id == periodId);
        return period is null ? (null, "Fiscal period not found.") : (period, null);
    }

    private void AddAudit(int companyId, int userId, string action, string details) =>
        _db.AuditLogs.Add(new AuditLog
        {
            CompanyId = companyId,
            UserId = userId,
            LogTime = _clock.GetUtcNow().UtcDateTime,
            Action = action,
            Details = details.Length > 400 ? details[..400] : details
        });
}
