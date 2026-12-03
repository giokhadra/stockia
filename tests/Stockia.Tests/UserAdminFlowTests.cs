using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Security;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of administration through the pages: the administrator creates an account and a new role, the
/// new person signs in and has exactly the rights of their role; nobody else can reach the users page or its forms.</summary>
public class UserAdminFlowTests : IClassFixture<StockiaFactory>
{
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;

    public UserAdminFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "useradmin");
    }

    private T Read<T>(Func<StockiaDbContext, T> query)
    {
        using var scope = _factory.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<StockiaDbContext>());
    }

    private int RoleId(string name) => Read(db => db.Roles.Single(r => r.Name == name).Id);

    private async Task<HttpClient> LoginAsync(string username, string password = AccessSeeding.Password)
    {
        var client = TestClient.Https(_factory);
        var response = await TestClient.LoginAsync(client, username, password);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..6];

    private Task<HttpResponseMessage> CreateUserAsync(HttpClient client, string username, int roleId,
        string password = "Ledger2026", int? companyId = null) =>
        TestClient.PostFormAsync(client, "/", "/User/CreateUser", new Dictionary<string, string>
        {
            ["Username"] = username, ["DisplayName"] = "Maya Haddad", ["Password"] = password, ["ConfirmPassword"] = password,
            ["CompanyId"] = (companyId ?? _data.CompanyAId).ToString(), ["RoleId"] = roleId.ToString()
        });

    [Fact]
    public async Task The_administrator_creates_an_account_and_the_new_person_signs_in()
    {
        var admin = await LoginAsync("useradmin-admin");
        var username = Unique("maya");

        var created = await CreateUserAsync(admin, username, RoleId(CompanyRoles.Accountant));

        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var page = await admin.GetStringAsync(created.Headers.Location!.OriginalString);
        Assert.Contains($"Account {username} created.", page);
        Assert.Contains(username, page);

        var maya = await LoginAsync(username, "Ledger2026");
        Assert.Contains("Welcome, Maya Haddad", await maya.GetStringAsync("/"));
        Assert.Equal(HttpStatusCode.OK, (await maya.GetAsync("/Journal/New")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await maya.GetAsync("/User")).StatusCode);
        Assert.DoesNotContain("Ledger2026", Read(db => db.AppUsers.Single(u => u.Username == username).PasswordHash));
    }

    [Fact]
    public async Task An_account_can_be_an_administrator_who_then_manages_users_and_companies()
    {
        var admin = await LoginAsync("useradmin-admin");
        var username = Unique("rami");
        await CreateUserAsync(admin, username, RoleId(CompanyRoles.Administrator));

        var rami = await LoginAsync(username, "Ledger2026");

        Assert.Equal(HttpStatusCode.OK, (await rami.GetAsync("/User")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rami.GetAsync("/Company/Create")).StatusCode);
        Assert.Contains("id=\"administration\"", await rami.GetStringAsync("/"));
    }

    [Fact]
    public async Task A_new_role_works_like_the_built_in_role_it_is_based_on()
    {
        var admin = await LoginAsync("useradmin-admin");
        var roleName = Unique("Cashier ");

        var added = await TestClient.PostFormAsync(admin, "/", "/User/CreateRole", new Dictionary<string, string>
        {
            ["RoleName"] = roleName, ["BasedOn"] = CompanyRoles.Viewer
        });
        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        Assert.Contains(roleName, await admin.GetStringAsync("/User"));

        var username = Unique("omar");
        await CreateUserAsync(admin, username, RoleId(roleName));
        var omar = await LoginAsync(username, "Ledger2026");

        Assert.Equal(HttpStatusCode.OK, (await omar.GetAsync("/Accounts")).StatusCode);          // a viewer reads
        Assert.Equal(HttpStatusCode.Forbidden, (await omar.GetAsync("/Journal/New")).StatusCode); // but does not post
    }

    [Fact]
    public async Task Mistakes_are_shown_on_the_page_and_nothing_is_saved()
    {
        var admin = await LoginAsync("useradmin-admin");

        var weak = await CreateUserAsync(admin, Unique("weak"), RoleId(CompanyRoles.Viewer), password: "abc");
        var taken = await CreateUserAsync(admin, "useradmin-chief", RoleId(CompanyRoles.Viewer));
        var otherCompany = await CreateUserAsync(admin, Unique("elsewhere"), RoleId(CompanyRoles.Viewer), companyId: _data.CompanyBId);

        Assert.Contains("Password: at least 8 characters", await weak.Content.ReadAsStringAsync());
        Assert.Contains("is already taken", await taken.Content.ReadAsStringAsync());
        Assert.Contains("Choose a company you administer", await otherCompany.Content.ReadAsStringAsync());
        Assert.False(Read(db => db.AppUsers.Any(u => u.Username.StartsWith("weak") || u.Username.StartsWith("elsewhere"))));
    }

    [Theory]
    [InlineData("useradmin-chief")]
    [InlineData("useradmin-accountant")]
    [InlineData("useradmin-viewer")]
    public async Task Only_an_administrator_reaches_the_users_page_and_its_forms(string username)
    {
        var client = await LoginAsync(username);
        var before = Read(db => db.AppUsers.Count());

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/User")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateUserAsync(client, Unique("sneaky"), RoleId(CompanyRoles.Administrator))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await TestClient.PostFormAsync(client, "/", "/User/CreateRole",
            new Dictionary<string, string> { ["RoleName"] = Unique("Boss"), ["BasedOn"] = CompanyRoles.Administrator })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Company/Create")).StatusCode);
        Assert.Equal(before, Read(db => db.AppUsers.Count()));
        Assert.DoesNotContain("id=\"administration\"", await client.GetStringAsync("/"));
    }
}
