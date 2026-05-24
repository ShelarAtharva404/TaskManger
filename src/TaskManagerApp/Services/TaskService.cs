using MongoDB.Driver;
using TaskManagerApp.Data;
using TaskManagerApp.DTOs;
using TaskManagerApp.Models;

namespace TaskManagerApp.Services;

public interface ITaskService
{
    Task<PagedResult<TaskDto>> GetTasksAsync(string userId, TaskQueryParams query);
    Task<TaskDto?> GetByIdAsync(string id, string userId);
    Task<TaskDto> CreateAsync(string userId, CreateTaskRequest request);
    Task<TaskDto?> UpdateAsync(string id, string userId, UpdateTaskRequest request);
    Task<bool> DeleteAsync(string id, string userId);
    Task<TaskDto?> AddCommentAsync(string id, string userId, string content);
    Task<DashboardStats> GetDashboardStatsAsync(string userId);
}

public class TaskService : ITaskService
{
    private readonly IMongoDbContext _db;
    private readonly ILogger<TaskService> _logger;
    private readonly IAuditService _audit;
    private readonly ICacheService _cache;

    public TaskService(
        IMongoDbContext db, ILogger<TaskService> logger,
        IAuditService audit, ICacheService cache)
    {
        _db = db; _logger = logger; _audit = audit; _cache = cache;
    }

    public async Task<PagedResult<TaskDto>> GetTasksAsync(string userId, TaskQueryParams q)
    {
        var filter = Builders<TaskItem>.Filter.And(
            Builders<TaskItem>.Filter.Eq(t => t.UserId, userId),
            Builders<TaskItem>.Filter.Eq(t => t.IsDeleted, false));

        if (q.Status.HasValue)
            filter &= Builders<TaskItem>.Filter.Eq(t => t.Status, q.Status.Value);
        if (q.Priority.HasValue)
            filter &= Builders<TaskItem>.Filter.Eq(t => t.Priority, q.Priority.Value);
        if (!string.IsNullOrEmpty(q.ProjectId))
            filter &= Builders<TaskItem>.Filter.Eq(t => t.ProjectId, q.ProjectId);
        if (!string.IsNullOrEmpty(q.Tag))
            filter &= Builders<TaskItem>.Filter.AnyEq(t => t.Tags, q.Tag);
        if (!string.IsNullOrEmpty(q.Search))
            filter &= Builders<TaskItem>.Filter.Text(q.Search);

        var sort = q.Descending
            ? Builders<TaskItem>.Sort.Descending(q.SortBy)
            : Builders<TaskItem>.Sort.Ascending(q.SortBy);

        var total = await _db.Tasks.CountDocumentsAsync(filter);
        var skip = (q.Page - 1) * q.PageSize;

        var items = await _db.Tasks
            .Find(filter)
            .Sort(sort)
            .Skip(skip)
            .Limit(q.PageSize)
            .ToListAsync();

        return new PagedResult<TaskDto>(
            items.Select(MapToDto).ToList(),
            (int)total, q.Page, q.PageSize,
            (int)Math.Ceiling((double)total / q.PageSize));
    }

    public async Task<TaskDto?> GetByIdAsync(string id, string userId)
    {
        var task = await _db.Tasks
            .Find(t => t.Id == id && t.UserId == userId && !t.IsDeleted)
            .FirstOrDefaultAsync();
        return task == null ? null : MapToDto(task);
    }

    public async Task<TaskDto> CreateAsync(string userId, CreateTaskRequest request)
    {
        var task = new TaskItem
        {
            Title = request.Title,
            Description = request.Description ?? string.Empty,
            Priority = request.Priority,
            DueDate = request.DueDate,
            ProjectId = request.ProjectId,
            Tags = request.Tags ?? [],
            EstimatedHours = request.EstimatedHours,
            UserId = userId,
            Status = Models.TaskStatus.Todo
        };

        await _db.Tasks.InsertOneAsync(task);
        await _audit.LogAsync(userId, "CREATE", "Task", task.Id, null,
            System.Text.Json.JsonSerializer.Serialize(task), "", "");

        _logger.LogInformation("Task created: {TaskId} by {UserId}", task.Id, userId);
        _cache.Remove($"dashboard:{userId}");
        return MapToDto(task);
    }

    public async Task<TaskDto?> UpdateAsync(string id, string userId, UpdateTaskRequest request)
    {
        var existing = await _db.Tasks.Find(t => t.Id == id && t.UserId == userId && !t.IsDeleted)
            .FirstOrDefaultAsync();
        if (existing == null) return null;

        var updates = new List<UpdateDefinition<TaskItem>>();
        if (request.Title != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.Title, request.Title));
        if (request.Description != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.Description, request.Description));
        if (request.Priority != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.Priority, request.Priority.Value));
        if (request.DueDate != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.DueDate, request.DueDate));
        if (request.Tags != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.Tags, request.Tags));
        if (request.ActualHours != null) updates.Add(Builders<TaskItem>.Update.Set(t => t.ActualHours, request.ActualHours));

        if (request.Status.HasValue)
        {
            updates.Add(Builders<TaskItem>.Update.Set(t => t.Status, request.Status.Value));
            if (request.Status.Value == Models.TaskStatus.Done)
                updates.Add(Builders<TaskItem>.Update.Set(t => t.CompletedAt, DateTime.UtcNow));
        }

        updates.Add(Builders<TaskItem>.Update.Set(t => t.UpdatedAt, DateTime.UtcNow));
        var combined = Builders<TaskItem>.Update.Combine(updates);

        await _db.Tasks.UpdateOneAsync(t => t.Id == id && t.UserId == userId, combined);
        _cache.Remove($"dashboard:{userId}");

        var updated = await _db.Tasks.Find(t => t.Id == id).FirstOrDefaultAsync();
        return updated == null ? null : MapToDto(updated);
    }

    public async Task<bool> DeleteAsync(string id, string userId)
    {
        var result = await _db.Tasks.UpdateOneAsync(
            t => t.Id == id && t.UserId == userId,
            Builders<TaskItem>.Update.Set(t => t.IsDeleted, true).Set(t => t.UpdatedAt, DateTime.UtcNow));

        if (result.ModifiedCount > 0)
        {
            _cache.Remove($"dashboard:{userId}");
            await _audit.LogAsync(userId, "DELETE", "Task", id, null, null, "", "");
        }
        return result.ModifiedCount > 0;
    }

    public async Task<TaskDto?> AddCommentAsync(string id, string userId, string content)
    {
        var comment = new Comment { UserId = userId, Content = content };
        var result = await _db.Tasks.UpdateOneAsync(
            t => t.Id == id && !t.IsDeleted,
            Builders<TaskItem>.Update.Push(t => t.Comments, comment));

        if (result.ModifiedCount == 0) return null;
        var task = await _db.Tasks.Find(t => t.Id == id).FirstOrDefaultAsync();
        return task == null ? null : MapToDto(task);
    }

    public async Task<DashboardStats> GetDashboardStatsAsync(string userId)
    {
        var cacheKey = $"dashboard:{userId}";
        if (_cache.TryGet<DashboardStats>(cacheKey, out var cached)) return cached!;

        var tasks = await _db.Tasks
            .Find(t => t.UserId == userId && !t.IsDeleted)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var weekAgo = now.AddDays(-7);

        var stats = new DashboardStats(
            TotalTasks: tasks.Count,
            TodoCount: tasks.Count(t => t.Status == Models.TaskStatus.Todo),
            InProgressCount: tasks.Count(t => t.Status == Models.TaskStatus.InProgress),
            InReviewCount: tasks.Count(t => t.Status == Models.TaskStatus.InReview),
            DoneCount: tasks.Count(t => t.Status == Models.TaskStatus.Done),
            OverdueTasks: tasks.Count(t => t.DueDate.HasValue && t.DueDate < now && t.Status != Models.TaskStatus.Done),
            TasksCompletedThisWeek: tasks.Count(t => t.CompletedAt.HasValue && t.CompletedAt >= weekAgo),
            AvgCompletionHours: tasks.Where(t => t.ActualHours.HasValue).Select(t => t.ActualHours!.Value).DefaultIfEmpty().Average() is double avg && avg > 0 ? avg : null,
            RecentTasks: tasks.OrderByDescending(t => t.UpdatedAt).Take(5).Select(MapToDto).ToList(),
            Projects: []
        );

        _cache.Set(cacheKey, stats, TimeSpan.FromMinutes(5));
        return stats;
    }

    private static TaskDto MapToDto(TaskItem t) =>
        new(t.Id, t.Title, t.Description, t.Status, t.Priority,
            t.UserId, t.ProjectId, t.Tags, t.DueDate, t.CompletedAt,
            t.EstimatedHours, t.ActualHours,
            t.Comments.Select(c => new CommentDto(c.Id, c.UserId, c.Content, c.CreatedAt)).ToList(),
            t.CreatedAt, t.UpdatedAt);
}
