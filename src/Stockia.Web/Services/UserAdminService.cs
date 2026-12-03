using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;

namespace Stockia.Web.Services;

/// <summary>What the administrator types to create an account.</summary>
public record NewUserForm(string? Username, string? DisplayName, string? Password, string? ConfirmPassword,
    int CompanyId, int RoleId);

/// <summary>A role with the number of people who hold it.</summary>
public record RoleInUse(Role Role, int People);

/// <summary>Administration (SR-20, SR-33): an administrator creates user accounts and gives them a role in a company they
/// administer, and adds roles of their own ("Cashier", "External auditor"), each with the rights of one built-in role.
/// Every method takes the signed-in user (the actor) and checks that they are an administrator of that company; a role
/// added on top of Administrator counts as one.</summary>
public partial class UserAdminService
{
    public const int PasswordMinLength = 8;
    public const int RoleNameMaxLength = 30;

    private readonly StockiaDbContext _db;
    private readonly IPasswordHasher _hasher;

    public UserAdminService(StockiaDbContext db, IPasswordHasher hasher)
    {
        _db = db;
        _hasher = hasher;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{3,50}$")]
    private static partial Regex UsernamePattern();

    /// <summary>The companies where the actor is an administrator: the only ones they may add people to.</summary>
    public Task<List<Company>> CompaniesAdministeredByAsync(int actorId) =>
        (from a in _db.Assignments
         join r in _db.Roles on a.RoleId equals r.Id
         join c in _db.Companies on a.CompanyId equals c.Id
         where a.UserId == actorId && (r.BasedOn ?? r.Name) == CompanyRoles.Administrator
         orderby c.Name
         select c).ToListAsync();

    private Task<bool> AdministersAsync(int actorId, int companyId) =>
        (from a in _db.Assignments
         join r in _db.Roles on a.RoleId equals r.Id
         where a.UserId == actorId && a.CompanyId == companyId && (r.BasedOn ?? r.Name) == CompanyRoles.Administrator
         select a).AnyAsync();

    private Task<bool> AdministersAnyAsync(int actorId) =>
        (from a in _db.Assignments
         join r in _db.Roles on a.RoleId equals r.Id
         where a.UserId == actorId && (r.BasedOn ?? r.Name) == CompanyRoles.Administrator
         select a).AnyAsync();

    /// <summary>The roles, the built-in ones first, with how many people hold each.</summary>
    public async Task<List<RoleInUse>> RolesAsync()
    {
        var roles = await _db.Roles.AsNoTracking().ToListAsync();
        var counts = await _db.Assignments.GroupBy(a => a.RoleId).Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N);
        return roles
            .OrderBy(r => r.IsBuiltIn ? Array.IndexOf(CompanyRoles.BuiltIn, r.Name) : int.MaxValue)
            .ThenBy(r => r.Name)
            .Select(r => new RoleInUse(r, counts.GetValueOrDefault(r.Id)))
            .ToList();
    }

    /// <summary>The people of the companies the actor administers, with their role in each.</summary>
    public async Task<List<Assignment>> AssignmentsAsync(int actorId)
    {
        var companyIds = (await CompaniesAdministeredByAsync(actorId)).Select(c => c.Id).ToList();
        return await _db.Assignments.Include(a => a.User).Include(a => a.Company).Include(a => a.Role)
            .Where(a => companyIds.Contains(a.CompanyId))
            .OrderBy(a => a.Company!.Name).ThenBy(a => a.User!.DisplayName).ToListAsync();
    }

    /// <summary>Everyone the actor may give a role to: the people already in one of their companies.</summary>
    public async Task<List<AppUser>> UsersAsync(int actorId)
    {
        var companyIds = (await CompaniesAdministeredByAsync(actorId)).Select(c => c.Id).ToList();
        return await _db.AppUsers
            .Where(u => _db.Assignments.Any(a => a.UserId == u.Id && companyIds.Contains(a.CompanyId)))
            .OrderBy(u => u.DisplayName).ToListAsync();
    }

    /// <summary>Creates an account and gives it a role in one of the actor's companies. The password is stored only as
    /// a bcrypt hash (SR-34).</summary>
    public async Task<(AppUser? User, IReadOnlyList<string> Errors)> CreateUserAsync(int actorId, NewUserForm form)
    {
        if (!await AdministersAnyAsync(actorId))
            return (null, new[] { "Only an administrator can create accounts." });

        var errors = new List<string>();
        var username = form.Username?.Trim() ?? "";
        var displayName = form.DisplayName?.Trim() ?? "";
        var password = form.Password ?? "";

        if (!UsernamePattern().IsMatch(username))
            errors.Add("Username: 3 to 50 letters, digits, dots, dashes or underscores, no spaces.");
        else if (await _db.AppUsers.AnyAsync(u => u.Username.ToLower() == username.ToLower()))
            errors.Add($"The username {username} is already taken.");

        if (displayName.Length == 0) errors.Add("Enter the person's full name.");
        else if (displayName.Length > 150) errors.Add("The full name can have at most 150 characters.");

        if (password.Length < PasswordMinLength || !password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            errors.Add($"Password: at least {PasswordMinLength} characters, with at least one letter and one digit.");
        else if (password != form.ConfirmPassword)
            errors.Add("The two passwords do not match.");

        if (!await AdministersAsync(actorId, form.CompanyId))
            errors.Add("Choose a company you administer.");
        if (!await _db.Roles.AnyAsync(r => r.Id == form.RoleId))
            errors.Add("Choose a role from the list.");

        if (errors.Count > 0) return (null, errors);

        var user = new AppUser
        {
            CompanyId = form.CompanyId,
            Username = username,
            DisplayName = displayName,
            PasswordHash = _hasher.Hash(password)
        };
        _db.AppUsers.Add(user);
        _db.Assignments.Add(new Assignment { User = user, CompanyId = form.CompanyId, RoleId = form.RoleId });
        await _db.SaveChangesAsync();
        return (user, Array.Empty<string>());
    }

    /// <summary>Adds a role with the rights of one of the four built-in roles.</summary>
    public async Task<(Role? Role, string? Error)> CreateRoleAsync(int actorId, string? name, string? basedOn)
    {
        if (!await AdministersAnyAsync(actorId)) return (null, "Only an administrator can add roles.");

        var roleName = name?.Trim() ?? "";
        if (roleName.Length == 0) return (null, "Enter a name for the role.");
        if (roleName.Length > RoleNameMaxLength) return (null, $"A role name can have at most {RoleNameMaxLength} characters.");
        var rights = CompanyRoles.BuiltIn.FirstOrDefault(r => r == basedOn);
        if (rights is null) return (null, "Choose which built-in role's rights it has.");
        if (await _db.Roles.AnyAsync(r => r.Name.ToLower() == roleName.ToLower()))
            return (null, $"The role {roleName} already exists.");

        var role = new Role { Name = roleName, BasedOn = rights };
        _db.Roles.Add(role);
        await _db.SaveChangesAsync();
        return (role, null);
    }

    /// <summary>Gives an existing person a role in one of the actor's companies, or changes the role they have there.</summary>
    public async Task<(Assignment? Assignment, string? Error)> AssignAsync(int actorId, int userId, int companyId, int roleId)
    {
        if (!await AdministersAsync(actorId, companyId)) return (null, "Choose a company you administer.");
        if (!await _db.AppUsers.AnyAsync(u => u.Id == userId)) return (null, "Choose an existing user.");
        if (!await _db.Roles.AnyAsync(r => r.Id == roleId)) return (null, "Choose a role from the list.");

        var existing = await _db.Assignments.FindAsync(userId, companyId);
        if (existing is not null) existing.RoleId = roleId;
        else
        {
            existing = new Assignment { UserId = userId, CompanyId = companyId, RoleId = roleId };
            _db.Assignments.Add(existing);
        }
        await _db.SaveChangesAsync();
        return (existing, null);
    }
}
