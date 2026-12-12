using System.Security.Claims;

namespace SoctechERP.API.Services
{
    // Productos "Clase A" (RequiresConsumptionControl) solo pueden salir del depósito
    // con un Supervisor autenticado. Cualquier aprobador enviado por el cliente se ignora.
    public static class ConsumptionControl
    {
        public const string SupervisorRole = "Supervisor";

        public static bool IsSupervisor(ClaimsPrincipal? user) =>
            user?.Identity?.IsAuthenticated == true && user.IsInRole(SupervisorRole);

        public static Guid? SupervisorId(ClaimsPrincipal? user)
        {
            if (!IsSupervisor(user)) return null;
            return Guid.TryParse(user!.FindFirst("Id")?.Value, out var id) ? id : null;
        }

        public static string RejectionMessage(string productName) =>
            $"El producto {productName} requiere autorización de Supervisor (Clase A).";
    }
}
