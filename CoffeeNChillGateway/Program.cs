using Azure.Data.Tables;
using CoffeeNChillGateway.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "CoffeeNChill Gateway", Version = "v1" });

    // .NET 10 OpenAPI Security Definition
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });

    // .NET 10 simplified requirement
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});

// ---------------------------------------------------------------------------
// HttpClient for the Azure Functions app.
// The controllers ask for the client called "Functions". The base address
// comes from FunctionsApi:BaseUrl (FunctionsApi__BaseUrl in docker-compose.yml).
// The Functions host serves its routes under /api/, so "orders/queue" becomes
// http://functions:80/api/orders/queue.
// ---------------------------------------------------------------------------
string functionsBaseUrl =
    builder.Configuration["FunctionsApi:BaseUrl"] ?? "http://localhost:7017";

builder.Services.AddHttpClient("Functions", client =>
{
    client.BaseAddress = new Uri(functionsBaseUrl.TrimEnd('/') + "/api/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

// ---------------------------------------------------------------------------
// JWT settings. Fail at startup with a clear message instead of a vague 500
// on the first login if the key is missing (for example JWT_KEY not set in .env).
// ---------------------------------------------------------------------------
string jwtKey = builder.Configuration["Jwt:Key"] ?? string.Empty;

if (jwtKey.Length < 32)
{
    throw new InvalidOperationException(
        "Jwt:Key is missing or shorter than 32 characters. " +
        "Set JWT_KEY in the .env file (see .env.example).");
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// Create the first Admin account (if configured) before serving requests.
SeedAdminAccount(app);

// Global exception handling middleware (returns clean JSON instead of raw stack traces).
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        var logger = context.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("GlobalExceptionMiddleware");

        logger.LogError(ex, "Unhandled exception on {Method} {Path}",
            context.Request.Method,
            context.Request.Path);

        if (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";

            string payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                error = "An unexpected error occurred while processing the request.",
                traceId = context.TraceIdentifier
            });

            await context.Response.WriteAsync(payload);
        }
    }
});

app.UseSwagger();
app.UseSwaggerUI();

// No UseHttpsRedirection: the container only speaks HTTP (port 8080) and
// the VPS is reached over http://<ip>:5000, so there is no HTTPS port to redirect to.

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

// ---------------------------------------------------------------------------
// Admin seeding. Public registration only creates Customers, so the first Admin
// has to come from configuration: Seed:AdminEmail and Seed:AdminPassword
// (ADMIN_EMAIL and ADMIN_PASSWORD in .env). If storage is unreachable the
// gateway still starts and just logs a warning.
// ---------------------------------------------------------------------------
static void SeedAdminAccount(WebApplication app)
{
    string? adminEmail = app.Configuration["Seed:AdminEmail"];
    string? adminPassword = app.Configuration["Seed:AdminPassword"];

    if (string.IsNullOrWhiteSpace(adminEmail) || string.IsNullOrWhiteSpace(adminPassword))
    {
        app.Logger.LogInformation(
            "Seed:AdminEmail / Seed:AdminPassword not set. Skipping admin seeding.");
        return;
    }

    if (adminPassword.Length < 8)
    {
        app.Logger.LogWarning(
            "Seed:AdminPassword must be at least 8 characters. Admin account not created.");
        return;
    }

    try
    {
        string? connectionString =
            app.Configuration.GetConnectionString("AzureStorage")
            ?? app.Configuration["AzureStorage:ConnectionString"];

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            app.Logger.LogWarning(
                "Azure Storage connection string is missing. Admin account not created.");
            return;
        }

        var usersTable = new TableClient(connectionString, "Users");
        usersTable.CreateIfNotExists();

        string normalizedEmail = adminEmail.Trim().ToLowerInvariant();

        bool alreadyExists = usersTable
            .Query<UserProfile>(u => u.RowKey == normalizedEmail)
            .Any();

        if (alreadyExists)
        {
            app.Logger.LogInformation(
                "Admin account {Email} already exists. Nothing to seed.", normalizedEmail);
            return;
        }

        usersTable.AddEntity(new UserProfile
        {
            PartitionKey = "Admin",
            RowKey = normalizedEmail,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(adminPassword),
            FullName = "Administrator",
            CreatedDate = DateTimeOffset.UtcNow
        });

        app.Logger.LogInformation("Seeded admin account {Email}.", normalizedEmail);
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(
            ex,
            "Could not seed the admin account (is Azure Storage reachable?). The gateway will still start.");
    }
}