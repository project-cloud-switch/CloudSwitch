using CloudSwitch.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

public sealed class NotificationsPostgresFixture : IAsyncLifetime
{
    private readonly string? admin = Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES");
    private readonly string databaseName = "cloudswitch_notifications_test_" + Guid.NewGuid().ToString("N");
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(admin))
            return;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection))
            await create.ExecuteNonQueryAsync();
        ConnectionString = new NpgsqlConnectionStringBuilder(admin) { Database = databaseName }.ConnectionString;
        await using var db = CreateDb();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "permissions.sql")));
    }

    public CloudSwitchDbContext CreateDb() => new(new DbContextOptionsBuilder<CloudSwitchDbContext>()
        .UseNpgsql(ConnectionString).Options);

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(admin))
            return;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }
}
