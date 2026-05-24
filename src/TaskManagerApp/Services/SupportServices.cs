using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MongoDB.Bson;
using MongoDB.Driver;
using TaskManagerApp.Data;
using TaskManagerApp.DTOs;
using TaskManagerApp.Models;

namespace TaskManagerApp.Services;

// ─── Cache Service ────────────────────────────────────────────────────────────
public interface ICacheService
{
    bool TryGet<T>(string key, out T? value);
    void Set<T>(string key, T value, TimeSpan? expiry = null);
    void Remove(string key);
}

public class InMemoryCacheService : ICacheService
{
    private readonly IMemoryCache _cache;
    public InMemoryCacheService(IMemoryCache cache) => _cache = cache;

    public bool TryGet<T>(string key, out T? value) => _cache.TryGetValue(key, out value);

    public void Set<T>(string key, T value, TimeSpan? expiry = null) =>
        _cache.Set(key, value, expiry ?? TimeSpan.FromMinutes(10));

    public void Remove(string key) => _cache.Remove(key);
}

// ─── Audit Service ────────────────────────────────────────────────────────────
public interface IAuditService
{
    Task LogAsync(string userId, string action, string entityType, string entityId,
        string? oldValues, string? newValues, string ipAddress, string userAgent);
}

public class AuditService : IAuditService
{
    private readonly IMongoDbContext _db;
    private readonly ILogger<AuditService> _logger;

    public AuditService(IMongoDbContext db, ILogger<AuditService> logger)
    {
        _db = db; _logger = logger;
    }

    public async Task LogAsync(string userId, string action, string entityType, string entityId,
        string? oldValues, string? newValues, string ipAddress, string userAgent)
    {
        try
        {
            await _db.AuditLogs.InsertOneAsync(new AuditLog
            {
                UserId = userId,
                Action = action,
                EntityType = entityType,
                EntityId = entityId,
                OldValues = oldValues,
                NewValues = newValues,
                IpAddress = ipAddress,
                UserAgent = userAgent
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit log for {Action} on {EntityType}/{EntityId}", action, entityType, entityId);
        }
    }
}

// ─── User Service ─────────────────────────────────────────────────────────────
public interface IUserService
{
    Task<UserDto?> GetByIdAsync(string id);
    Task<UserDto?> UpdateProfileAsync(string id, UpdateProfileRequest request);
    Task<bool> ChangePasswordAsync(string id, ChangePasswordRequest request);
    Task<List<UserDto>> GetAllUsersAsync(int page = 1, int pageSize = 20);
}

public class UserService : IUserService
{
    private readonly IMongoDbContext _db;

    public UserService(IMongoDbContext db) => _db = db;

    public async Task<UserDto?> GetByIdAsync(string id)
    {
        var user = await _db.Users.Find(u => u.Id == id && !u.IsDeleted).FirstOrDefaultAsync();
        return user == null ? null : MapToDto(user);
    }

    public async Task<UserDto?> UpdateProfileAsync(string id, UpdateProfileRequest request)
    {
        var updates = new List<UpdateDefinition<User>>();
        if (request.FirstName != null) updates.Add(Builders<User>.Update.Set(u => u.FirstName, request.FirstName));
        if (request.LastName != null) updates.Add(Builders<User>.Update.Set(u => u.LastName, request.LastName));
        updates.Add(Builders<User>.Update.Set(u => u.UpdatedAt, DateTime.UtcNow));

        await _db.Users.UpdateOneAsync(u => u.Id == id, Builders<User>.Update.Combine(updates));
        return await GetByIdAsync(id);
    }

    public async Task<bool> ChangePasswordAsync(string id, ChangePasswordRequest request)
    {
        var user = await _db.Users.Find(u => u.Id == id).FirstOrDefaultAsync();
        if (user == null || !BCrypt.Net.BCrypt.Verify(request.CurrentPassword, user.PasswordHash))
            return false;

        var newHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword, workFactor: 12);
        await _db.Users.UpdateOneAsync(u => u.Id == id,
            Builders<User>.Update.Set(u => u.PasswordHash, newHash));
        return true;
    }

    public async Task<List<UserDto>> GetAllUsersAsync(int page = 1, int pageSize = 20)
    {
        var users = await _db.Users
            .Find(u => !u.IsDeleted)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync();
        return users.Select(MapToDto).ToList();
    }

    private static UserDto MapToDto(User u) =>
        new(u.Id, u.Email, u.Username, u.FirstName, u.LastName, u.Role, u.CreatedAt, u.LastLoginAt);
}

// ─── Email Notification Service (stub for production) ────────────────────────
public interface IEmailNotificationService
{
    Task SendTaskDueReminderAsync(string toEmail, string taskTitle, DateTime dueDate);
    Task SendWelcomeEmailAsync(string toEmail, string firstName);
}

public class EmailNotificationService : IEmailNotificationService
{
    private readonly ILogger<EmailNotificationService> _logger;
    public EmailNotificationService(ILogger<EmailNotificationService> logger) => _logger = logger;

    public Task SendTaskDueReminderAsync(string toEmail, string taskTitle, DateTime dueDate)
    {
        // In production: integrate SendGrid / AWS SES / Azure Communication Services
        _logger.LogInformation("📧 Due reminder → {Email}: '{Task}' due {DueDate:d}", toEmail, taskTitle, dueDate);
        return Task.CompletedTask;
    }

    public Task SendWelcomeEmailAsync(string toEmail, string firstName)
    {
        _logger.LogInformation("📧 Welcome email → {Email} ({Name})", toEmail, firstName);
        return Task.CompletedTask;
    }
}

// ─── Application Health Check ─────────────────────────────────────────────────
public class ApplicationHealthCheck : Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck
{
    public Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>
        {
            ["version"] = "1.0.0",
            ["environment"] = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Unknown",
            ["uptime"] = (DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToString(@"hh\:mm\:ss"),
            ["timestamp"] = DateTime.UtcNow
        };
        return Task.FromResult(
            Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Application is running", data));
    }
}

public class MongoHealthCheck : IHealthCheck
{
    private readonly IMongoDbContext _db;

    public MongoHealthCheck(IMongoDbContext db) => _db = db;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var admin = _db.Client.GetDatabase("admin");
            await admin.RunCommandAsync<BsonDocument>(
                new BsonDocument("ping", 1),
                cancellationToken: cancellationToken);
            return HealthCheckResult.Healthy("MongoDB is reachable");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("MongoDB is unavailable", ex);
        }
    }
}
