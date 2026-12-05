using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace SoctechERP.API.Models
{
    public class User
    {
        [Key]
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Username { get; set; } = string.Empty; // Email o nombre
        [JsonIgnore]
        public string Password { get; set; } = string.Empty; // Hash generado por UserPasswords, nunca la contraseña en texto plano
        public string Role { get; set; } = "Admin";
    }

    public class LoginDto
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }

    public class RegisterDto
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string Role { get; set; } = "Admin";
    }
}