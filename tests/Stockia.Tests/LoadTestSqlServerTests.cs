using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace Stockia.Tests;

/// <summary>The whole app (HTTP pipeline, sign-in cookie, company check, antiforgery, services, EF) on the real
/// SQL Server database of CI, instead of the in-memory one.</summary>
public class SqlServerStockiaFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(DbContextOptions<StockiaDbContext>)));
            services.AddDbContext<StockiaDbContext>(o =>
                o.UseSqlServer(Environment.GetEnvironmentVariable("STOCKIA_TEST_CONNECTION")));
        });
    }
}

/// <summary>Item 25, SR-32 (d3): "≤ 2 s for 95% of saves with 50 concurrent users" (BRD v1.0). 50 users, each signed in
/// with their own session, save journal entries through the real New journal entry page at the same moment, against
/// the real SQL Server. Each save is timed from the request to the answer; the 95th percentile must be ≤ 2 s.
/// The figures are written to a Markdown report (STOCKIA_LOAD_REPORT; CI shows it in the run summary) for the test
/// report. Runs only where SQL Server is available (CI).</summary>
[Collection("SqlServer")]
public class LoadTestSqlServerTests
{
    public const int Users = 50;
    public const int SavesPerUser = 10;
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private const string Password = "Load#Test2026";

    private readonly ITestOutputHelper _output;
    public LoadTestSqlServerTests(ITestOutputHelper output) => _output = output;

    [SqlServerFact]
    public async Task Ninety_five_percent_of_saves_take_2_seconds_or_less_with_50_concurrent_users()
    {
        using var factory = new SqlServerStockiaFactory();
        var run = Guid.NewGuid().ToString("N")[..6];
        var (cashId, salesId) = await PrepareAsync(factory, run);

        // 50 sessions: each user signs in on their own client (own cookie) and opens the entry page once
        var clients = await Task.WhenAll(Enumerable.Range(1, Users).Select(async n =>
        {
            var client = TestClient.Https(factory);
            var login = await TestClient.LoginAsync(client, $"load-{run}-{n:00}", Password);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var page = await client.GetStringAsync("/Journal/New");
            var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            return (Client: client, Token: token, User: n);
        }));

        // all users start saving at the same moment
        var start = new TaskCompletionSource();
        var wall = new Stopwatch();
        var work = clients.Select(async c =>
        {
            await start.Task;
            var times = new List<(double Ms, HttpStatusCode Status)>();
            for (var i = 1; i <= SavesPerUser; i++)
            {
                var form = new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = c.Token,
                    ["Date"] = "2026-12-02", ["Reference"] = $"LOAD-{run}-{c.User:00}-{i:00}", ["Description"] = "SR-32 load test",
                    ["Lines[0].AccountId"] = cashId.ToString(), ["Lines[0].Currency"] = "", ["Lines[0].Rate"] = "",
                    ["Lines[0].Debit"] = "125.50", ["Lines[0].Credit"] = "",
                    ["Lines[1].AccountId"] = salesId.ToString(), ["Lines[1].Currency"] = "", ["Lines[1].Rate"] = "",
                    ["Lines[1].Debit"] = "", ["Lines[1].Credit"] = "125.50",
                };
                var sw = Stopwatch.StartNew();
                using var response = await c.Client.PostAsync("/Journal/New", new FormUrlEncodedContent(form));
                sw.Stop();
                times.Add((sw.Elapsed.TotalMilliseconds, response.StatusCode));
            }
            return times;
        }).ToList();
        wall.Start();
        start.SetResult();
        var results = (await Task.WhenAll(work)).SelectMany(t => t).ToList();
        wall.Stop();

        var ms = results.Select(r => r.Ms).OrderBy(x => x).ToList();
        var failed = results.Count(r => r.Status != HttpStatusCode.Redirect);   // a saved entry redirects to its page
        var p95 = Percentile(ms, 95);
        var report = Report(ms, failed, p95, wall.Elapsed);
        _output.WriteLine(report);
        var path = Environment.GetEnvironmentVariable("STOCKIA_LOAD_REPORT");
        if (!string.IsNullOrEmpty(path)) await File.WriteAllTextAsync(path, report);

        // every save really reached the database
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
            Assert.Equal(Users * SavesPerUser,
                await db.JournalEntries.CountAsync(e => e.Reference.StartsWith($"LOAD-{run}-")));
        }
        Assert.Equal(0, failed);
        Assert.True(p95 <= Limit.TotalMilliseconds, $"95th percentile {p95:0} ms is above {Limit.TotalMilliseconds:0} ms.\n{report}");
    }

    /// <summary>A fresh company with a cash and a sales account, and 50 accountants assigned to it (one password hash
    /// shared, so preparing does not take 50 bcrypt rounds).</summary>
    private static async Task<(int Cash, int Sales)> PrepareAsync(SqlServerStockiaFactory factory, string run)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var (company, error) = await new CompanyService(db).CreateAsync("Load test " + run, null, "USD");
        Assert.Null(error);
        var cash = new Account { CompanyId = company!.Id, Code = "531", Name = "Cash", Type = "Asset" };
        var sales = new Account { CompanyId = company.Id, Code = "701", Name = "Sales", Type = "Revenue" };
        db.Accounts.AddRange(cash, sales);

        var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password);
        var accountant = await db.Roles.SingleAsync(r => r.Name == CompanyRoles.Accountant);
        var users = Enumerable.Range(1, Users).Select(n => new AppUser
        {
            CompanyId = company.Id, Username = $"load-{run}-{n:00}", PasswordHash = hash, DisplayName = $"Load user {n}"
        }).ToList();
        db.AppUsers.AddRange(users);
        await db.SaveChangesAsync();
        db.Assignments.AddRange(users.Select(u => new Assignment { UserId = u.Id, CompanyId = company.Id, RoleId = accountant.Id }));
        await db.SaveChangesAsync();
        return (cash.Id, sales.Id);
    }

    /// <summary>Nearest-rank percentile of sorted values.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, int p) =>
        sorted[Math.Max(0, (int)Math.Ceiling(p / 100.0 * sorted.Count) - 1)];

    private static string Report(List<double> ms, int failed, double p95, TimeSpan wall)
    {
        string F(double v) => v.ToString("0", CultureInfo.InvariantCulture) + " ms";
        var verdict = failed == 0 && p95 <= Limit.TotalMilliseconds ? "PASS" : "FAIL";
        var sb = new StringBuilder();
        sb.AppendLine($"## SR-32 load test: {verdict}");
        sb.AppendLine();
        sb.AppendLine($"{Users} concurrent users, each signed in with their own session, saved {SavesPerUser} journal entries each through the New journal entry page, all starting at the same moment, against SQL Server 2022 (GitHub Actions runner).");
        sb.AppendLine();
        sb.AppendLine("| Measure | Value |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Saves | {ms.Count} ({failed} failed) |");
        sb.AppendLine($"| **95th percentile** (BRD: ≤ 2 s) | **{F(p95)}** |");
        sb.AppendLine($"| Median | {F(Percentile(ms, 50))} |");
        sb.AppendLine($"| 99th percentile | {F(Percentile(ms, 99))} |");
        sb.AppendLine($"| Slowest | {F(ms[^1])} |");
        sb.AppendLine($"| Total time | {wall.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s ({(ms.Count / wall.TotalSeconds).ToString("0", CultureInfo.InvariantCulture)} saves per second) |");
        sb.AppendLine($"| Measured | {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC |");
        return sb.ToString();
    }
}

/// <summary>The percentile used by the load test (nearest rank), checked on its own.</summary>
public class PercentileTests
{
    [Fact]
    public void The_95th_percentile_of_1_to_100_is_95_and_of_one_value_is_that_value()
    {
        var hundred = Enumerable.Range(1, 100).Select(i => (double)i).ToList();
        Assert.Equal(95d, LoadTestSqlServerTests.Percentile(hundred, 95));
        Assert.Equal(50d, LoadTestSqlServerTests.Percentile(hundred, 50));
        Assert.Equal(7d, LoadTestSqlServerTests.Percentile(new[] { 7d }, 95));
    }
}
