using System.Security.Claims;

namespace SoctechERP.API.Security
{
    public static class ClaimsPrincipalExtensions
    {
        // Login escribe el ID del usuario en el claim "Id".
        public static Guid? GetUserId(this ClaimsPrincipal? principal)
        {
            var raw = principal?.FindFirst("Id")?.Value
                      ?? principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }
}
