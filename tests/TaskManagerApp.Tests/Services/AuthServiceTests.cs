using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using MongoDB.Driver;
using TaskManagerApp.Configuration;
using TaskManagerApp.Data;
using TaskManagerApp.DTOs;
using TaskManagerApp.Models;
using TaskManagerApp.Services;
using Bogus;
using Xunit;

namespace TaskManagerApp.Tests.Services;

// ─── Auth Service Tests ───────────────────────────────────────────────────────
public class AuthServiceTests
{
    private readonly Mock<IMongoDbContext>  _dbMock     = new();
    private readonly Mock<IAuditService>   _auditMock  = new();
    private readonly ILogger<AuthService>  _logger     = new Mock<ILogger<AuthService>>().Object;
    private readonly IOptions<JwtSettings> _jwtOptions;
    private readonly AuthService           _sut;

    private static readonly Faker<User> UserFaker = new Faker<User>()
        .RuleFor(u => u.Id,           f => f.Random.AlphaNumeric(24))
        .RuleFor(u => u.Email,        f => f.Internet.Email())
        .RuleFor(u => u.Username,     f => f.Internet.UserName())
        .RuleFor(u => u.PasswordHash, _ => BCrypt.Net.BCrypt.HashPassword("Test@1234!"))
        .RuleFor(u => u.FirstName,    f => f.Name.FirstName())
        .RuleFor(u => u.LastName,     f => f.Name.LastName())
        .RuleFor(u => u.Role,         _ => "User")
        .RuleFor(u => u.RefreshTokens, _ => new List<RefreshToken>());

    public AuthServiceTests()
    {
        _jwtOptions = Options.Create(new JwtSettings
        {
            Secret = "test-super-secret-key-minimum-256bits-long-value-here",
            Issuer = "TestIssuer",
            Audience = "TestAudience",
            ExpirationMinutes = 60
        });
        _sut = new AuthService(_dbMock.Object, _jwtOptions, _logger, _auditMock.Object);
    }

    [Fact]
    public async Task RegisterAsync_WithValidRequest_ReturnsAuthResponse()
    {
        // Arrange
        var request = new RegisterRequest(
            "test@example.com", "testuser", "Test@1234!",
            "John", "Doe");

        SetupEmptyUserFind();

        _dbMock.Setup(d => d.Users.InsertOneAsync(
            It.IsAny<User>(), null, CancellationToken.None))
            .Returns(Task.CompletedTask);
        _dbMock.Setup(d => d.Users.UpdateOne(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<UpdateDefinition<User>>(),
            null, CancellationToken.None))
            .Returns(new UpdateResult.Acknowledged(1, 1, null));

        // Act
        var result = await _sut.RegisterAsync(request, "127.0.0.1");

        // Assert
        result.Should().NotBeNull();
        result.AccessToken.Should().NotBeNullOrEmpty();
        result.RefreshToken.Should().NotBeNullOrEmpty();
        result.User.Email.Should().Be("test@example.com");
        result.User.Username.Should().Be("testuser");
        result.ExpiresAt.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task RegisterAsync_WithExistingEmail_ThrowsInvalidOperationException()
    {
        // Arrange
        var request = new RegisterRequest(
            "existing@example.com", "newuser", "Test@1234!",
            "John", "Doe");

        SetupExistingEmailFind();

        // Act & Assert
        await _sut.Invoking(s => s.RegisterAsync(request, "127.0.0.1"))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Email already registered*");
    }

    [Fact]
    public async Task LoginAsync_WithValidCredentials_ReturnsAuthResponse()
    {
        // Arrange
        var user = UserFaker.Generate();
        var request = new LoginRequest(user.Email, "Test@1234!");

        SetupUserFind(user);
        _dbMock.Setup(d => d.Users.UpdateOneAsync(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<UpdateDefinition<User>>(),
            null, CancellationToken.None))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        _dbMock.Setup(d => d.Users.UpdateOne(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<UpdateDefinition<User>>(),
            null, CancellationToken.None))
            .Returns(new UpdateResult.Acknowledged(1, 1, null));

        // Act
        var result = await _sut.LoginAsync(request, "127.0.0.1");

        // Assert
        result.Should().NotBeNull();
        result.AccessToken.Should().NotBeNullOrEmpty();
        result.User.Email.Should().Be(user.Email);
    }

    [Fact]
    public async Task LoginAsync_WithWrongPassword_ThrowsUnauthorizedAccessException()
    {
        // Arrange
        var user = UserFaker.Generate();
        var request = new LoginRequest(user.Email, "WrongPassword!");

        SetupUserFind(user);
        _dbMock.Setup(d => d.Users.UpdateOneAsync(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<UpdateDefinition<User>>(),
            null, CancellationToken.None))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        // Act & Assert
        await _sut.Invoking(s => s.LoginAsync(request, "127.0.0.1"))
            .Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Invalid credentials");
    }

    [Fact]
    public async Task LoginAsync_WithLockedAccount_ThrowsUnauthorizedAccessException()
    {
        // Arrange
        var user = UserFaker.Generate();
        user.LockedUntil = DateTime.UtcNow.AddMinutes(10);
        var request = new LoginRequest(user.Email, "Test@1234!");

        SetupUserFind(user);

        // Act & Assert
        await _sut.Invoking(s => s.LoginAsync(request, "127.0.0.1"))
            .Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("Account locked*");
    }

    [Fact]
    public async Task LoginAsync_WithNonExistentEmail_ThrowsUnauthorizedAccessException()
    {
        // Arrange
        SetupEmptyUserFind();
        var request = new LoginRequest("nobody@example.com", "Test@1234!");

        // Act & Assert
        await _sut.Invoking(s => s.LoginAsync(request, "127.0.0.1"))
            .Should().ThrowAsync<UnauthorizedAccessException>();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────
    private void SetupEmptyUserFind()
    {
        _dbMock.Setup(d => d.Users.FindAsync(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<FindOptions<User, User>>(),
            It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(CreateCursor([])));
    }

    private void SetupUserFind(User user)
    {
        _dbMock.Setup(d => d.Users.FindAsync(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<FindOptions<User, User>>(),
            It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(CreateCursor([user])));
    }

    private void SetupExistingEmailFind()
    {
        _dbMock.Setup(d => d.Users.FindAsync(
            It.IsAny<FilterDefinition<User>>(),
            It.IsAny<FindOptions<User, User>>(),
            It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(CreateCursor([UserFaker.Generate()])));
    }

    private static IAsyncCursor<User> CreateCursor(IReadOnlyCollection<User> users)
    {
        var cursor = new Mock<IAsyncCursor<User>>();
        cursor.Setup(c => c.Current).Returns(users);
        cursor.SetupSequence(c => c.MoveNext(It.IsAny<CancellationToken>()))
            .Returns(users.Count > 0)
            .Returns(false);
        cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(users.Count > 0)
            .ReturnsAsync(false);
        return cursor.Object;
    }
}

// ─── Validator Tests ──────────────────────────────────────────────────────────
public class ValidatorTests
{
    private readonly RegisterRequestValidator _registerValidator = new();
    private readonly CreateTaskRequestValidator _taskValidator = new();

    [Theory]
    [InlineData("", "user", "Test@1234!", "First", "Last")]
    [InlineData("not-an-email", "user", "Test@1234!", "First", "Last")]
    [InlineData("test@test.com", "u", "Test@1234!", "First", "Last")]       // username too short
    [InlineData("test@test.com", "user", "weak", "First", "Last")]           // password too weak
    [InlineData("test@test.com", "user", "NoSpecial1", "First", "Last")]     // no special char
    [InlineData("test@test.com", "user", "Test@1234!", "", "Last")]          // empty first name
    public void RegisterRequest_WithInvalidData_ShouldFail(
        string email, string username, string password, string firstName, string lastName)
    {
        var request = new RegisterRequest(email, username, password, firstName, lastName);
        var result = _registerValidator.Validate(request);
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void RegisterRequest_WithValidData_ShouldPass()
    {
        var request = new RegisterRequest(
            "valid@example.com", "validuser123", "Strong@Pass1", "John", "Doe");
        var result = _registerValidator.Validate(request);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void CreateTaskRequest_WithValidData_ShouldPass()
    {
        var request = new CreateTaskRequest(
            "My Task", "Description", TaskPriority.High,
            DateTime.UtcNow.AddDays(7), null, ["tag1"], 2.5);
        var result = _taskValidator.Validate(request);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void CreateTaskRequest_WithEmptyTitle_ShouldFail()
    {
        var request = new CreateTaskRequest(
            "", "Description", TaskPriority.Low, null, null, null, null);
        var result = _taskValidator.Validate(request);
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void CreateTaskRequest_WithPastDueDate_ShouldFail()
    {
        var request = new CreateTaskRequest(
            "Task", "Desc", TaskPriority.Low,
            DateTime.UtcNow.AddDays(-1), null, null, null);
        var result = _taskValidator.Validate(request);
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void CreateTaskRequest_WithTooManyTags_ShouldFail()
    {
        var tags = Enumerable.Range(0, 11).Select(i => $"tag{i}").ToList();
        var request = new CreateTaskRequest(
            "Task", null, TaskPriority.Low, null, null, tags, null);
        var result = _taskValidator.Validate(request);
        result.IsValid.Should().BeFalse();
    }
}

// ─── Model Tests ──────────────────────────────────────────────────────────────
public class RefreshTokenTests
{
    [Fact]
    public void RefreshToken_WhenNotExpiredAndNotRevoked_IsActive()
    {
        var token = new RefreshToken
        {
            Token = "some-token",
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            CreatedByIp = "127.0.0.1"
        };
        token.IsActive.Should().BeTrue();
        token.IsExpired.Should().BeFalse();
        token.IsRevoked.Should().BeFalse();
    }

    [Fact]
    public void RefreshToken_WhenExpired_IsNotActive()
    {
        var token = new RefreshToken
        {
            Token = "some-token",
            ExpiresAt = DateTime.UtcNow.AddDays(-1),
            CreatedByIp = "127.0.0.1"
        };
        token.IsActive.Should().BeFalse();
        token.IsExpired.Should().BeTrue();
    }

    [Fact]
    public void RefreshToken_WhenRevoked_IsNotActive()
    {
        var token = new RefreshToken
        {
            Token = "some-token",
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            RevokedAt = DateTime.UtcNow.AddHours(-1),
            CreatedByIp = "127.0.0.1"
        };
        token.IsActive.Should().BeFalse();
        token.IsRevoked.Should().BeTrue();
    }
}
