using System.Linq.Expressions;

namespace QuestionsHub.Blazor.Domain;

/// <summary>
/// Who is asking for packages, and the rules of what they get:
/// <list type="bullet">
/// <item><see cref="GetListFilter"/>: what lists and search show;</item>
/// <item><see cref="GetViewFilter"/> and <see cref="CanViewPackage"/>: what opens by a direct link;</item>
/// <item><see cref="GetEditFilter"/> and <see cref="CanEditPackage"/>: what the user may edit, export and give an agent.</item>
/// </list>
/// Which place follows which rule: docs/AUTHENTICATION.md, "Package Access Control".
/// </summary>
/// <param name="IsAdmin">Whether the user has the Admin role</param>
/// <param name="IsEditor">Whether the user has the Editor role</param>
/// <param name="HasVerifiedEmail">Whether the user has a verified email address</param>
/// <param name="UserId">The current user's ID (null if anonymous)</param>
public record PackageAccessContext(
    bool IsAdmin,
    bool IsEditor,
    bool HasVerifiedEmail,
    string? UserId)
{
    /// <summary>A visitor who is not signed in; the public API answers every application as one.</summary>
    public static PackageAccessContext Anonymous { get; } = new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: false, UserId: null);

    /// <summary>
    /// The access levels open to this user in packages that are not their own. It says nothing about the status: the
    /// filters below add it. The search reads it as well, since its SQL can't take an expression.
    /// </summary>
    internal IReadOnlyList<PackageAccessLevel> OpenLevels
    {
        get
        {
            List<PackageAccessLevel> levels = [PackageAccessLevel.All];
            if (HasVerifiedEmail || IsAdmin)
                levels.Add(PackageAccessLevel.RegisteredOnly);
            if (IsEditor || IsAdmin)
                levels.Add(PackageAccessLevel.EditorsOnly);
            return levels;
        }
    }

    /// <summary>
    /// What lists, search and author profiles show, for EF Core queries: published packages whose access level is open to
    /// the user, and the user's own published ones. An admin sees no drafts and no archived packages there either.
    /// The SQL of <c>SearchService</c> repeats this rule.
    /// </summary>
    public Expression<Func<Package, bool>> GetListFilter()
    {
        var (ownerId, levels) = (OwnerIdOfOwnPackages, OpenLevels);

        return p => p.Status == PackageStatus.Published &&
                    ((ownerId != null && p.OwnerId == ownerId) || levels.Contains(p.AccessLevel));
    }

    /// <summary>
    /// What the user may open by a direct link, for EF Core queries: published and archived packages whose access level is
    /// open to them, and their own packages, drafts included. An admin may open everything.
    /// </summary>
    public Expression<Func<Package, bool>> GetViewFilter()
    {
        if (IsAdmin)
            return p => true;

        var (ownerId, levels) = (OwnerIdOfOwnPackages, OpenLevels);

        return p => (ownerId != null && p.OwnerId == ownerId) ||
                    (p.Status != PackageStatus.Draft && levels.Contains(p.AccessLevel));
    }

    /// <summary>
    /// <see cref="GetViewFilter"/> for one loaded package. It runs the filter itself, so that the rule stands in one place;
    /// for many packages use the filter in the query.
    /// </summary>
    public bool CanViewPackage(Package package) => GetViewFilter().Compile(preferInterpretation: true)(package);

    /// <summary>
    /// What the user may edit, for EF Core queries: an admin every package, an editor their own. The status and the access
    /// level don't matter. Without a user id nothing, whatever the roles.
    /// </summary>
    public Expression<Func<Package, bool>> GetEditFilter()
    {
        var ownerId = OwnerIdOfOwnPackages;
        if (ownerId == null || !(IsAdmin || IsEditor))
            return p => false;

        if (IsAdmin)
            return p => true;

        return p => p.OwnerId == ownerId;
    }

    /// <summary><see cref="GetEditFilter"/> for one loaded package, run like the filter of <see cref="CanViewPackage"/>.</summary>
    public bool CanEditPackage(Package package) => GetEditFilter().Compile(preferInterpretation: true)(package);

    /// <summary>Null for an anonymous visitor: nobody owns the packages without an owner.</summary>
    private string? OwnerIdOfOwnPackages => string.IsNullOrEmpty(UserId) ? null : UserId;
}
