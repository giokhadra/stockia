namespace Stockia.Web.Domain;

/// <summary>SR-18 / UC-14: one month of a company's books. Every new company gets the twelve
/// months of the current year; SR-5 closes and reopens them.</summary>
public class FiscalPeriod
{
    public const string Open = "Open";
    public const string Closed = "Closed";

    public int Id { get; set; }
    public int CompanyId { get; set; }
    public Company? Company { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public string Status { get; set; } = Open;

    public bool IsClosed => Status == Closed;

    /// <summary>SR-5: the month as people say it, such as "March 2026".</summary>
    public string Label => StartDate.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>True when the day of <paramref name="date"/> falls in this period (both ends included).</summary>
    public bool Contains(DateTime date)
    {
        var day = DateOnly.FromDateTime(date);
        return day >= StartDate && day <= EndDate;
    }

    /// <summary>SR-5: the message shown when something dated in a closed period is refused.</summary>
    public string ClosedMessage(DateTime date) =>
        $"The period {Label} is closed: nothing can be posted on " +
        $"{date.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)}. " +
        "Ask the chief accountant to reopen it, or use a date in an open period.";

    /// <summary>The twelve monthly periods of a calendar year (the Lebanese fiscal year), all open.</summary>
    public static List<FiscalPeriod> MonthsOf(Company company, int year) =>
        Enumerable.Range(1, 12).Select(month =>
        {
            var start = new DateOnly(year, month, 1);
            return new FiscalPeriod { Company = company, StartDate = start, EndDate = start.AddMonths(1).AddDays(-1) };
        }).ToList();
}
