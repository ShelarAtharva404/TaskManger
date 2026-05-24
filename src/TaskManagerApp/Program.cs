using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using Prometheus;
using Serilog;
using Serilog.Events;
using System.Text;
using System.Threading.RateLimiting;
using TaskManagerApp.Configuration;
using TaskManagerApp.Data;
using TaskManagerApp.Middleware;
using TaskManagerApp.Services;
using FluentValidation;
using FluentValidation.AspNetCore;
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

// ─── Bootstrap Serilog ───────────────────────────────────────────────────────
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.Seq(
        Environment.GetEnvironmentVariable("SEQ_URL") ?? "http://seq:5341",
        restrictedToMinimumLevel: LogEventLevel.Information)
    .CreateLogger();

try
{
    Log.Information("Starting TaskManager API v{Version}", "1.0.0");
    var builder = WebApplication.CreateBuilder(args);

    // ─── Serilog ─────────────────────────────────────────────────────────────
    builder.Host.UseSerilog();

    // ─── Configuration ───────────────────────────────────────────────────────
    var mongoSettings = builder.Configuration.GetSection("MongoDb").Get<MongoDbSettings>()
        ?? new MongoDbSettings();
    mongoSettings.ConnectionString =
        builder.Configuration["MONGODB_URI"] ?? mongoSettings.ConnectionString;
    mongoSettings.DatabaseName =
        builder.Configuration["MONGODB_DATABASE"] ?? mongoSettings.DatabaseName;

    var jwtSettings = builder.Configuration.GetSection("Jwt").Get<JwtSettings>()
        ?? new JwtSettings();
    jwtSettings.Secret =
        builder.Configuration["JWT_SECRET"] ?? jwtSettings.Secret;
    jwtSettings.Issuer =
        builder.Configuration["JWT_ISSUER"] ?? jwtSettings.Issuer;
    jwtSettings.Audience =
        builder.Configuration["JWT_AUDIENCE"] ?? jwtSettings.Audience;
    if (int.TryParse(builder.Configuration["JWT_EXPIRATION_MINUTES"], out var jwtExpirationMinutes))
    {
        jwtSettings.ExpirationMinutes = jwtExpirationMinutes;
    }

    builder.Services.Configure<MongoDbSettings>(options =>
    {
        options.ConnectionString = mongoSettings.ConnectionString;
        options.DatabaseName = mongoSettings.DatabaseName;
    });
    builder.Services.Configure<JwtSettings>(options =>
    {
        options.Secret = jwtSettings.Secret;
        options.Issuer = jwtSettings.Issuer;
        options.Audience = jwtSettings.Audience;
        options.ExpirationMinutes = jwtSettings.ExpirationMinutes;
    });

    // ─── MongoDB ─────────────────────────────────────────────────────────────
    builder.Services.AddSingleton<IMongoDbContext, MongoDbContext>();

    // ─── Services ────────────────────────────────────────────────────────────
    builder.Services.AddScoped<IAuthService, AuthService>();
    builder.Services.AddScoped<ITaskService, TaskService>();
    builder.Services.AddScoped<IUserService, UserService>();
    builder.Services.AddScoped<IAuditService, AuditService>();
    builder.Services.AddScoped<IEmailNotificationService, EmailNotificationService>();
    builder.Services.AddSingleton<ICacheService, InMemoryCacheService>();

    // ─── FluentValidation ────────────────────────────────────────────────────
    builder.Services.AddFluentValidationAutoValidation();
    builder.Services.AddValidatorsFromAssemblyContaining<Program>();

    // ─── JWT Auth ────────────────────────────────────────────────────────────
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(opt =>
        {
            opt.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwtSettings.Issuer,
                ValidAudience = jwtSettings.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(jwtSettings.Secret)),
                ClockSkew = TimeSpan.Zero
            };
            opt.Events = new JwtBearerEvents
            {
                OnAuthenticationFailed = ctx =>
                {
                    Log.Warning("JWT auth failed: {Error}", ctx.Exception.Message);
                    return Task.CompletedTask;
                }
            };
        });

    builder.Services.AddAuthorization(opt =>
    {
        opt.AddPolicy("AdminOnly", p => p.RequireRole("Admin"));
        opt.AddPolicy("UserOrAdmin", p => p.RequireRole("User", "Admin"));
    });

    // ─── Rate Limiting ───────────────────────────────────────────────────────
    builder.Services.AddRateLimiter(opt =>
    {
        opt.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 100,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 5
                }));

        opt.AddPolicy("auth", ctx =>
            RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(15)
                }));
        opt.OnRejected = async (ctx, _) =>
        {
            ctx.HttpContext.Response.StatusCode = 429;
            await ctx.HttpContext.Response.WriteAsJsonAsync(new
            {
                error = "Rate limit exceeded. Please try again later.",
                retryAfter = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
                    ? (int)retry.TotalSeconds : 60
            });
        };
    });

    // ─── CORS ────────────────────────────────────────────────────────────────
    builder.Services.AddCors(opt =>
    {
        opt.AddPolicy("AllowFrontend", policy =>
            policy
                .WithOrigins(
                    builder.Configuration["AllowedOrigins"]?.Split(',') ?? ["http://localhost:3000"])
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials());
    });

    // ─── OpenTelemetry ───────────────────────────────────────────────────────
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r
            .AddService("taskmanager-api", serviceVersion: "1.0.0")
            .AddAttributes(new Dictionary<string, object>
            {
                ["deployment.environment"] = builder.Environment.EnvironmentName
            }))
        .WithTracing(t => t
            .AddAspNetCoreInstrumentation(opt =>
            {
                opt.RecordException = true;
                opt.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/metrics");
            })
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(opt =>
                opt.Endpoint = new Uri(
                    Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")
                    ?? "http://otel-collector:4317")))
        .WithMetrics(m => m
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation());

    // ─── Health Checks ───────────────────────────────────────────────────────
    builder.Services.AddHealthChecks()
        .AddCheck<MongoHealthCheck>(
            "mongodb",
            tags: ["db", "mongo"],
            timeout: TimeSpan.FromSeconds(5))
        .AddCheck<ApplicationHealthCheck>("application", tags: ["app"]);

    // ─── Swagger ─────────────────────────────────────────────────────────────
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(opt =>
    {
        opt.SwaggerDoc("v1", new()
        {
            Title = "TaskManager API",
            Version = "v1",
            Description = "Production-grade Task Management API with full DevOps pipeline",
            Contact = new() { Name = "DevOps Student", Email = "devops@example.com" }
        });
        opt.AddSecurityDefinition("Bearer", new()
        {
            Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
            Scheme = "Bearer",
            BearerFormat = "JWT",
            Description = "Enter your JWT token"
        });
        opt.AddSecurityRequirement(new()
        {
            {
                new() { Reference = new() { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } },
                []
            }
        });
    });

    builder.Services.AddControllers();
    builder.Services.AddResponseCompression();
    builder.Services.AddMemoryCache();
    builder.Services.AddHttpContextAccessor();

    // ─── Build App ───────────────────────────────────────────────────────────
    var app = builder.Build();

    // ─── Middleware Pipeline ──────────────────────────────────────────────────
    app.UseResponseCompression();
    app.UseSerilogRequestLogging(opt =>
    {
        opt.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000}ms";
        opt.EnrichDiagnosticContext = (diag, ctx) =>
        {
            diag.Set("RequestHost", ctx.Request.Host.Value);
            diag.Set("UserAgent", ctx.Request.Headers.UserAgent.FirstOrDefault());
        };
    });

    app.UseMiddleware<ErrorHandlingMiddleware>();
    app.UseMiddleware<CorrelationIdMiddleware>();
    app.UseMiddleware<SecurityHeadersMiddleware>();

    if (!app.Environment.IsProduction())
    {
        app.UseSwagger();
        app.UseSwaggerUI(opt =>
        {
            opt.SwaggerEndpoint("/swagger/v1/swagger.json", "TaskManager API v1");
            opt.RoutePrefix = "swagger";
        });
    }

    app.UseHttpsRedirection();
    app.UseCors("AllowFrontend");
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();

    app.UseHttpMetrics();
    app.MapMetrics("/metrics");

    // Health check endpoints
    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        Predicate = _ => true,
        ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
    });
    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = c => c.Tags.Contains("app"),
        ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
    });
    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = c => c.Tags.Contains("db"),
        ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
    });

    app.MapControllers();

    // ─── Seed Data ────────────────────────────────────────────────────────────
    try
    {
        using var scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<IMongoDbContext>();
        await dbContext.SeedAsync();
    }
    catch (Exception ex) when (!app.Environment.IsProduction())
    {
        Log.Warning(ex, "Skipping seed data because MongoDB is unavailable. The API will continue to run in Development.");
    }

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
    Environment.Exit(1);
}
finally
{
    await Log.CloseAndFlushAsync();
}
