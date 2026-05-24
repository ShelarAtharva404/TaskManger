using FluentValidation;
using TaskManagerApp.Models;

namespace TaskManagerApp.DTOs;

// ─── Auth DTOs ────────────────────────────────────────────────────────────────
public record RegisterRequest(
    string Email, string Username, string Password,
    string FirstName, string LastName);

public record LoginRequest(string Email, string Password);

public record RefreshTokenRequest(string RefreshToken);

public record AuthResponse(
    string AccessToken, string RefreshToken,
    DateTime ExpiresAt, UserDto User);

// ─── User DTOs ────────────────────────────────────────────────────────────────
public record UserDto(
    string Id, string Email, string Username,
    string FirstName, string LastName, string Role,
    DateTime CreatedAt, DateTime? LastLoginAt);

public record UpdateProfileRequest(
    string? FirstName, string? LastName);

public record ChangePasswordRequest(
    string CurrentPassword, string NewPassword);

// ─── Task DTOs ───────────────────────────────────────────────────────────────
public record CreateTaskRequest(
    string Title, string? Description,
    TaskPriority Priority, DateTime? DueDate,
    string? ProjectId, List<string>? Tags,
    double? EstimatedHours);

public record UpdateTaskRequest(
    string? Title, string? Description,
    Models.TaskStatus? Status, TaskPriority? Priority,
    DateTime? DueDate, List<string>? Tags,
    double? ActualHours);

public record AddCommentRequest(string Content);

public record TaskDto(
    string Id, string Title, string? Description,
    Models.TaskStatus Status, TaskPriority Priority,
    string UserId, string? ProjectId,
    List<string> Tags, DateTime? DueDate, DateTime? CompletedAt,
    double? EstimatedHours, double? ActualHours,
    List<CommentDto> Comments, DateTime CreatedAt, DateTime UpdatedAt);

public record CommentDto(
    string Id, string UserId, string Content, DateTime CreatedAt);

// ─── Project DTOs ─────────────────────────────────────────────────────────────
public record CreateProjectRequest(
    string Name, string? Description, string? Color);

public record ProjectDto(
    string Id, string Name, string? Description,
    string OwnerId, List<string> MemberIds,
    string Color, bool IsArchived,
    DateTime CreatedAt);

// ─── Pagination ───────────────────────────────────────────────────────────────
public record PagedResult<T>(
    List<T> Items, int TotalCount,
    int Page, int PageSize, int TotalPages);

public record TaskQueryParams(
    int Page = 1, int PageSize = 20,
    Models.TaskStatus? Status = null,
    TaskPriority? Priority = null,
    string? ProjectId = null,
    string? Search = null,
    string? Tag = null,
    string SortBy = "createdAt",
    bool Descending = true);

// ─── Dashboard ────────────────────────────────────────────────────────────────
public record DashboardStats(
    int TotalTasks, int TodoCount, int InProgressCount,
    int InReviewCount, int DoneCount, int OverdueTasks,
    int TasksCompletedThisWeek, double? AvgCompletionHours,
    List<TaskDto> RecentTasks, List<ProjectSummary> Projects);

public record ProjectSummary(
    string Id, string Name, string Color,
    int TotalTasks, int CompletedTasks);

// ─── Validators ───────────────────────────────────────────────────────────────
public class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.Email)
            .NotEmpty().EmailAddress()
            .MaximumLength(256);

        RuleFor(x => x.Username)
            .NotEmpty().MinimumLength(3).MaximumLength(50)
            .Matches("^[a-zA-Z0-9_-]+$").WithMessage("Username can only contain letters, numbers, underscores and hyphens");

        RuleFor(x => x.Password)
            .NotEmpty().MinimumLength(8)
            .Matches("[A-Z]").WithMessage("Password must contain at least one uppercase letter")
            .Matches("[a-z]").WithMessage("Password must contain at least one lowercase letter")
            .Matches("[0-9]").WithMessage("Password must contain at least one digit")
            .Matches("[^a-zA-Z0-9]").WithMessage("Password must contain at least one special character");

        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
    }
}

public class CreateTaskRequestValidator : AbstractValidator<CreateTaskRequest>
{
    public CreateTaskRequestValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(500);
        RuleFor(x => x.Description).MaximumLength(5000);
        RuleFor(x => x.EstimatedHours).GreaterThan(0).When(x => x.EstimatedHours.HasValue);
        RuleFor(x => x.DueDate).GreaterThan(DateTime.UtcNow).When(x => x.DueDate.HasValue);
        RuleFor(x => x.Tags).Must(t => t == null || t.Count <= 10)
            .WithMessage("Maximum 10 tags allowed");
    }
}
