using System.Security.Claims;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Auth;

namespace QuestionsHub.Blazor.Controllers;

/// <summary>
/// Extension methods for ClaimsPrincipal to handle user identity and package access control.
/// The rules themselves are in <see cref="PackageAccessContext"/>.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    extension(ClaimsPrincipal user)
    {
        /// <summary>
        /// Gets the user ID from the claims principal.
        /// </summary>
        public string? GetUserId()
        {
            return user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }

        /// <summary>
        /// Creates a PackageAccessContext from the claims principal.
        /// Uses the EmailConfirmed claim added by CustomUserClaimsPrincipalFactory.
        /// </summary>
        public PackageAccessContext ToAccessContext()
        {
            var emailConfirmedClaim = user.FindFirst(CustomUserClaimsPrincipalFactory.EmailConfirmedClaim)?.Value;
            var hasVerifiedEmail = bool.TryParse(emailConfirmedClaim, out var confirmed) && confirmed;

            return new PackageAccessContext(
                IsAdmin: user.IsInRole("Admin"),
                IsEditor: user.IsInRole("Editor"),
                HasVerifiedEmail: hasVerifiedEmail,
                UserId: user.GetUserId()
            );
        }

        /// <summary>
        /// <see cref="PackageAccessContext.CanEditPackage"/> for the user of a request. The export and the agent API ask it as
        /// well: they give out the whole package.
        /// </summary>
        public bool CanEditPackage(Package package) => user.ToAccessContext().CanEditPackage(package);
    }
}

