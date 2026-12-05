using System.Security.Claims;

namespace SoctechERP.API.Services
{
    public static class ClaimsPrincipalExtensions
    {
        // AuthController.Login issues the account id as ClaimTypes.NameIdentifier; this is the only claim trusted as the acting user.
        public static bool TryGetUserId(this ClaimsPrincipal user, out Guid userId)
        {
            userId = Guid.Empty;
            var value = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out userId) && userId != Guid.Empty;
        }
    }
}
