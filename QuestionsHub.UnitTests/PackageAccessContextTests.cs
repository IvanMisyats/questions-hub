using System.Linq.Expressions;
using System.Security.Claims;
using FluentAssertions;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Auth;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>
/// The access rules, written out: what lists show, what opens by a direct link, what the user may edit. That every page and
/// endpoint follows its rule is checked by <c>PackageVisibilityTests</c> of the integration tests.
/// </summary>
public class PackageAccessContextTests
{
    private static readonly PackageAccessContext Unverified = new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: false, "user");
    private static readonly PackageAccessContext Verified = new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: true, "user");
    private static readonly PackageAccessContext Editor = new(IsAdmin: false, IsEditor: true, HasVerifiedEmail: true, "user");
    private static readonly PackageAccessContext UnverifiedEditor = new(IsAdmin: false, IsEditor: true, HasVerifiedEmail: false, "user");
    private static readonly PackageAccessContext Admin = new(IsAdmin: true, IsEditor: false, HasVerifiedEmail: false, "user");

    /// <summary>
    /// The rules for the packages of others and for the user's own. A row has three groups, a draft, a published and an
    /// archived package, each open to all, to registered users and to editors.
    /// </summary>
    public static TheoryData<string, PackageAccessContext, bool, string, string, string> Rules => new()
    {
        // viewer, own packages?,                                       listed         viewable       editable
        { "anonymous", PackageAccessContext.Anonymous, false,           "--- +-- ---", "--- +-- +--", "--- --- ---" },
        { "verified user with an empty id", Verified with { UserId = "" }, false,
                                                                        "--- ++- ---", "--- ++- ++-", "--- --- ---" },
        { "unverified user", Unverified, false,                         "--- +-- ---", "--- +-- +--", "--- --- ---" },
        { "verified user", Verified, false,                             "--- ++- ---", "--- ++- ++-", "--- --- ---" },
        { "editor", Editor, false,                                      "--- +++ ---", "--- +++ +++", "--- --- ---" },
        { "editor without a verified e-mail", UnverifiedEditor, false,  "--- +-+ ---", "--- +-+ +-+", "--- --- ---" },
        { "admin", Admin, false,                                        "--- +++ ---", "+++ +++ +++", "+++ +++ +++" },

        { "unverified user", Unverified, true,                          "--- +++ ---", "+++ +++ +++", "--- --- ---" },
        { "verified user", Verified, true,                              "--- +++ ---", "+++ +++ +++", "--- --- ---" },
        { "editor", Editor, true,                                       "--- +++ ---", "+++ +++ +++", "+++ +++ +++" },
        { "editor without a verified e-mail", UnverifiedEditor, true,   "--- +++ ---", "+++ +++ +++", "+++ +++ +++" },
        { "admin", Admin, true,                                         "--- +++ ---", "+++ +++ +++", "+++ +++ +++" },
    };

    [Theory]
    [MemberData(nameof(Rules), DisableDiscoveryEnumeration = true)]
    public void Rules_ForEveryStatusAndAccessLevel(
        string viewer, PackageAccessContext access, bool own, string listed, string viewable, string editable)
    {
        // Nobody owns a package without an owner, a visitor without an id included
        foreach (var ownerId in own ? [access.UserId] : new[] { "somebody else", "", null })
        {
            var because = $"{viewer}, the owner is {(own ? "the user" : ownerId ?? "null")}";

            Row(ownerId, Compile(access.GetListFilter())).Should().Be(listed, because);
            Row(ownerId, Compile(access.GetViewFilter())).Should().Be(viewable, because);
            Row(ownerId, access.CanViewPackage).Should().Be(viewable, because);
            Row(ownerId, Compile(access.GetEditFilter())).Should().Be(editable, because);
            Row(ownerId, access.CanEditPackage).Should().Be(editable, because);
        }

        static Func<Package, bool> Compile(Expression<Func<Package, bool>> filter) => filter.Compile();
    }

    private static string Row(string? ownerId, Func<Package, bool> rule) =>
        string.Join(' ', Enum.GetValues<PackageStatus>().Select(status =>
            string.Concat(Enum.GetValues<PackageAccessLevel>().Select(level =>
                rule(new Package { Title = "Пакет", Status = status, AccessLevel = level, OwnerId = ownerId }) ? '+' : '-'))));

    [Theory]
    [InlineData("owner", false, true, true)]
    [InlineData("other", false, true, false)]
    [InlineData("other", true, false, true)]
    [InlineData("owner", false, false, false)] // the Editor role was taken away
    [InlineData(null, true, true, false)]
    [InlineData("", true, true, false)]
    public void CanEditPackage_AnAdminAny_AnEditorTheirOwn(string? userId, bool isAdmin, bool isEditor, bool expected)
    {
        var context = new PackageAccessContext(isAdmin, isEditor, HasVerifiedEmail: true, userId);
        var package = new Package { Title = "Пакет", OwnerId = "owner" };

        context.CanEditPackage(package).Should().Be(expected);
        context.GetEditFilter().Compile()(package).Should().Be(expected);
    }

    [Fact]
    public void CanEditPackage_APackageWithoutAnOwner_IsNobodysOwn()
    {
        var package = new Package { Title = "Пакет", OwnerId = null };

        new PackageAccessContext(IsAdmin: false, IsEditor: true, HasVerifiedEmail: true, UserId: null).CanEditPackage(package).Should().BeFalse();
        new PackageAccessContext(IsAdmin: false, IsEditor: true, HasVerifiedEmail: true, UserId: "editor").CanEditPackage(package).Should().BeFalse();
    }

    /// <summary>What controllers and the agent API read from the claims of a request.</summary>
    [Theory]
    [InlineData(null, "True", false, false, true)]
    [InlineData("User", "False", false, false, false)]
    [InlineData("User", null, false, false, false)] // a token of the agent API says nothing about the e-mail
    [InlineData("Editor", "True", false, true, true)]
    [InlineData("Admin", "True", true, false, true)]
    public void ToAccessContext_ReadsTheClaims(string? role, string? emailConfirmed, bool isAdmin, bool isEditor, bool hasVerifiedEmail)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user") };
        if (role != null)
            claims.Add(new Claim(ClaimTypes.Role, role));
        if (emailConfirmed != null)
            claims.Add(new Claim(CustomUserClaimsPrincipalFactory.EmailConfirmedClaim, emailConfirmed));
        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));

        user.ToAccessContext().Should().Be(new PackageAccessContext(isAdmin, isEditor, hasVerifiedEmail, "user"));
        user.CanEditPackage(new Package { Title = "Пакет", OwnerId = "user" }).Should().Be(isAdmin || isEditor);
        user.CanEditPackage(new Package { Title = "Пакет", OwnerId = "other" }).Should().Be(isAdmin);
        new ClaimsPrincipal(new ClaimsIdentity()).ToAccessContext().Should().Be(PackageAccessContext.Anonymous);
    }
}
