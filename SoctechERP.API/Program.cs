using System.Text.Json.Serialization; // <--- NECESARIO PARA TRADUCIR ENUMS
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SoctechERP.API.Data;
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
// La clave de firma se lee de configuración (variable de entorno Jwt__SigningKey, user-secrets o un vault).
builder.Services.AddOptions<JwtSettings>()
    .Bind(builder.Configuration.GetSection(JwtSettings.SectionName))
    .Validate(settings => settings.IsValid(out _),
        "Configuración JWT inválida: Jwt:SigningKey (mín. 32 bytes, desde un secreto), Jwt:Issuer, Jwt:Audience y Jwt:TokenLifetimeMinutes (1-60) son obligatorios.")
    .ValidateOnStart();

builder.Services.AddAuthentication(x =>
{
    x.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    x.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer();

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtSettings>>((x, jwt) =>
    {
        x.RequireHttpsMetadata = false;
        x.SaveToken = true;
        x.TokenValidationParameters = jwt.Value.CreateValidationParameters();    });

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