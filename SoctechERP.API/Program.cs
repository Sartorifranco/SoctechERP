using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization; // <--- NECESARIO PARA TRADUCIR ENUMS
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Data;
using SoctechERP.API.Security;
using SoctechERP.API.Services;

// Configuración para fechas (PostgreSQL)
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

// 1. Configurar la conexión a PostgreSQL
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));

// 2. CONFIGURACIÓN DE CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("PermitirTodo", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

// 3. SEGURIDAD JWT
// La clave se toma de la configuración (Jwt:Key, p. ej. variable de entorno Jwt__Key).
// Sin ella se genera una clave aleatoria por proceso: los tokens dejan de valer al reiniciar.
var configuredKey = builder.Configuration["Jwt:Key"];
byte[] key;
if (string.IsNullOrWhiteSpace(configuredKey))
{
    key = RandomNumberGenerator.GetBytes(64);
    Console.WriteLine("--> Jwt:Key no configurada. Se usa una clave aleatoria; las sesiones se invalidan al reiniciar.");
}
else
{
    key = Encoding.UTF8.GetBytes(configuredKey);
    if (key.Length < 32)
        throw new InvalidOperationException("Jwt:Key debe tener al menos 32 bytes.");
}
builder.Services.AddSingleton(new JwtSigningKey(key));

builder.Services.AddAuthentication(x =>
{
    x.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    x.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(x =>
{
    x.RequireHttpsMetadata = false;
    x.SaveToken = true;
    x.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

// Todo endpoint exige un usuario autenticado y existente salvo que declare [AllowAnonymous].
builder.Services.AddAuthorization(options =>
{
    var authenticatedUser = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .AddRequirements(new KnownUserRequirement())
        .Build();
    options.DefaultPolicy = authenticatedUser;
    options.FallbackPolicy = authenticatedUser;
});
builder.Services.AddScoped<IAuthorizationHandler, PermissionHandler>();

// 4. CONFIGURACIÓN JSON (AQUÍ ESTÁ LA SOLUCIÓN)
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Esto permite leer "Purchase" o "Transfer" como texto
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// INYECCIÓN DE DEPENDENCIAS
builder.Services.AddScoped<AiAssistant>();
builder.Services.AddScoped<AiInvoiceScanner>();
builder.Services.AddScoped<LogisticsService>();
builder.Services.AddScoped<PurchaseValidationService>();
builder.Services.AddScoped<ProjectsService>();

var app = builder.Build();

// 5. AUTO-MIGRACIÓN
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var context = services.GetRequiredService<AppDbContext>();
        context.Database.Migrate();
        Console.WriteLine("--> Base de datos migrada exitosamente.");
    }
    catch (Exception ex)
    {
        Console.WriteLine("--> Error migrando la DB: " + ex.Message);
    }
}

// 6. Swagger
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("PermitirTodo");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();