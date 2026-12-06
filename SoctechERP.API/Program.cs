using System.Text;
using System.Text.Json.Serialization; // <--- NECESARIO PARA TRADUCIR ENUMS
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Data;
using SoctechERP.API.Services;

// Configuración para fechas (PostgreSQL)
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

// Cuerpo sin leer que Kestrel acepta por conexión (por defecto 1 MB): acota la memoria que retienen
// las subidas rechazadas o en espera en el limitador
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBufferSize = 64 * 1024);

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
var key = Encoding.ASCII.GetBytes("ESTA_ES_MI_CLAVE_SECRETA_SUPER_SEGURA_123456");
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

// 4. CONFIGURACIÓN JSON (AQUÍ ESTÁ LA SOLUCIÓN)
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Esto permite leer "Purchase" o "Transfer" como texto
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// IA: un único pool de conexiones hacia Gemini con timeout corto, y límites de uso
builder.Services.AddHttpClient(GeminiHttp.ClientName, client => client.Timeout = GeminiHttp.Timeout)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
    })
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = AiRateLimiting.Create();
});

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

// Rechaza cuerpos declarados demasiado grandes antes de leerlos o de esperar en la cola del limitador
app.Use(async (context, next) =>
{
    var maxBodySize = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
    if (maxBodySize != null && context.Request.ContentLength > maxBodySize)
    {
        // Sin este límite Kestrel intenta descartar el cuerpo completo al terminar la petición
        var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = maxBodySize;

        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.Headers.Connection = "close";
        await context.Response.CompleteAsync();

        // Kestrel cierra la conexión al terminar; si lo hace mientras el cliente sigue enviando, el cliente
        // recibe un reset y puede perder el 413. Se mantiene abierta un instante, sin leer el cuerpo.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
        return;
    }
    await next();
});

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();

app.Run();