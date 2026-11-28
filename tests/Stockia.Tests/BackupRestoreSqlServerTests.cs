using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Xunit;

namespace Stockia.Tests;

/// <summary>Item 23, SR-37 (runs only in GitHub Actions, on the real SQL Server): the same statements as
/// ops/backup/Backup-Stockia.ps1 and Test-StockiaRestore.ps1. A backup with CHECKSUM is verified, restored as a
/// separate database, and the copy holds the data that was there at backup time, with a balanced journal.</summary>
[Collection("SqlServer")]
public class BackupRestoreSqlServerTests
{
    private const string Copy = "StockiaDb_RestoreTest_CI";
    private const string BackupFile = "/var/opt/mssql/data/stockia_ci_test.bak";   // inside the SQL Server container

    private static string Connection => Environment.GetEnvironmentVariable("STOCKIA_TEST_CONNECTION")!;

    private static async Task ExecuteAsync(SqlConnection c, string sql)
    {
        await using var command = new SqlCommand(sql, c) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection c, string sql)
    {
        await using var command = new SqlCommand(sql, c) { CommandTimeout = 300 };
        return (T)(await command.ExecuteScalarAsync())!;
    }

    [SqlServerFact]
    public async Task A_verified_backup_restores_as_a_separate_database_with_the_data_it_had()
    {
        // a marker the copy must contain, and one written after the backup that it must not
        var options = new DbContextOptionsBuilder<StockiaDbContext>().UseSqlServer(Connection).Options;
        var before = "Backup marker " + Guid.NewGuid().ToString("N")[..8];
        var after = "After backup " + Guid.NewGuid().ToString("N")[..8];
        await using (var db = new StockiaDbContext(options))
        {
            db.Companies.Add(new Company { Name = before, BaseCurrency = "USD" });
            await db.SaveChangesAsync();
        }

        var live = new SqlConnectionStringBuilder(Connection);
        var database = live.InitialCatalog;
        await using var master = new SqlConnection(new SqlConnectionStringBuilder(Connection) { InitialCatalog = "master" }.ConnectionString);
        await master.OpenAsync();
        try
        {
            // Backup-Stockia.ps1: BACKUP with CHECKSUM, then RESTORE VERIFYONLY
            await ExecuteAsync(master, $"BACKUP DATABASE [{database}] TO DISK = N'{BackupFile}' WITH CHECKSUM, INIT, COPY_ONLY;");
            await ExecuteAsync(master, $"RESTORE VERIFYONLY FROM DISK = N'{BackupFile}' WITH CHECKSUM;");

            await using (var db = new StockiaDbContext(options))
            {
                db.Companies.Add(new Company { Name = after, BaseCurrency = "USD" });
                await db.SaveChangesAsync();
            }

            // Test-StockiaRestore.ps1: restore as a separate database, with its own files, then CHECKDB
            var moves = new List<string>();
            await using (var list = new SqlCommand($"RESTORE FILELISTONLY FROM DISK = N'{BackupFile}';", master))
            await using (var reader = await list.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                {
                    var logical = reader.GetString(reader.GetOrdinal("LogicalName"));
                    var suffix = reader.GetString(reader.GetOrdinal("Type")) == "L" ? "_log.ldf" : ".mdf";
                    moves.Add($"MOVE N'{logical}' TO N'/var/opt/mssql/data/{Copy}{suffix}'");
                }
            await ExecuteAsync(master, $"RESTORE DATABASE [{Copy}] FROM DISK = N'{BackupFile}' WITH {string.Join(", ", moves)}, REPLACE, CHECKSUM, RECOVERY;");
            await ExecuteAsync(master, $"DBCC CHECKDB ([{Copy}]) WITH NO_INFOMSGS;");

            // the copy has what was there at backup time, and nothing written after it
            Assert.Equal(1, await ScalarAsync<int>(master, $"SELECT COUNT(*) FROM [{Copy}].dbo.Company WHERE Name = N'{before}'"));
            Assert.Equal(0, await ScalarAsync<int>(master, $"SELECT COUNT(*) FROM [{Copy}].dbo.Company WHERE Name = N'{after}'"));

            // and its journal still balances (debits = credits), to the cent
            var debit = await ScalarAsync<decimal>(master, $"SELECT ISNULL(SUM(Debit), 0) FROM [{Copy}].dbo.JournalLine");
            var credit = await ScalarAsync<decimal>(master, $"SELECT ISNULL(SUM(Credit), 0) FROM [{Copy}].dbo.JournalLine");
            Assert.Equal(debit, credit);

            // the application's own model reads the restored database
            var restored = new SqlConnectionStringBuilder(Connection) { InitialCatalog = Copy }.ConnectionString;
            await using var copy = new StockiaDbContext(new DbContextOptionsBuilder<StockiaDbContext>().UseSqlServer(restored).Options);
            Assert.True(await copy.Companies.AnyAsync(c => c.Name == before));
        }
        finally
        {
            SqlConnection.ClearAllPools();   // release the copy, so it can be dropped
            await ExecuteAsync(master, $"IF DB_ID(N'{Copy}') IS NOT NULL BEGIN ALTER DATABASE [{Copy}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Copy}]; END");
        }
    }
}