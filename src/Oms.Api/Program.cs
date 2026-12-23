using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Oms.Api.Middleware;
using Oms.Application;
using Oms.Infrastructure;
using Oms.Infrastructure.Auth;
using Oms.Infrastructure.Persistence;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// 1. Serilog Setup
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

builder.Host.UseSerilog();

// 2. Add Layers
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);

// 3. Controllers
builder.Services.AddControllers();

// 4. Authentication & Authorization (JWT)
var jwtSettings = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
if (string.IsNullOrWhiteSpace(jwtSettings.SecretKey) || Encoding.UTF8.GetByteCount(jwtSettings.SecretKey) < 32)
{
    throw new InvalidOperationException(
        $"{JwtOptions.SectionName}:SecretKey must be configured with at least 32 bytes of cryptographically random data. " +
        "Use .NET User Secrets for local development or the deployment secret manager in hosted environments.");
}

if (string.IsNullOrWhiteSpace(jwtSettings.Issuer) || string.IsNullOrWhiteSpace(jwtSettings.Audience))
{
    throw new InvalidOperationException($"{JwtOptions.SectionName}:Issuer and Audience must both be configured.");
}

if (jwtSettings.ExpiryMinutes is < 5 or > 1440)
{
    throw new InvalidOperationException($"{JwtOptions.SectionName}:ExpiryMinutes must be between 5 and 1440.");
}

var secretKeyBytes = Encoding.UTF8.GetBytes(jwtSettings.SecretKey);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    options.SaveToken = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(secretKeyBytes),
        ValidateIssuer = true,
        ValidIssuer = jwtSettings.Issuer,
        ValidateAudience = true,
        ValidAudience = jwtSettings.Audience,
        ValidateLifetime = true,
        ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
        ClockSkew = TimeSpan.Zero
    };
});

builder.Services.AddAuthorization();

// 5. CORS: allow only explicitly configured browser origins.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
foreach (var origin in allowedOrigins)
{
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin) ||
        (parsedOrigin.Scheme != Uri.UriSchemeHttp && parsedOrigin.Scheme != Uri.UriSchemeHttps) ||
        parsedOrigin.AbsolutePath != "/" ||
        !string.IsNullOrEmpty(parsedOrigin.Query) ||
        !string.IsNullOrEmpty(parsedOrigin.Fragment) ||
        !string.IsNullOrEmpty(parsedOrigin.UserInfo) ||
        origin.Contains('*'))
    {
        throw new InvalidOperationException($"Invalid CORS origin '{origin}'. Configure an exact origin such as https://app.example.com.");
    }

    if (!builder.Environment.IsDevelopment() && parsedOrigin.Scheme != Uri.UriSchemeHttps)
    {
        throw new InvalidOperationException($"CORS origin '{origin}' must use HTTPS outside Development.");
    }
}

if (allowedOrigins.Length > 0)
{
    builder.Services.AddCors(options => options.AddPolicy("ConfiguredOrigins", policy =>
        policy.WithOrigins(allowedOrigins)
              .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
              .WithHeaders("Authorization", "Content-Type", "Idempotency-Key", "X-Correlation-ID")));
}

// 6. Swagger with JWT Support
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Order Management System (OMS) API",
        Version = "v1",
        Description = "Reference implementation of an order management API with Redis idempotency and PostgreSQL concurrency controls."
    });

    var securityScheme = new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT"
    };

    c.AddSecurityDefinition("Bearer", securityScheme);

    c.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecuritySchemeReference("Bearer"),
            new List<string>()
        }
    });
});

var app = builder.Build();

// 7. Middlewares
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<GlobalExceptionHandlerMiddleware>();

app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "OMS API v1");
        c.RoutePrefix = "swagger";
    });
}

if (allowedOrigins.Length > 0)
{
    app.UseCors("ConfiguredOrigins");
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// 8. Database Initialization & Product Seeding
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();
    try
    {
        var dbContext = services.GetRequiredService<OmsDbContext>();
        await DbSeeder.SeedAsync(dbContext, logger);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Database initialization or product seeding failed.");
        if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
        {
            throw;
        }
    }
}

app.Run();

// For integration testing WebApplicationFactory
public partial class Program { }
