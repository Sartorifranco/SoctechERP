using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Services;

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private const string UserAdminModuleCode = "ADMIN_USERS";

        // Serializes the "is this the first user?" check with the insert, so concurrent anonymous
        // requests cannot each create an account while the user table is empty.
        private static readonly SemaphoreSlim RegistrationLock = new(1, 1);

        private readonly AppDbContext _context;
        private readonly IConfiguration _config;
        private readonly JwtSigningKey _jwtSigningKey;

        public AuthController(AppDbContext context, IConfiguration config, JwtSigningKey jwtSigningKey)
        {
            _context = context;
            _config = config;
            _jwtSigningKey = jwtSigningKey;
        }

        // --- LOGIN: Devuelve Token + Lista de Permisos ---
        [HttpPost("login")]
        public async Task<IActionResult> Login(LoginDto request)
        {
            // 1. Buscar usuario
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Username == request.Username);
            
            // 2. Validar
            if (user == null || user.Password != request.Password)
            {
                return Unauthorized("Usuario o contraseña incorrectos.");
            }

            // --- 3. LOGICA ENTERPRISE: OBTENER PERMISOS ---
            List<string> allowedModules = new List<string>();

            if (user.Role == "SuperAdmin") 
            {
                // Si es SuperAdmin, le damos TODOS los códigos de módulos existentes
                allowedModules = await _context.SystemModules.Select(m => m.Code).ToListAsync();
            }
            else 
            {
                // Si es un usuario normal, buscamos en la tabla intermedia
                allowedModules = await _context.UserPermissions
                    .Where(p => p.UserId == user.Id && p.IsEnabled == true)
                    .Join(_context.SystemModules,
                          perm => perm.ModuleId,
                          mod => mod.Id,
                          (perm, mod) => mod.Code) // Seleccionamos solo el Código (ej: "SALES")
                    .ToListAsync();
            }

            // 4. Generar Token JWT
            var tokenHandler = new JwtSecurityTokenHandler();

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.Name, user.Username),
                    new Claim(ClaimTypes.Role, user.Role),
                    new Claim("Id", user.Id.ToString())
                }),
                Expires = DateTime.UtcNow.AddDays(7),
                SigningCredentials = new SigningCredentials(_jwtSigningKey.Key, SecurityAlgorithms.HmacSha256Signature)
            };

            var token = tokenHandler.CreateToken(tokenDescriptor);
            var tokenString = tokenHandler.WriteToken(token);

            // 5. RETORNO ENRIQUECIDO
            return Ok(new { 
                Token = tokenString, 
                User = user.Username,
                Role = user.Role,
                Permissions = allowedModules 
            });
        }

        // --- REGISTRO ---
        // Anónimo solo mientras no existe ningún usuario (alta del primer administrador).
        // Después, solo un SuperAdmin o un usuario con el módulo ADMIN_USERS puede crear usuarios.
        [HttpPost("register")]
        public async Task<IActionResult> Register(User user)
        {
            await RegistrationLock.WaitAsync();
            try
            {
                var isFirstUser = !await _context.Users.AnyAsync();
                if (!isFirstUser && !await CallerCanManageUsersAsync())
                {
                    return HttpContext.User.Identity?.IsAuthenticated == true ? Forbid() : Unauthorized();
                }

                if (await _context.Users.AnyAsync(u => u.Username == user.Username))
                    return BadRequest("El usuario ya existe.");

                _context.Users.Add(user);
                await _context.SaveChangesAsync();
                return Ok(user);
            }
            finally
            {
                RegistrationLock.Release();
            }
        }

        private async Task<bool> CallerCanManageUsersAsync()
        {
            if (!Guid.TryParse(HttpContext.User.FindFirst("Id")?.Value, out var callerId))
                return false;

            var caller = await _context.Users.FirstOrDefaultAsync(u => u.Id == callerId);
            if (caller == null)
                return false;

            if (caller.Role == "SuperAdmin")
                return true;

            return await _context.UserPermissions
                .Where(p => p.UserId == callerId && p.IsEnabled)
                .Join(_context.SystemModules, perm => perm.ModuleId, mod => mod.Id, (perm, mod) => mod.Code)
                .AnyAsync(code => code == UserAdminModuleCode);
        }
        
        // --- UTILIDADES PARA EL FRONTEND ---

        // Listar módulos disponibles (Para armar los checks)
        [HttpGet("modules")]
        public async Task<IActionResult> GetModules()
        {
            return Ok(await _context.SystemModules.ToListAsync());
        }

        // --- GESTIÓN DE USUARIOS (NUEVO) ---

        // 1. Listar todos los usuarios
        [HttpGet("users")]
        public async Task<IActionResult> GetAllUsers()
        {
            var users = await _context.Users
                .Select(u => new { u.Id, u.Username, u.Role }) // No devolvemos la password por seguridad
                .ToListAsync();
            return Ok(users);
        }

        // 2. Obtener permisos de un usuario específico (IDs de módulos habilitados)
        [HttpGet("permissions/{userId}")]
        public async Task<IActionResult> GetUserPermissions(Guid userId)
        {
            var permissionIds = await _context.UserPermissions
                .Where(p => p.UserId == userId && p.IsEnabled)
                .Select(p => p.ModuleId)
                .ToListAsync();
            return Ok(permissionIds);
        }

        // 3. Guardar/Actualizar permisos de un usuario
        [HttpPost("permissions/{userId}")]
        public async Task<IActionResult> UpdatePermissions(Guid userId, [FromBody] List<Guid> moduleIds)
        {
            // Borramos permisos anteriores
            var existing = _context.UserPermissions.Where(p => p.UserId == userId);
            _context.UserPermissions.RemoveRange(existing);

            // Insertamos los nuevos
            foreach (var modId in moduleIds)
            {
                _context.UserPermissions.Add(new UserPermission
                {
                    UserId = userId,
                    ModuleId = modId,
                    IsEnabled = true
                });
            }

            await _context.SaveChangesAsync();
            return Ok("Permisos actualizados correctamente");
        }
    }
}