using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Driver;
using TaskManagerApp.Configuration;
using TaskManagerApp.Data;
using TaskManagerApp.DTOs;
using TaskManagerApp.Models;

namespace TaskManagerApp.Services;

public interface IAuthService
{
    Task<AuthResponse> RegisterAsync(RegisterRequest request, string ipAddress);
    Task<AuthResponse> LoginAsync(LoginRequest request, string ipAddress);
    Task<AuthResponse> RefreshTokenAsync(string refreshToken, string ipAddress);
    Task RevokeTokenAsync(string refreshToken, string ipAddress);
    Task<UserDto?> GetCurrentUserAsync(string userId);
}

public class AuthService : IAuthService
{
    private readonly IMongoDbContext _db;
    private readonly JwtSettings _jwtSettings;
    private readonly ILogger<AuthService> _logger;
    private readonly IAuditService _auditService;

    public AuthService(
        IMongoDbContext db,
        IOptions<JwtSettings> jwtSettings,
        ILogger<AuthService> logger,
        IAuditService auditService)
    {
        _db = db;
        _jwtSettings = jwtSettings.Value;
        _logger = logger;
        _auditService = auditService;
    }

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, string ipAddress)
    {
        var emailExists = await _db.Users.Find(u => u.Email == request.Email.ToLowerInvariant())
            .FirstOrDefaultAsync() is not null;
        if (emailExists) throw new InvalidOperationException("Email already registered");

        var usernameExists = await _db.Users.Find(u => u.Username == request.Username.ToLowerInvariant())
            .FirstOrDefaultAsync() is not null;
        if (usernameExists) throw new InvalidOperationException("Username already taken");

        var user = new User
        {
            Email = request.Email.ToLowerInvariant(),
            Username = request.Username.ToLowerInvariant(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password, workFactor: 12),
            FirstName = request.FirstName,
            LastName = request.LastName,
            Role = "User"
        };

        await _db.Users.InsertOneAsync(user);
        _logger.LogInformation("New user registered: {Email}", user.Email);

        var (accessToken, refreshToken) = GenerateTokens(user, ipAddress);
        await _auditService.LogAsync(user.Id, "REGISTER", "User", user.Id, null, null, ipAddress, "");

        return BuildAuthResponse(user, accessToken, refreshToken);
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, string ipAddress)
    {
        var user = await _db.Users.Find(u => u.Email == request.Email.ToLowerInvariant()).FirstOrDefaultAsync()
            ?? throw new UnauthorizedAccessException("Invalid credentials");

        if (user.LockedUntil.HasValue && user.LockedUntil > DateTime.UtcNow)
            throw new UnauthorizedAccessException($"Account locked until {user.LockedUntil:u}");

        if (!BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            var failedAttempts = user.FailedLoginAttempts + 1;
            var update = Builders<User>.Update
                .Set(u => u.FailedLoginAttempts, failedAttempts)
                .Set(u => u.LockedUntil, failedAttempts >= 5 ? DateTime.UtcNow.AddMinutes(15) : null);
            await _db.Users.UpdateOneAsync(u => u.Id == user.Id, update);

            _logger.LogWarning("Failed login attempt {Attempts} for {Email}", failedAttempts, user.Email);
            throw new UnauthorizedAccessException("Invalid credentials");
        }

        var (accessToken, refreshToken) = GenerateTokens(user, ipAddress);

        await _db.Users.UpdateOneAsync(u => u.Id == user.Id,
            Builders<User>.Update
                .Set(u => u.LastLoginAt, DateTime.UtcNow)
                .Set(u => u.FailedLoginAttempts, 0)
                .Set(u => u.LockedUntil, null));

        _logger.LogInformation("User logged in: {Email}", user.Email);
        return BuildAuthResponse(user, accessToken, refreshToken);
    }

    public async Task<AuthResponse> RefreshTokenAsync(string refreshToken, string ipAddress)
    {
        var user = await _db.Users
            .Find(u => u.RefreshTokens.Any(rt => rt.Token == refreshToken))
            .FirstOrDefaultAsync()
            ?? throw new UnauthorizedAccessException("Invalid refresh token");

        var storedToken = user.RefreshTokens.First(rt => rt.Token == refreshToken);
        if (!storedToken.IsActive) throw new UnauthorizedAccessException("Refresh token expired or revoked");

        // Rotate refresh token
        await _db.Users.UpdateOneAsync(
            u => u.Id == user.Id && u.RefreshTokens.Any(rt => rt.Token == refreshToken),
            Builders<User>.Update.Set("refreshTokens.$.revokedAt", DateTime.UtcNow));

        var (newAccessToken, newRefreshToken) = GenerateTokens(user, ipAddress);
        return BuildAuthResponse(user, newAccessToken, newRefreshToken);
    }

    public async Task RevokeTokenAsync(string refreshToken, string ipAddress)
    {
        await _db.Users.UpdateOneAsync(
            u => u.RefreshTokens.Any(rt => rt.Token == refreshToken),
            Builders<User>.Update.Set("refreshTokens.$.revokedAt", DateTime.UtcNow));
    }

    public async Task<UserDto?> GetCurrentUserAsync(string userId)
    {
        var user = await _db.Users.Find(u => u.Id == userId).FirstOrDefaultAsync();
        return user == null ? null : MapToDto(user);
    }

    private (string accessToken, string refreshToken) GenerateTokens(User user, string ipAddress)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtSettings.Secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim("username", user.Username),
        };

        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(_jwtSettings.ExpirationMinutes),
            signingCredentials: creds);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);
        var refreshToken = GenerateRefreshToken();

        // Persist refresh token (keep last 5 active)
        var rt = new RefreshToken
        {
            Token = refreshToken,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            CreatedByIp = ipAddress
        };
        _db.Users.UpdateOne(u => u.Id == user.Id,
            Builders<User>.Update.Push(u => u.RefreshTokens, rt));

        // Purge old expired refresh tokens using persisted fields only.
        var purgeBefore = DateTime.UtcNow.AddDays(-30);
        _db.Users.UpdateOne(u => u.Id == user.Id,
            Builders<User>.Update.PullFilter(u => u.RefreshTokens,
                rt2 => rt2.ExpiresAt < purgeBefore));

        return (accessToken, refreshToken);
    }

    private static string GenerateRefreshToken()
    {
        var bytes = new byte[64];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    private AuthResponse BuildAuthResponse(User user, string accessToken, string refreshToken) =>
        new(accessToken, refreshToken,
            DateTime.UtcNow.AddMinutes(_jwtSettings.ExpirationMinutes),
            MapToDto(user));

    private static UserDto MapToDto(User user) =>
        new(user.Id, user.Email, user.Username, user.FirstName, user.LastName,
            user.Role, user.CreatedAt, user.LastLoginAt);
}
