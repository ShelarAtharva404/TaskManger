using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using Microsoft.Extensions.Options;
using TaskManagerApp.Configuration;
using TaskManagerApp.Models;
using Polly;
using Polly.Retry;

namespace TaskManagerApp.Data;

public interface IMongoDbContext
{
    IMongoCollection<User> Users { get; }
    IMongoCollection<TaskItem> Tasks { get; }
    IMongoCollection<Project> Projects { get; }
    IMongoCollection<AuditLog> AuditLogs { get; }
    IMongoClient Client { get; }
    Task SeedAsync();
}

public class MongoDbContext : IMongoDbContext
{
    private readonly IMongoDatabase _db;
    private readonly ILogger<MongoDbContext> _logger;
    private readonly AsyncRetryPolicy _retryPolicy;

    public IMongoClient Client { get; }

    public MongoDbContext(IOptions<MongoDbSettings> settings, ILogger<MongoDbContext> logger)
    {
        _logger = logger;
        _retryPolicy = Policy
            .Handle<MongoException>()
            .Or<TimeoutException>()
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                onRetry: (ex, delay, attempt, _) =>
                    _logger.LogWarning(ex, "MongoDB retry {Attempt} after {Delay}s", attempt, delay.TotalSeconds));

        var clientSettings = MongoClientSettings.FromConnectionString(settings.Value.ConnectionString);
        clientSettings.ServerApi = new ServerApi(ServerApiVersion.V1);
        clientSettings.ConnectTimeout = TimeSpan.FromSeconds(10);
        clientSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(15);
        clientSettings.HeartbeatInterval = TimeSpan.FromSeconds(10);
        clientSettings.MaxConnectionPoolSize = 50;
        clientSettings.MinConnectionPoolSize = 5;

        Client = new MongoClient(clientSettings);
        _db = Client.GetDatabase(settings.Value.DatabaseName);

        EnsureIndexes();
        _logger.LogInformation("MongoDB context initialized for database: {Database}", settings.Value.DatabaseName);
    }

    public IMongoCollection<User> Users => _db.GetCollection<User>("users");
    public IMongoCollection<TaskItem> Tasks => _db.GetCollection<TaskItem>("tasks");
    public IMongoCollection<Project> Projects => _db.GetCollection<Project>("projects");
    public IMongoCollection<AuditLog> AuditLogs => _db.GetCollection<AuditLog>("audit_logs");

    private void EnsureIndexes()
    {
        // Users indexes
        Users.Indexes.CreateManyAsync([
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(u => u.Email),
                new CreateIndexOptions { Unique = true, Name = "idx_users_email" }),
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(u => u.Username),
                new CreateIndexOptions { Unique = true, Name = "idx_users_username" }),
        ]);

        // Tasks indexes
        Tasks.Indexes.CreateManyAsync([
            new CreateIndexModel<TaskItem>(
                Builders<TaskItem>.IndexKeys.Ascending(t => t.UserId),
                new CreateIndexOptions { Name = "idx_tasks_userId" }),
            new CreateIndexModel<TaskItem>(
                Builders<TaskItem>.IndexKeys
                    .Ascending(t => t.UserId)
                    .Ascending(t => t.Status),
                new CreateIndexOptions { Name = "idx_tasks_userId_status" }),
            new CreateIndexModel<TaskItem>(
                Builders<TaskItem>.IndexKeys.Ascending(t => t.DueDate),
                new CreateIndexOptions { Name = "idx_tasks_dueDate" }),
            new CreateIndexModel<TaskItem>(
                Builders<TaskItem>.IndexKeys.Text(t => t.Title).Text(t => t.Description),
                new CreateIndexOptions { Name = "idx_tasks_fulltext" }),
        ]);

        // Audit logs (TTL - 90 days)
        AuditLogs.Indexes.CreateOneAsync(
            new CreateIndexModel<AuditLog>(
                Builders<AuditLog>.IndexKeys.Ascending(a => a.CreatedAt),
                new CreateIndexOptions
                {
                    Name = "idx_auditlogs_ttl",
                    ExpireAfter = TimeSpan.FromDays(90)
                }));

        _logger.LogInformation("MongoDB indexes ensured");
    }

    public async Task SeedAsync()
    {
        var adminExists = await Users.Find(u => u.Email == "admin@taskmanager.com").AnyAsync();
        if (adminExists) return;

        _logger.LogInformation("Seeding initial data...");

        var admin = new User
        {
            Email = "admin@taskmanager.com",
            Username = "admin",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Admin@1234!", workFactor: 12),
            FirstName = "System",
            LastName = "Admin",
            Role = "Admin",
            IsEmailVerified = true
        };
        await Users.InsertOneAsync(admin);

        var user = new User
        {
            Email = "demo@taskmanager.com",
            Username = "demouser",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Demo@1234!", workFactor: 12),
            FirstName = "Demo",
            LastName = "User",
            Role = "User",
            IsEmailVerified = true
        };
        await Users.InsertOneAsync(user);

        var project = new Project
        {
            Name = "Demo Project",
            Description = "A sample project to showcase the TaskManager API",
            OwnerId = user.Id,
            MemberIds = [user.Id, admin.Id],
            Color = "#6366f1"
        };
        await Projects.InsertOneAsync(project);

        var tasks = new List<TaskItem>
        {
            new() { Title = "Set up CI/CD pipeline",    Description = "Configure GitHub Actions",   UserId = user.Id, ProjectId = project.Id, Status = Models.TaskStatus.Done,       Priority = TaskPriority.Critical, Tags = ["devops","automation"] },
            new() { Title = "Deploy to Kubernetes",     Description = "Configure K8s manifests",    UserId = user.Id, ProjectId = project.Id, Status = Models.TaskStatus.InProgress, Priority = TaskPriority.High,    Tags = ["kubernetes","infra"] },
            new() { Title = "Set up monitoring",        Description = "Prometheus + Grafana",        UserId = user.Id, ProjectId = project.Id, Status = Models.TaskStatus.InProgress, Priority = TaskPriority.High,    Tags = ["monitoring","observability"] },
            new() { Title = "Configure Terraform",      Description = "IaC for AWS infrastructure", UserId = user.Id, ProjectId = project.Id, Status = Models.TaskStatus.Todo,       Priority = TaskPriority.Medium,  Tags = ["terraform","aws"] },
            new() { Title = "Write unit tests",         Description = "Achieve 80% code coverage",  UserId = user.Id, ProjectId = project.Id, Status = Models.TaskStatus.Todo,       Priority = TaskPriority.Medium,  Tags = ["testing"] },
        };
        await Tasks.InsertManyAsync(tasks);

        _logger.LogInformation("Seed data inserted successfully");
    }
}
