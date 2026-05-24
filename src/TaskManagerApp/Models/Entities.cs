using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace TaskManagerApp.Models;

// ─── Base Entity ─────────────────────────────────────────────────────────────
public abstract class BaseEntity
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [BsonElement("updatedAt")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [BsonElement("isDeleted")]
    public bool IsDeleted { get; set; } = false;
}

// ─── User ─────────────────────────────────────────────────────────────────────
public class User : BaseEntity
{
    [BsonElement("email")]
    public string Email { get; set; } = string.Empty;

    [BsonElement("username")]
    public string Username { get; set; } = string.Empty;

    [BsonElement("passwordHash")]
    public string PasswordHash { get; set; } = string.Empty;

    [BsonElement("firstName")]
    public string FirstName { get; set; } = string.Empty;

    [BsonElement("lastName")]
    public string LastName { get; set; } = string.Empty;

    [BsonElement("role")]
    public string Role { get; set; } = "User";

    [BsonElement("isEmailVerified")]
    public bool IsEmailVerified { get; set; } = false;

    [BsonElement("refreshTokens")]
    public List<RefreshToken> RefreshTokens { get; set; } = [];

    [BsonElement("lastLoginAt")]
    public DateTime? LastLoginAt { get; set; }

    [BsonElement("failedLoginAttempts")]
    public int FailedLoginAttempts { get; set; } = 0;

    [BsonElement("lockedUntil")]
    public DateTime? LockedUntil { get; set; }
}

public class RefreshToken
{
    [BsonElement("token")]
    public string Token { get; set; } = string.Empty;

    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    [BsonElement("createdByIp")]
    public string CreatedByIp { get; set; } = string.Empty;

    [BsonElement("revokedAt")]
    public DateTime? RevokedAt { get; set; }

    public bool IsExpired => DateTime.UtcNow >= ExpiresAt;
    public bool IsRevoked => RevokedAt != null;
    public bool IsActive => !IsRevoked && !IsExpired;
}

// ─── Task ─────────────────────────────────────────────────────────────────────
public class TaskItem : BaseEntity
{
    [BsonElement("title")]
    public string Title { get; set; } = string.Empty;

    [BsonElement("description")]
    public string Description { get; set; } = string.Empty;

    [BsonElement("status")]
    public TaskStatus Status { get; set; } = TaskStatus.Todo;

    [BsonElement("priority")]
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;

    [BsonElement("userId")]
    [BsonRepresentation(BsonType.ObjectId)]
    public string UserId { get; set; } = string.Empty;

    [BsonElement("projectId")]
    [BsonRepresentation(BsonType.ObjectId)]
    public string? ProjectId { get; set; }

    [BsonElement("tags")]
    public List<string> Tags { get; set; } = [];

    [BsonElement("dueDate")]
    public DateTime? DueDate { get; set; }

    [BsonElement("completedAt")]
    public DateTime? CompletedAt { get; set; }

    [BsonElement("estimatedHours")]
    public double? EstimatedHours { get; set; }

    [BsonElement("actualHours")]
    public double? ActualHours { get; set; }

    [BsonElement("attachments")]
    public List<Attachment> Attachments { get; set; } = [];

    [BsonElement("comments")]
    public List<Comment> Comments { get; set; } = [];
}

public enum TaskStatus { Todo, InProgress, InReview, Done, Cancelled }
public enum TaskPriority { Low, Medium, High, Critical }

public class Attachment
{
    [BsonElement("fileName")] public string FileName { get; set; } = string.Empty;
    [BsonElement("url")] public string Url { get; set; } = string.Empty;
    [BsonElement("uploadedAt")] public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}

public class Comment
{
    [BsonElement("id")]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    [BsonElement("userId")]
    [BsonRepresentation(BsonType.ObjectId)]
    public string UserId { get; set; } = string.Empty;

    [BsonElement("content")]
    public string Content { get; set; } = string.Empty;

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// ─── Project ─────────────────────────────────────────────────────────────────
public class Project : BaseEntity
{
    [BsonElement("name")]
    public string Name { get; set; } = string.Empty;

    [BsonElement("description")]
    public string Description { get; set; } = string.Empty;

    [BsonElement("ownerId")]
    [BsonRepresentation(BsonType.ObjectId)]
    public string OwnerId { get; set; } = string.Empty;

    [BsonElement("memberIds")]
    public List<string> MemberIds { get; set; } = [];

    [BsonElement("color")]
    public string Color { get; set; } = "#6366f1";

    [BsonElement("isArchived")]
    public bool IsArchived { get; set; } = false;
}

// ─── Audit Log ───────────────────────────────────────────────────────────────
public class AuditLog : BaseEntity
{
    [BsonElement("userId")] public string UserId { get; set; } = string.Empty;
    [BsonElement("action")] public string Action { get; set; } = string.Empty;
    [BsonElement("entityType")] public string EntityType { get; set; } = string.Empty;
    [BsonElement("entityId")] public string EntityId { get; set; } = string.Empty;
    [BsonElement("oldValues")] public string? OldValues { get; set; }
    [BsonElement("newValues")] public string? NewValues { get; set; }
    [BsonElement("ipAddress")] public string IpAddress { get; set; } = string.Empty;
    [BsonElement("userAgent")] public string UserAgent { get; set; } = string.Empty;
}
