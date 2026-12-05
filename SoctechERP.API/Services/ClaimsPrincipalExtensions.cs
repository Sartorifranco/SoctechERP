using System.Security.Claims;

namespace SoctechERP.API.Services
{
    public static class ClaimsPrincipalExtensions
    {
        // Audit fields (ReceivedBy, CreatedBy, ResolvedBy, RequestedBy...) must come only from here,
        // never from the request body.
        public static bool TryGetAccountId(this ClaimsPrincipal principal, out Guid accountId)
        {
            accountId = Guid.Empty;
            if (principal.Identity?.IsAuthenticated != true) return false;

            var value = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out accountId) && accountId != Guid.Empty;
        }
    }
}
