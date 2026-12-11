using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class SqlServerContainerFixture : IAsyncLifetime
{
    public const string DatabaseName = "PaymentEngine_EndToEndTests";

    private const string Password = "yourStrong(!)Password";

    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .WithDatabase(DatabaseName)
        .WithPassword(Password)
        .Build();

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        ConnectionString = new SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = DatabaseName
        }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }
}
