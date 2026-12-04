using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;

namespace SoctechERP.API.Security
{
    public static class Roles
    {
        public const string SuperAdmin = "SuperAdmin";
        public const string User = "User";
    }

    public static class Modules
    {
        public const string Dashboard = "DASHBOARD";
        public const string StockIn = "STOCK_IN";
        public const string StockOut = "STOCK_OUT";
        public const string Projects = "PROJECTS";
        public const string Hr = "HR";
        public const string Treasury = "TREASURY";
        public const string PurchaseOrders = "PURCHASE_ORDERS";
        public const string Sales = "SALES";
        public const string AdminUsers = "ADMIN_USERS";
    }

    public static class AppClaims
    {
        public const string UserId = "Id";
    }

    public sealed class KnownUserRequirement : IAuthorizationRequirement
    {
    }

    public sealed class SuperAdminRequirement : IAuthorizationRequirement
    {
    }

    public sealed class ModuleRequirement : IAuthorizationRequirement
    {
        public ModuleRequirement(params string[] anyOf) => AnyOf = anyOf;

        public IReadOnlyList<string> AnyOf { get; }
    }

    /// <summary>Requires the caller to hold at least one of the listed module codes (SuperAdmin holds all).</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public sealed class RequireModuleAttribute : AuthorizeAttribute, IAuthorizationRequirementData
    {
        private readonly string[] _anyOf;

        public RequireModuleAttribute(params string[] anyOf) => _anyOf = anyOf;

        public IEnumerable<IAuthorizationRequirement> GetRequirements()
        {
            yield return new ModuleRequirement(_anyOf);
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class RequireSuperAdminAttribute : AuthorizeAttribute, IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements()
        {
            yield return new SuperAdminRequirement();
        }
    }

    public static class UserAccess
    {
        /// <summary>Module codes the login response advertises and the server enforces for this user.</summary>
        public static Task<List<string>> ModuleCodesAsync(AppDbContext context, Guid userId, string role)
        {
            if (role == Roles.SuperAdmin)
                return context.SystemModules.Select(m => m.Code).ToListAsync();

            return context.UserPermissions
                .Where(p => p.UserId == userId && p.IsEnabled)
                .Join(context.SystemModules,
                      perm => perm.ModuleId,
                      mod => mod.Id,
                      (perm, mod) => mod.Code)
                .ToListAsync();
        }
    }

    /// <summary>
    /// Resolves role and module access from the database on every request, so a token
    /// only identifies the user and never carries its own privileges.
    /// </summary>
    public sealed class PermissionHandler : IAuthorizationHandler
    {
        private readonly AppDbContext _context;

        public PermissionHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task HandleAsync(AuthorizationHandlerContext context)
        {
            var pending = context.PendingRequirements
                .Where(r => r is KnownUserRequirement or SuperAdminRequirement or ModuleRequirement)
                .ToList();
            if (pending.Count == 0)
                return;

            if (context.User.Identity?.IsAuthenticated != true)
                return;
            if (!Guid.TryParse(context.User.FindFirst(AppClaims.UserId)?.Value, out var userId))
                return;

            var role = await _context.Users
                .Where(u => u.Id == userId)
                .Select(u => u.Role)
                .FirstOrDefaultAsync();
            if (role == null)
                return;

            HashSet<string>? modules = null;
            foreach (var requirement in pending)
            {
                switch (requirement)
                {
                    case KnownUserRequirement:
                        context.Succeed(requirement);
                        break;
                    case SuperAdminRequirement:
                        if (role == Roles.SuperAdmin)
                            context.Succeed(requirement);
                        break;
                    case ModuleRequirement moduleRequirement:
                        if (role == Roles.SuperAdmin)
                        {
                            context.Succeed(requirement);
                            break;
                        }
                        modules ??= (await UserAccess.ModuleCodesAsync(_context, userId, role)).ToHashSet(StringComparer.Ordinal);
                        if (moduleRequirement.AnyOf.Any(modules.Contains))
                            context.Succeed(requirement);
                        break;
                }
            }
        }
    }

    public sealed class JwtSigningKey
    {
        public JwtSigningKey(byte[] key) => Key = key;

        public byte[] Key { get; }
    }
}
