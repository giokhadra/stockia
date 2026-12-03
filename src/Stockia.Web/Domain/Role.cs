namespace Stockia.Web.Domain;

/// <summary>SR-20: a role a user holds in a company. The four built-in roles (Administrator, Chief accountant,
/// Accountant, Viewer) have BasedOn null. A role an administrator adds (such as "Cashier") names the built-in role
/// whose rights it has in BasedOn, so every page check keeps working with the four built-in names.</summary>
public class Role
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? BasedOn { get; set; }

    public bool IsBuiltIn => BasedOn is null;

    /// <summary>The built-in role whose rights this role has.</summary>
    public string Rights => BasedOn ?? Name;
}
