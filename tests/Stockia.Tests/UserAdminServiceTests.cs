using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>Administration (SR-20, SR-33), written first: an administrator creates user accounts with a role in one of
/// the companies they administer, and adds new roles that work like one of the four built-in roles.</summary>
public class UserAdminServiceTests
{
    private sealed class PlainHasher : IPasswordHasher      // bcrypt is tested elsewhere; keep these tests fast
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string password, string stored) => stored == "hashed:" + password;
        public bool NeedsRehash(string stored) => false;
    }

    private record Setup(UserAdminService Admin, CompanyAccessService Access, StockiaDbContext Db,
        int A, int B, int AdminId, int AccountantId, int AdminRole, int AccountantRole, int ViewerRole);

    private static async Task<Setup> Build()
    {
        var db = new StockiaDbContext(new DbContextOptionsBuilder<StockiaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        foreach (var name in CompanyRoles.Readers) db.Roles.Add(new Role { Name = name });
        var a = new Company { Name = "Cedar Foods SARL" };
        var b = new Company { Name = "Byblos Pharma SAL" };
        db.Companies.AddRange(a, b);
        await db.SaveChangesAsync();
        int Role(string n) => db.Roles.Single(r => r.Name == n).Id;

        var admin = new AppUser { CompanyId = a.Id, Username = "nadine", PasswordHash = "x", DisplayName = "Nadine Khoury" };
        var accountant = new AppUser { CompanyId = a.Id, Username = "karim", PasswordHash = "x", DisplayName = "Karim Saade" };
        db.AppUsers.AddRange(admin, accountant);
        await db.SaveChangesAsync();
        db.Assignments.AddRange(
            new Assignment { UserId = admin.Id, CompanyId = a.Id, RoleId = Role(CompanyRoles.Administrator) },
            new Assignment { UserId = accountant.Id, CompanyId = a.Id, RoleId = Role(CompanyRoles.Accountant) });
        await db.SaveChangesAsync();

        return new Setup(new UserAdminService(db, new PlainHasher()), new CompanyAccessService(db), db, a.Id, b.Id,
            admin.Id, accountant.Id, Role(CompanyRoles.Administrator), Role(CompanyRoles.Accountant), Role(CompanyRoles.Viewer));
    }

    private static NewUserForm Form(Setup s, string username = "maya", int? companyId = null, int? roleId = null,
        string password = "Ledger2026", string displayName = "Maya Haddad") =>
        new(username, displayName, password, password, companyId ?? s.A, roleId ?? s.AccountantRole);

    // ---- creating accounts ----

    [Fact]
    public async Task The_administrator_creates_an_account_with_a_role_in_their_company()
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s));

        Assert.Empty(errors);
        Assert.Equal("maya", user!.Username);
        Assert.Equal("Maya Haddad", user.DisplayName);
        Assert.Equal(s.A, user.CompanyId);
        Assert.Equal("hashed:Ledger2026", user.PasswordHash);                 // never the plain password
        var assignment = s.Db.Assignments.Single(x => x.UserId == user.Id);
        Assert.Equal((s.A, s.AccountantRole), (assignment.CompanyId, assignment.RoleId));
    }

    [Fact]
    public async Task An_account_can_be_created_as_an_administrator()
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, "rami", roleId: s.AdminRole));

        Assert.Empty(errors);
        Assert.Equal(CompanyAccessResult.Allowed,
            await s.Access.CheckAsync(user!.Id, s.A, new[] { CompanyRoles.Administrator }));
    }

    [Fact]
    public async Task Only_an_administrator_can_create_accounts()
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AccountantId, Form(s));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("administrator"));
        Assert.Equal(2, s.Db.AppUsers.Count());
    }

    [Fact]
    public async Task An_account_cannot_be_created_in_a_company_the_administrator_does_not_administer()
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, companyId: s.B));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("company"));
    }

    [Theory]
    [InlineData("Nadine")]       // same username, other case
    [InlineData(" nadine ")]
    public async Task A_username_that_is_already_taken_is_refused(string username)
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, username));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("already taken"));
    }

    [Theory]
    [InlineData("ab")]                 // too short
    [InlineData("maya haddad")]        // space
    [InlineData("maya/haddad")]
    public async Task A_username_must_be_3_to_50_letters_digits_dots_dashes_or_underscores(string username)
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, username));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("Username"));
    }

    [Theory]
    [InlineData("short1")]             // under 8 characters
    [InlineData("onlyletters")]        // no digit
    [InlineData("12345678")]           // no letter
    public async Task A_weak_password_is_refused(string password)
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, password: password));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("Password"));
    }

    [Fact]
    public async Task The_two_passwords_must_match_and_a_name_is_required()
    {
        var s = await Build();

        var (user, errors) = await s.Admin.CreateUserAsync(s.AdminId,
            new NewUserForm("maya", " ", "Ledger2026", "Ledger2027", s.A, s.AccountantRole));

        Assert.Null(user);
        Assert.Contains(errors, e => e.Contains("do not match"));
        Assert.Contains(errors, e => e.Contains("name"));
    }

    // ---- new roles ----

    [Fact]
    public async Task The_administrator_adds_a_role_that_works_like_a_built_in_role()
    {
        var s = await Build();

        var (role, error) = await s.Admin.CreateRoleAsync(s.AdminId, "  Cashier ", CompanyRoles.Accountant);

        Assert.Null(error);
        Assert.Equal("Cashier", role!.Name);
        Assert.Equal(CompanyRoles.Accountant, role.BasedOn);
        Assert.False(role.IsBuiltIn);
    }

    [Fact]
    public async Task A_user_with_a_new_role_has_exactly_the_rights_of_its_built_in_role()
    {
        var s = await Build();
        var (cashier, _) = await s.Admin.CreateRoleAsync(s.AdminId, "Cashier", CompanyRoles.Accountant);
        var (auditor, _) = await s.Admin.CreateRoleAsync(s.AdminId, "External auditor", CompanyRoles.Viewer);
        var (c, _) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, "lina", roleId: cashier!.Id));
        var (v, _) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, "omar", roleId: auditor!.Id));

        Assert.Equal(CompanyAccessResult.Allowed, await s.Access.CheckAsync(c!.Id, s.A, CompanyRoles.AccountingWriters));
        Assert.Equal(CompanyAccessResult.Forbidden, await s.Access.CheckAsync(c.Id, s.A, new[] { CompanyRoles.Administrator }));
        Assert.Equal(CompanyAccessResult.Forbidden, await s.Access.CheckAsync(v!.Id, s.A, CompanyRoles.AccountingWriters));
        Assert.Equal(CompanyAccessResult.Allowed, await s.Access.CheckAsync(v.Id, s.A, CompanyRoles.Readers));
    }

    [Fact]
    public async Task A_role_name_must_be_new_and_based_on_one_of_the_four_built_in_roles()
    {
        var s = await Build();

        var (r1, e1) = await s.Admin.CreateRoleAsync(s.AdminId, "viewer", CompanyRoles.Viewer);
        var (r2, e2) = await s.Admin.CreateRoleAsync(s.AdminId, "Cashier", "Superuser");
        var (r3, e3) = await s.Admin.CreateRoleAsync(s.AdminId, " ", CompanyRoles.Viewer);
        var (r4, e4) = await s.Admin.CreateRoleAsync(s.AdminId, new string('x', 31), CompanyRoles.Viewer);

        Assert.Null(r1); Assert.Contains("already exists", e1);
        Assert.Null(r2); Assert.Contains("built-in", e2);
        Assert.Null(r3); Assert.Contains("name", e3);
        Assert.Null(r4); Assert.Contains("30", e4);
    }

    [Fact]
    public async Task Only_an_administrator_can_add_roles()
    {
        var s = await Build();

        var (role, error) = await s.Admin.CreateRoleAsync(s.AccountantId, "Cashier", CompanyRoles.Accountant);

        Assert.Null(role);
        Assert.Contains("administrator", error);
    }

    [Fact]
    public async Task A_new_role_based_on_administrator_can_itself_manage_users()
    {
        var s = await Build();
        var (owner, _) = await s.Admin.CreateRoleAsync(s.AdminId, "Owner", CompanyRoles.Administrator);
        var (rita, _) = await s.Admin.CreateUserAsync(s.AdminId, Form(s, "rita", roleId: owner!.Id));

        var (user, errors) = await s.Admin.CreateUserAsync(rita!.Id, Form(s, "sami"));

        Assert.Empty(errors);
        Assert.NotNull(user);
    }

    // ---- giving an existing user a role ----

    [Fact]
    public async Task The_administrator_can_change_a_users_role_only_in_a_company_they_administer()
    {
        var s = await Build();

        var (changed, e1) = await s.Admin.AssignAsync(s.AdminId, s.AccountantId, s.A, s.ViewerRole);
        var (refused, e2) = await s.Admin.AssignAsync(s.AdminId, s.AccountantId, s.B, s.ViewerRole);

        Assert.Null(e1);
        Assert.Equal(s.ViewerRole, changed!.RoleId);
        Assert.Null(refused);
        Assert.Contains("company", e2);
    }

    [Fact]
    public async Task The_lists_show_only_the_companies_the_administrator_administers()
    {
        var s = await Build();

        var companies = await s.Admin.CompaniesAdministeredByAsync(s.AdminId);

        Assert.Equal(new[] { s.A }, companies.Select(c => c.Id).ToArray());
        Assert.Empty(await s.Admin.CompaniesAdministeredByAsync(s.AccountantId));
    }
}
