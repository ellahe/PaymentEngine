using Microsoft.EntityFrameworkCore;
using PaymentEngine.Infrastructure.Persistence;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class SqlServerFixture : IAsyncLifetime
{
    private const string TestDatabaseName = "PaymentEngine_IntegrationTests";

    private const string ConnectionString =
        "Server=localhost;Database=PaymentEngine_IntegrationTests;Integrated Security=True;TrustServerCertificate=True;";

    private static readonly SemaphoreSlim InitializationLock = new(1, 1);
    private static bool _initialized;

    public PaymentEngineDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<PaymentEngineDbContext>()
            .UseSqlServer(ConnectionString)
            .Options;

        return new PaymentEngineDbContext(options);
    }

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        await InitializationLock.WaitAsync();
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var dbContext = CreateDbContext();

            // Never drop or migrate a database unless it is exactly the dedicated integration-test database.
            EnsureExpectedDatabase(dbContext);

            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));

            if (await dbContext.Database.CanConnectAsync())
            {
                var hasMigrationsHistory = await dbContext.Database
                    .SqlQueryRaw<int>(
                        "SELECT CASE WHEN OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL THEN 0 ELSE 1 END AS [Value]")
                    .SingleAsync();

                if (hasMigrationsHistory == 0)
                {
                    // The dedicated test database predates EF Core migrations (for example, it was
                    // created with EnsureCreatedAsync before the initial migration existed). Recreate
                    // only this verified test database so the schema is produced by the migrations.
                    await dbContext.Database.EnsureDeletedAsync();
                }
            }

            await dbContext.Database.MigrateAsync();

            _initialized = true;
        }
        finally
        {
            InitializationLock.Release();
        }
    }

    public Task DisposeAsync()
    {
        return Task.CompletedTask;
    }

    private static void EnsureExpectedDatabase(PaymentEngineDbContext dbContext)
    {
        var databaseName = dbContext.Database.GetDbConnection().Database;

        if (!string.Equals(databaseName, TestDatabaseName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to drop or migrate unexpected database '{databaseName}'. Expected '{TestDatabaseName}'.");
        }
    }
}
