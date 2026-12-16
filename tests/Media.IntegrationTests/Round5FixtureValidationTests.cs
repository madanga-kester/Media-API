using Media.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5FixtureValidationTests
{
    [Fact]
    public async Task Independent_fixtures_create_unique_database_names()
    {
        await using var first = await FixtureDatabase.CreateAsync();
        await using var second = await FixtureDatabase.CreateAsync();

        Assert.NotEqual(first.DatabaseName, second.DatabaseName);
        Assert.NotEqual(first.ConnectionString, second.ConnectionString);
        Assert.True(await FixtureDatabase.ExistsAsync(first.DatabaseName));
        Assert.True(await FixtureDatabase.ExistsAsync(second.DatabaseName));
    }

    [Fact]
    public async Task Fresh_fixture_applies_all_migrations_and_has_no_pending_migrations()
    {
        await using var fixture = await FixtureDatabase.CreateAsync();
        var options = new DbContextOptionsBuilder<MediaDb>().UseNpgsql(fixture.ConnectionString).Options;

        await using var db = new MediaDb(options);
        await db.Database.MigrateAsync();
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        var applied = await db.Database.GetAppliedMigrationsAsync();

        Assert.Empty(pending);
        Assert.NotEmpty(applied);
        Assert.Contains("20261211141512_Round7NearDuplicateCounterNotice", applied);
    }

    [Fact]
    public async Task Fixture_cleanup_drops_database_and_leaves_no_database_handle()
    {
        var fixture = await FixtureDatabase.CreateAsync();
        var databaseName = fixture.DatabaseName;
        Assert.True(await FixtureDatabase.ExistsAsync(databaseName));

        await fixture.DisposeAsync();

        Assert.False(await FixtureDatabase.ExistsAsync(databaseName));
    }

    [Fact]
    public async Task New_fixture_is_independent_from_stale_database_contents()
    {
        await using var stale = await FixtureDatabase.CreateAsync();
        var options = new DbContextOptionsBuilder<MediaDb>().UseNpgsql(stale.ConnectionString).Options;
        await using (var staleDb = new MediaDb(options))
        {
            staleDb.MediaAssets.Add(new Media.Domain.MediaAsset
            {
                Id = Guid.NewGuid(),
                TenantId = "stale-fixture-tenant",
                OwnerId = "stale-fixture-owner",
                OriginalFileName = "stale.bin",
                DetectedMimeType = "application/octet-stream",
                Extension = ".bin",
                FileSize = 1,
                MediaType = Media.Domain.MediaType.Document,
                OriginalStorageKey = "originals/stale.bin",
                ContentHash = "stale-fixture-hash"
            });
            await staleDb.SaveChangesAsync();
        }

        await using var fresh = await FixtureDatabase.CreateAsync();
        var freshOptions = new DbContextOptionsBuilder<MediaDb>().UseNpgsql(fresh.ConnectionString).Options;
        await using var freshDb = new MediaDb(freshOptions);

        Assert.Equal(0, await freshDb.MediaAssets.CountAsync());
        await using var staleDbCheck = new MediaDb(options);
        Assert.Equal(1, await staleDbCheck.MediaAssets.CountAsync());
    }

    [Fact]
    public void Delivery_inventory_lists_required_static_artifacts()
    {
        var root = FindRepositoryRoot();
        var inventory = File.ReadAllText(Path.Combine(root, "DELIVERY_INVENTORY.md"));
        var required = new[]
        {
            "src/Media.Api/appsettings.json",
            "src/Media.Worker/appsettings.json",
            "src/Media.Infrastructure/Migrations/ef-migrations.sql",
            "tests/Media.IntegrationTests/ApiIntegrationTests.cs",
            "tests/Media.IntegrationTests/Round3gReadinessIntegrationTests.cs",
            "src/Media.Infrastructure/AccountDataJobs.cs",
            "docs/COLLECTIONS.md",
            "docs/RESTRICTIONS.md",
            "docs/INTEGRATION.md",
            "docs/OPERATIONS.md",
            "CHANGELOG.md",
            "OPEN_QUESTIONS.md",
            "VALIDATION_RESULTS.md",
            "validation/round8-build-final.log",
            "validation/round8-unit-final.log",
            "validation/round8-integration-no-minio-final2.log",
            "validation/round8-ef-final.log",
            "validation/round8-audit.log"
        };

        foreach (var relativePath in required)
        {
            Assert.Contains(relativePath, inventory);
            Assert.True(File.Exists(Path.Combine(root, relativePath)), relativePath);
        }

        Assert.Contains("20261211141512_Round7NearDuplicateCounterNotice", inventory);
        Assert.True(File.Exists(Path.Combine(root, "src/Media.Application/Migrations/20261211141512_Round7NearDuplicateCounterNotice.cs")));
        Assert.True(File.Exists(Path.Combine(root, "src/Media.Application/Migrations/20261211141512_Round7NearDuplicateCounterNotice.Designer.cs")));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DELIVERY_INVENTORY.md"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}

internal sealed class FixtureDatabase : IAsyncDisposable
{
    private readonly string adminConnectionString;
    private bool disposed;

    private FixtureDatabase(string databaseName, string connectionString, string adminConnectionString)
    {
        DatabaseName = databaseName;
        ConnectionString = connectionString;
        this.adminConnectionString = adminConnectionString;
    }

    public string DatabaseName { get; }
    public string ConnectionString { get; }

    public static async Task<FixtureDatabase> CreateAsync()
    {
        var configured = Environment.GetEnvironmentVariable("ConnectionStrings__MediaDb");
        var builder = new NpgsqlConnectionStringBuilder(string.IsNullOrWhiteSpace(configured)
            ? "Host=127.0.0.1;Port=5432;Database=postgres;Username=mabiz;Password=mabiz"
            : configured);
        var admin = new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Database = "postgres" };
        var databaseName = "mabiz_media_fixture_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE DATABASE \"" + databaseName + "\"";
            await command.ExecuteNonQueryAsync();
        }

        builder.Database = databaseName;
        var options = new DbContextOptionsBuilder<MediaDb>().UseNpgsql(builder.ConnectionString).Options;
        await using (var db = new MediaDb(options)) await db.Database.MigrateAsync();
        return new FixtureDatabase(databaseName, builder.ConnectionString, admin.ConnectionString);
    }

    public static async Task<bool> ExistsAsync(string databaseName)
    {
        var configured = Environment.GetEnvironmentVariable("ConnectionStrings__MediaDb");
        var builder = new NpgsqlConnectionStringBuilder(string.IsNullOrWhiteSpace(configured)
            ? "Host=127.0.0.1;Port=5432;Database=postgres;Username=mabiz;Password=mabiz"
            : configured) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = $1)";
        command.Parameters.AddWithValue(databaseName);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP DATABASE IF EXISTS \"" + DatabaseName + "\" WITH (FORCE)";
        await command.ExecuteNonQueryAsync();
    }
}
