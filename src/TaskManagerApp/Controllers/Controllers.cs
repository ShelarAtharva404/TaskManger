using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using TaskManagerApp.DTOs;
using TaskManagerApp.Services;

namespace TaskManagerApp.Controllers;

[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public abstract class BaseController : ControllerBase
{
    protected string CurrentUserId =>
        User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException("User not authenticated");

    protected string CurrentUserIp =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}

// ─── Auth Controller ──────────────────────────────────────────────────────────
[Route("api/auth")]
public class AuthController(IAuthService authService, ILogger<AuthController> logger) : BaseController
{
    [HttpPost("register")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(AuthResponse), 201)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        try
        {
            var result = await authService.RegisterAsync(request, CurrentUserIp);
            return Created("/api/auth/me", result);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new ProblemDetails { Title = "Registration Failed", Detail = ex.Message, Status = 409 });
        }
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(AuthResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 401)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        try
        {
            var result = await authService.LoginAsync(request, CurrentUserIp);
            logger.LogInformation("Login successful for {Email}", request.Email);
            return Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Unauthorized(new ProblemDetails { Title = "Authentication Failed", Detail = ex.Message, Status = 401 });
        }
    }

    [HttpPost("refresh")]
    [ProducesResponseType(typeof(AuthResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 401)]
    public async Task<IActionResult> Refresh([FromBody] RefreshTokenRequest request)
    {
        try
        {
            var result = await authService.RefreshTokenAsync(request.RefreshToken, CurrentUserIp);
            return Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Unauthorized(new ProblemDetails { Title = "Token Refresh Failed", Detail = ex.Message });
        }
    }

    [HttpPost("revoke")]
    [Authorize]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Revoke([FromBody] RefreshTokenRequest request)
    {
        await authService.RevokeTokenAsync(request.RefreshToken, CurrentUserIp);
        return NoContent();
    }

    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(UserDto), 200)]
    public async Task<IActionResult> Me()
    {
        var user = await authService.GetCurrentUserAsync(CurrentUserId);
        return user == null ? NotFound() : Ok(user);
    }
}

// ─── Tasks Controller ─────────────────────────────────────────────────────────
[Route("api/tasks")]
[Authorize]
public class TasksController(ITaskService taskService) : BaseController
{
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<TaskDto>), 200)]
    public async Task<IActionResult> GetTasks([FromQuery] TaskQueryParams query)
    {
        var result = await taskService.GetTasksAsync(CurrentUserId, query);
        return Ok(result);
    }

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(TaskDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetTask(string id)
    {
        var task = await taskService.GetByIdAsync(id, CurrentUserId);
        return task == null ? NotFound() : Ok(task);
    }

    [HttpPost]
    [ProducesResponseType(typeof(TaskDto), 201)]
    [ProducesResponseType(typeof(ValidationProblemDetails), 400)]
    public async Task<IActionResult> CreateTask([FromBody] CreateTaskRequest request)
    {
        var task = await taskService.CreateAsync(CurrentUserId, request);
        return CreatedAtAction(nameof(GetTask), new { id = task.Id }, task);
    }

    [HttpPut("{id}")]
    [ProducesResponseType(typeof(TaskDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> UpdateTask(string id, [FromBody] UpdateTaskRequest request)
    {
        var task = await taskService.UpdateAsync(id, CurrentUserId, request);
        return task == null ? NotFound() : Ok(task);
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> DeleteTask(string id)
    {
        var deleted = await taskService.DeleteAsync(id, CurrentUserId);
        return deleted ? NoContent() : NotFound();
    }

    [HttpPost("{id}/comments")]
    [ProducesResponseType(typeof(TaskDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> AddComment(string id, [FromBody] AddCommentRequest request)
    {
        var task = await taskService.AddCommentAsync(id, CurrentUserId, request.Content);
        return task == null ? NotFound() : Ok(task);
    }

    [HttpGet("dashboard")]
    [ProducesResponseType(typeof(DashboardStats), 200)]
    public async Task<IActionResult> GetDashboard()
    {
        var stats = await taskService.GetDashboardStatsAsync(CurrentUserId);
        return Ok(stats);
    }
}

// ─── Users Controller ─────────────────────────────────────────────────────────
[Route("api/users")]
[Authorize]
public class UsersController(IUserService userService) : BaseController
{
    [HttpGet("profile")]
    [ProducesResponseType(typeof(UserDto), 200)]
    public async Task<IActionResult> GetProfile()
    {
        var user = await userService.GetByIdAsync(CurrentUserId);
        return user == null ? NotFound() : Ok(user);
    }

    [HttpPut("profile")]
    [ProducesResponseType(typeof(UserDto), 200)]
    public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequest request)
    {
        var user = await userService.UpdateProfileAsync(CurrentUserId, request);
        return user == null ? NotFound() : Ok(user);
    }

    [HttpPost("change-password")]
    [ProducesResponseType(204)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        var success = await userService.ChangePasswordAsync(CurrentUserId, request);
        return success ? NoContent() : BadRequest(new ProblemDetails { Title = "Password Change Failed", Detail = "Current password is incorrect" });
    }

    // Admin-only endpoint
    [HttpGet]
    [Authorize(Policy = "AdminOnly")]
    [ProducesResponseType(typeof(List<UserDto>), 200)]
    public async Task<IActionResult> GetAllUsers([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var users = await userService.GetAllUsersAsync(page, pageSize);
        return Ok(users);
    }
}

// ─── System Controller ────────────────────────────────────────────────────────
[Route("api/system")]
[AllowAnonymous]
public class SystemController : BaseController
{
    [HttpGet("version")]
    public IActionResult Version() => Ok(new
    {
        version = "1.0.0",
        environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
        timestamp = DateTime.UtcNow,
        hostname = Environment.MachineName
    });
}
