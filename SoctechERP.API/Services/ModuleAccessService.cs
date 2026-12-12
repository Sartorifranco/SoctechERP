using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;

namespace SoctechERP.API.Services
{
    public static class ModuleCodes
    {
        public const string StockIn = "STOCK_IN";
        public const string StockOut = "STOCK_OUT";
        public const string PurchaseOrders = "PURCHASE_ORDERS";
    }

    // Role and permissions are read from the database on every call (not from the token),
    // so a revoked module or demoted role takes effect for tokens that were already issued.
    public class ModuleAccessService
    {
        private readonly AppDbContext _context;

        public ModuleAccessService(AppDbContext context)
        {
            _context = context;
        }

        public async Task<bool> HasAnyModuleAsync(ClaimsPrincipal principal, params string[] moduleCodes)
        {
            if (principal.Identity?.IsAuthenticated != true) return false;
            if (!Guid.TryParse(principal.FindFirst("Id")?.Value, out var userId)) return false;

            var role = await _context.Users
                .Where(u => u.Id == userId)
                .Select(u => u.Role)
                .FirstOrDefaultAsync();
            if (role == null) return false;
            if (role == "SuperAdmin") return true;

            return await _context.UserPermissions
                .Where(p => p.UserId == userId && p.IsEnabled)
                .Join(_context.SystemModules, p => p.ModuleId, m => m.Id, (p, m) => m.Code)
                .AnyAsync(code => moduleCodes.Contains(code));
        }
    }
}
