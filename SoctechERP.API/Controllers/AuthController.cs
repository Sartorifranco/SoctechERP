using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Security;

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RequireSuperAdmin]
    public class AuthController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _config;
        private readonly JwtSigningKey _signingKey;

        public AuthController(AppDbContext context, IConfiguration config, JwtSigningKey signingKey)
        {
            _context = context;
            _config = config;
            _signingKey = signingKey;
        }

        // --- LOGIN: Devuelve Token + Lista de Permisos ---
        [AllowAnonymous]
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
            // SuperAdmin recibe todos los códigos; el resto, los de la tabla intermedia.
            // El servidor aplica estos mismos códigos en cada controlador.
            List<string> allowedModules = await UserAccess.ModuleCodesAsync(_context, user.Id, user.Role);

            // 4. Generar Token JWT
            var tokenHandler = new JwtSecurityTokenHandler();
            var key = _signingKey.Key;

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.Name, user.Username),
                    new Claim(ClaimTypes.Role, user.Role),
                    new Claim(AppClaims.UserId, user.Id.ToString())
                }),
                Expires = DateTime.UtcNow.AddDays(7),
                SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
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

        // --- REGISTRO (SOLO SUPERADMIN) ---
        [HttpPost("register")]
        public async Task<IActionResult> Register(RegisterDto request)
        {
            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
                return BadRequest("Usuario y contraseña son obligatorios.");

            if (await _context.Users.AnyAsync(u => u.Username == request.Username))
                return BadRequest("El usuario ya existe.");

            var user = new User
            {
                Username = request.Username,
                Password = request.Password,
                Role = string.IsNullOrWhiteSpace(request.Role) ? Roles.User : request.Role.Trim()
            };

            _context.Users.Add(user);
            await _context.SaveChangesAsync();
            return Ok(new { user.Id, user.Username, user.Role });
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
            if (!await _context.Users.AnyAsync(u => u.Id == userId))
                return NotFound("Usuario no encontrado.");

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