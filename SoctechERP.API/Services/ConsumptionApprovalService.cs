using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;

namespace SoctechERP.API.Services
{
    // Productos Clase A (RequiresConsumptionControl) solo salen con un Supervisor autenticado.
    // El aprobador se obtiene del token y se verifica contra la base; nunca del cuerpo de la petición.
    public class ConsumptionApprovalService
    {
        public const string SupervisorRole = "SuperAdmin";

        private readonly AppDbContext _context;

        public ConsumptionApprovalService(AppDbContext context)
        {
            _context = context;
        }

        public static Guid? GetUserId(ClaimsPrincipal principal)
        {
            if (principal.Identity?.IsAuthenticated != true) return null;
            return Guid.TryParse(principal.FindFirst("Id")?.Value, out var userId) ? userId : null;
        }

        // Devuelve el Id del usuario autenticado si es Supervisor; null en cualquier otro caso.
        public async Task<Guid?> ResolveApproverAsync(ClaimsPrincipal principal)
        {
            var userId = GetUserId(principal);
            if (userId == null) return null;

            var isSupervisor = await _context.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == userId.Value && u.Role == SupervisorRole);

            return isSupervisor ? userId : null;
        }

        public static string MissingApprovalMessage(string productName) =>
            $"El producto {productName} requiere autorización de Supervisor (Clase A).";
    }
}
