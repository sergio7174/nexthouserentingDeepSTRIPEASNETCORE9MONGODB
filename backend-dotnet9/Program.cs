// Program.cs

using System.Text.Json.Serialization;
using backend_dotnet9.Services;
using Microsoft.Extensions.FileProviders;
using MongoDB.Driver;

// Load .env file if present in the project directory
var envFilePath = Path.Combine(Directory.GetCurrentDirectory(), ".env");
if (File.Exists(envFilePath))
{
    foreach (var rawLine in File.ReadAllLines(envFilePath))
    {
        var line = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
        {
            continue;
        }

        var separatorIndex = line.IndexOf('=');
        if (separatorIndex <= 0)
        {
            continue;
        }

        var key = line[..separatorIndex].Trim();
        var value = line[(separatorIndex + 1)..].Trim().Trim('"').Trim('\'');
        Environment.SetEnvironmentVariable(key, value);
    }
}

var builder = WebApplication.CreateBuilder(args);

var uploadsPath = Path.Combine(builder.Environment.ContentRootPath, "uploads");
Directory.CreateDirectory(uploadsPath);

var mongoConnectionString =
    Environment.GetEnvironmentVariable("MONGO_URI")
    ?? builder.Configuration["MongoSettings:ConnectionString"]
    ?? "mongodb://127.0.0.1:27017";

var mongoDatabaseName =
    Environment.GetEnvironmentVariable("MONGO_DB_NAME")
    ?? builder.Configuration["MongoSettings:DatabaseName"]
    ?? "houserenting";

var rawPort =
    Environment.GetEnvironmentVariable("PORT")
    ?? builder.Configuration["ServerSettings:Port"];

var port = int.TryParse(rawPort, out var parsedPort) && parsedPort > 0
    ? parsedPort
    : 5000;

var listenUrl = $"http://0.0.0.0:{port}";

builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoConnectionString));
builder.Services.AddSingleton(sp =>
{
    var client = sp.GetRequiredService<IMongoClient>();
    var db = client.GetDatabase(mongoDatabaseName);
    db.RunCommand<MongoDB.Bson.BsonDocument>(new MongoDB.Bson.BsonDocument("ping", 1));
    Console.WriteLine($"[.NET 9] Connected to MongoDB database: '{mongoDatabaseName}'");
    return db;
});
builder.Services.AddSingleton<MongoDbService>();
builder.Services.AddSingleton<TokenService>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("NextJsCors", policy =>
    {
        policy.WithOrigins("http://localhost:3000", "http://127.0.0.1:3000")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

var app = builder.Build();

var mongoDatabase = app.Services.GetRequiredService<IMongoDatabase>();
mongoDatabase.RunCommand<MongoDB.Bson.BsonDocument>(new MongoDB.Bson.BsonDocument("ping", 1));
Console.WriteLine($"[.NET 9] MongoDB connection verified on database: '{mongoDatabase.DatabaseNamespace.DatabaseName}'");

app.UseCors("NextJsCors");

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploadsPath),
    RequestPath = "/uploads"
});

app.MapGet("/health", async (IMongoDatabase db) =>
{
    await db.RunCommandAsync<MongoDB.Bson.BsonDocument>(new MongoDB.Bson.BsonDocument("ping", 1));
    Console.WriteLine($"[.NET 9] Health check OK -> MongoDB database '{db.DatabaseNamespace.DatabaseName}'");
    return Results.Ok(new
    {
        status = "ok",
        database = "mongodb",
        connected = true,
        dbName = db.DatabaseNamespace.DatabaseName,
        port
    });
});

app.MapControllers();

Console.WriteLine($"[.NET 9] Backend API is running in port: {port} ({listenUrl})");
app.Run(listenUrl);


// dotnet build
// dotnet run