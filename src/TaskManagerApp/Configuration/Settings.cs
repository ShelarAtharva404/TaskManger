namespace TaskManagerApp.Configuration;

public class MongoDbSettings
{
    public string ConnectionString { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "taskmanager";
}

public class JwtSettings
{
    public string Secret { get; set; } = string.Empty;
    public string Issuer { get; set; } = "TaskManagerAPI";
    public string Audience { get; set; } = "TaskManagerClients";
    public int ExpirationMinutes { get; set; } = 60;
}
