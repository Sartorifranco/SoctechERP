using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;

namespace SoctechERP.API.Security
{
    public class TreasuryAccessRequirement : IAuthorizationRequirement { }

    // Permisos y rol se leen de la base en cada request: el token dura 7 días y no
    // debe seguir habilitando la caja a un usuario al que ya se le quitó el acceso.
    public class TreasuryAccessHandler : AuthorizationHandler<TreasuryAccessRequirement>
    {
        public const string PolicyName = "TreasuryAccess";
        public const string ModuleCode = "TREASURY";
        public const string SuperAdminRole = "SuperAdmin";

        private readonly AppDbContext _context;

        public TreasuryAccessHandler(AppDbContext context)
        {
            _context = context;
        }

        protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TreasuryAccessRequirement requirement)
        {
            if (!Guid.TryParse(context.User.FindFirst("Id")?.Value, out var userId)) return;

            var role = await _context.Users
                .Where(u => u.Id == userId)
                .Select(u => u.Role)
                .FirstOrDefaultAsync();
            if (role == null) return;

            var allowed = role == SuperAdminRole || await _context.UserPermissions
                .Where(p => p.UserId == userId && p.IsEnabled)
                .Join(_context.SystemModules, p => p.ModuleId, m => m.Id, (p, m) => m.Code)
                .AnyAsync(code => code == ModuleCode);

            if (allowed) context.Succeed(requirement);
        }
    }
}
