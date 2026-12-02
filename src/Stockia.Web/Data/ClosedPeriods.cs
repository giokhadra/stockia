using Microsoft.EntityFrameworkCore;
using Stockia.Web.Domain;

namespace Stockia.Web.Data;

/// <summary>SR-5: the one query that says whether a date falls in a closed period of a company. Every place that
/// writes a journal entry (manual entries, automatic postings, reversals) asks it, so they all refuse the same way.</summary>
public static class ClosedPeriods
{
    /// <summary>The closed period of <paramref name="companyId"/> that contains <paramref name="date"/>, or null
    /// when the date is in an open period or in no period at all.</summary>
    public static Task<FiscalPeriod?> ClosedPeriodOnAsync(this StockiaDbContext db, int companyId, DateTime date)
    {
        var day = DateOnly.FromDateTime(date);
        return db.FiscalPeriods.AsNoTracking()
            .Where(p => p.CompanyId == companyId && p.Status == FiscalPeriod.Closed
                        && p.StartDate <= day && p.EndDate >= day)
            .FirstOrDefaultAsync();
    }
}
