using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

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

// HttpClient for the Azure Functions app
string functionsBaseUrl =
    builder.Configuration["FunctionsApi:BaseUrl"] ?? "http://localhost:7071";

builder.Services.AddHttpClient("Functions", client =>
{
    client.BaseAddress = new Uri(functionsBaseUrl.TrimEnd('/') + "/api/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

// JWT settings validation at startup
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

// Global exception handling middleware (returns clean JSON instead of raw stack traces)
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

            string payload = JsonSerializer.Serialize(new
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

// No UseHttpsRedirection: container speaks HTTP on port 8080 behind port 5000
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();