using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

/// <summary>
/// SQL Server 2022 Express real (Testcontainers). O diretório de backup é montado no container para que
/// o SQL Server grave os arquivos e o agente calcule o SHA-256 do lado de fora, como no SQL-01.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string ServerBackupDirectory = "/var/opt/bim-backups";
    public string LocalBackupDirectory { get; } = Path.Combine(Path.GetTempPath(), $"bim-sql-{Guid.NewGuid():N}");
    private MsSqlContainer _container = null!;

    public string ConnectionString => new SqlConnectionStringBuilder(_container.GetConnectionString()) { TrustServerCertificate = true }.ConnectionString;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(LocalBackupDirectory);
        // O SQL Server do container roda como mssql (uid 10001) e cria os backups com modo 640. Com o bit setgid no diretório,
        // arquivos e subpastas herdam o grupo de quem roda os testes, que assim consegue ler (no CI o runner não é root).
        // É a mesma configuração recomendada para o agente no Linux (README, "SQL Server e backups").
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(LocalBackupDirectory, (UnixFileMode)0b111_111_111 | UnixFileMode.SetGroup);
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithEnvironment("MSSQL_PID", "Express")
            .WithBindMount(LocalBackupDirectory, ServerBackupDirectory)
            .Build();
        await _container.StartAsync();
    }

    public async Task<string> CreateDatabaseAsync(string name, string recovery = "FULL")
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        var q = name.Replace("]", "]]");
        await using var cmd = new SqlCommand($"CREATE DATABASE [{q}]; ALTER DATABASE [{q}] SET RECOVERY {recovery};", c);
        await cmd.ExecuteNonQueryAsync();
        return name;
    }

    public async Task ExecAsync(string database, string sql)
    {
        await using var c = new SqlConnection(new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = database }.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        try { Directory.Delete(LocalBackupDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sqlserver";
}
