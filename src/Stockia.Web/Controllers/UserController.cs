using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

/// <summary>The users page: create an account, add a role, give someone a role in a company.
/// Each form posts its own fields; Errors and Section say which form the errors belong to.</summary>
public class UsersPageViewModel
{
    // give an existing person a role
    public int UserId { get; set; }
    public int CompanyId { get; set; }
    public int RoleId { get; set; }

    // new account
    public string? Username { get; set; }
    public string? DisplayName { get; set; }
    public string? Password { get; set; }
    public string? ConfirmPassword { get; set; }

    // new role
    public string? RoleName { get; set; }
    public string? BasedOn { get; set; } = CompanyRoles.Viewer;

    public string? Section { get; set; }
    public List<string> Errors { get; set; } = new();
    public string? Saved { get; set; }

    public List<Assignment> Assignments { get; set; } = new();
    public List<AppUser> Users { get; set; } = new();
    public List<Company> Companies { get; set; } = new();
    public List<RoleInUse> Roles { get; set; } = new();
}

/// <summary>Administration: only an administrator of the chosen company opens this page (SR-33), and the service checks
/// again that every change is made in a company the signed-in user administers.</summary>
[Authorize]
[RequireCompanyRole(CompanyRoles.Administrator)]
public class UserController : Controller
{
    private readonly UserAdminService _admin;
    public UserController(UserAdminService admin) => _admin = admin;

    [HttpGet]
    public async Task<IActionResult> Index(string? saved)
    {
        if (User.GetUserId() is not int actorId) return Challenge();
        return View(await Fill(actorId, new UsersPageViewModel { Saved = saved, CompanyId = User.GetCompanyId() ?? 0 }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateUser(UsersPageViewModel form)
    {
        if (User.GetUserId() is not int actorId) return Challenge();
        var (user, errors) = await _admin.CreateUserAsync(actorId, new NewUserForm(
            form.Username, form.DisplayName, form.Password, form.ConfirmPassword, form.CompanyId, form.RoleId));
        if (user is null) return await Again(actorId, form, "user", errors);
        return RedirectToAction(nameof(Index), new { saved = $"Account {user.Username} created." });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateRole(UsersPageViewModel form)
    {
        if (User.GetUserId() is not int actorId) return Challenge();
        var (role, error) = await _admin.CreateRoleAsync(actorId, form.RoleName, form.BasedOn);
        if (role is null) return await Again(actorId, form, "role", new[] { error! });
        return RedirectToAction(nameof(Index), new { saved = $"Role {role.Name} added, with the rights of {role.BasedOn}." });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Assign(UsersPageViewModel form)
    {
        if (User.GetUserId() is not int actorId) return Challenge();
        var (assignment, error) = await _admin.AssignAsync(actorId, form.UserId, form.CompanyId, form.RoleId);
        if (assignment is null) return await Again(actorId, form, "assign", new[] { error! });
        return RedirectToAction(nameof(Index), new { saved = "Role saved." });
    }

    private async Task<IActionResult> Again(int actorId, UsersPageViewModel form, string section, IEnumerable<string> errors)
    {
        ModelState.Clear();
        form.Section = section;
        form.Errors = errors.ToList();
        form.Password = form.ConfirmPassword = null;      // never sent back to the browser
        return View("Index", await Fill(actorId, form));
    }

    private async Task<UsersPageViewModel> Fill(int actorId, UsersPageViewModel vm)
    {
        vm.Assignments = await _admin.AssignmentsAsync(actorId);
        vm.Users = await _admin.UsersAsync(actorId);
        vm.Companies = await _admin.CompaniesAdministeredByAsync(actorId);
        vm.Roles = await _admin.RolesAsync();
        return vm;
    }
}
