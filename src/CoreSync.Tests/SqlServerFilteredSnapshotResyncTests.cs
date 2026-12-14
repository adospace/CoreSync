using CoreSync.Sqlite;
using CoreSync.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using System;
using System.IO;
using System.Threading.Tasks;

namespace CoreSync.Tests;

/// <summary>
/// A server that filters by parent (only surveys marked active are sent, with their samples and
/// filters) can send a child without its parent: the parent's change was filtered out when it
/// happened, then the survey became active and a child was edited. The child fails its foreign key on
/// the device and is listed in <see cref="SqliteSyncProvider.UnappliedItems"/>.
/// <para>
/// The recovery a client can run on its own is to give the local store a new id: the server keeps
/// the download anchor per local store id, so it answers a store id it does not know with an initial
/// snapshot of everything the filter selects, parents included.
/// </para>
/// </summary>
[TestClass]
public class SqlServerFilteredSnapshotResyncTests
{
    private const string DbName = "CoreSync_FilteredSnapshotResync";

    private static string SqlServerConnectionStringFor(string databaseName)
        => new SqlConnectionStringBuilder(IntegrationTests.ConnectionString) { InitialCatalog = databaseName }.ConnectionString;

    private static async Task ExecuteSqlServer(string connectionString, string sql)
    {
        using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteSqlite(string connectionString, string sql)
    {
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarSqlite(string connectionString, string sql)
    {
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static SqlSyncProvider CreateServer(string connectionString)
        => new(new SqlSyncConfigurationBuilder(connectionString)
            .Table("Survey", selectIncrementalQuery: "SELECT * FROM [Survey] WHERE [Active] = 1")
            .Table("Sample", selectIncrementalQuery: "SELECT S.* FROM [Sample] S JOIN [Survey] V ON V.[Id] = S.[SurveyId] WHERE V.[Active] = 1")
            .Table("Filter", selectIncrementalQuery: "SELECT F.* FROM [Filter] F JOIN [Sample] S ON S.[Id] = F.[SampleId] JOIN [Survey] V ON V.[Id] = S.[SurveyId] WHERE V.[Active] = 1")
            .Build());

    // A new instance on every sync, as a mobile client does: the store id is read when it initializes.
    private static async Task<SqliteSyncProvider> CreateDevice(string connectionString)
    {
        var device = new SqliteSyncProvider(new SqliteSyncConfigurationBuilder(connectionString)
            .Table("Survey")
            .Table("Sample")
            .Table("Filter")
            .Build(), ProviderMode.Bidirectional);
        await device.ApplyProvisionAsync();
        return device;
    }

    [TestMethod]
    public async Task ChildOfAParentFilteredOutEarlier_IsUnapplied_AndANewStoreIdRepairsIt()
    {
        var deviceDbFile = Path.Combine(Path.GetTempPath(), $"FilteredSnapshotResync_{Guid.NewGuid()}.sqlite");
        var deviceConn = $"Data Source={deviceDbFile}";

        await ExecuteSqlServer(SqlServerConnectionStringFor("master"), $@"
            IF DB_ID('{DbName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{DbName}];
            END
            CREATE DATABASE [{DbName}];");
        var serverConn = SqlServerConnectionStringFor(DbName);

        try
        {
            const string ddl = @"
                CREATE TABLE [Survey] ([Id] INTEGER PRIMARY KEY, [Name] NVARCHAR(50) NOT NULL, [Active] BIT NOT NULL);
                CREATE TABLE [Sample] ([Id] INTEGER PRIMARY KEY, [SurveyId] INTEGER NOT NULL REFERENCES [Survey]([Id]));
                CREATE TABLE [Filter] ([Id] INTEGER PRIMARY KEY, [SampleId] INTEGER NOT NULL REFERENCES [Sample]([Id]), [Liters] INTEGER NOT NULL);";
            await ExecuteSqlServer(serverConn, ddl);
            await ExecuteSqlite(deviceConn, ddl.Replace("NVARCHAR(50)", "TEXT").Replace("BIT", "INTEGER"));

            var server = CreateServer(serverConn);
            await server.ApplyProvisionAsync();

            // An active survey the device works on, and an inactive one with a sample and a filter.
            await ExecuteSqlServer(serverConn, @"
                INSERT INTO [Survey] VALUES (1, 'active', 1), (2, 'inactive', 0);
                INSERT INTO [Sample] VALUES (20, 2);
                INSERT INTO [Filter] VALUES (200, 20, 1);");

            await new SyncAgent(await CreateDevice(deviceConn), server).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Survey]")).ShouldBe(1L);
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Sample]")).ShouldBe(0L, "the inactive survey's sample is filtered out");

            // The survey becomes active and its filters are edited; the sample itself is not touched.
            await ExecuteSqlServer(serverConn, @"
                UPDATE [Survey] SET [Active] = 1 WHERE [Id] = 2;
                UPDATE [Filter] SET [Liters] = 2 WHERE [Id] = 200;
                INSERT INTO [Filter] VALUES (201, 20, 3);");

            // Meanwhile the device edits the survey it works on, and has not uploaded it yet.
            await ExecuteSqlite(deviceConn, "UPDATE [Survey] SET [Name] = 'edited on device' WHERE [Id] = 1;");

            var device = await CreateDevice(deviceConn);
            await new SyncAgent(device, server).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Survey]")).ShouldBe(2L, "the survey has a new change, so it arrives");
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Sample]")).ShouldBe(0L, "the sample's only change is older than the anchor");
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Filter]")).ShouldBe(0L);
            device.UnappliedItems.Count.ShouldBe(2);
            device.UnappliedItems.ShouldAllBe(_ => _.TableName == "Filter");

            // An incremental sync does not send them again.
            device = await CreateDevice(deviceConn);
            await new SyncAgent(device, server).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Filter]")).ShouldBe(0L);
            device.UnappliedItems.ShouldBeEmpty();

            // Recovery: a new local store id makes the server serve an initial snapshot.
            await ExecuteSqlite(deviceConn, $"UPDATE [__CORE_SYNC_LOCAL_ID] SET [ID] = '{Guid.NewGuid()}';");

            device = await CreateDevice(deviceConn);
            await new SyncAgent(device, server).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            device.UnappliedItems.ShouldBeEmpty();
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Sample]")).ShouldBe(1L);
            (await ScalarSqlite(deviceConn, "SELECT COUNT(*) FROM [Filter]")).ShouldBe(2L);
            (await ScalarSqlite(deviceConn, "SELECT [Liters] FROM [Filter] WHERE [Id] = 200")).ShouldBe(2L);
            (await ScalarSqlite(deviceConn, "SELECT [Name] FROM [Survey] WHERE [Id] = 1")).ShouldBe("edited on device", "the device's edit was uploaded and is not overwritten");

            // And the device keeps syncing incrementally from the new anchor, in both directions.
            await ExecuteSqlServer(serverConn, "UPDATE [Filter] SET [Liters] = 9 WHERE [Id] = 201;");
            await ExecuteSqlite(deviceConn, "UPDATE [Sample] SET [SurveyId] = 1 WHERE [Id] = 20;");

            device = await CreateDevice(deviceConn);
            await new SyncAgent(device, server).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            device.UnappliedItems.ShouldBeEmpty();
            (await ScalarSqlite(deviceConn, "SELECT [Liters] FROM [Filter] WHERE [Id] = 201")).ShouldBe(9L);

            using var check = new SqlConnection(serverConn);
            await check.OpenAsync();
            using var cmd = check.CreateCommand();
            cmd.CommandText = "SELECT [SurveyId] FROM [Sample] WHERE [Id] = 20";
            (await cmd.ExecuteScalarAsync()).ShouldBe(1, "uploads still reach the server after the store id changed");
            cmd.CommandText = "SELECT [Name] FROM [Survey] WHERE [Id] = 1";
            (await cmd.ExecuteScalarAsync()).ShouldBe("edited on device");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            SqlConnection.ClearAllPools();
            if (File.Exists(deviceDbFile)) File.Delete(deviceDbFile);
            await ExecuteSqlServer(SqlServerConnectionStringFor("master"), $@"
                IF DB_ID('{DbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{DbName}];
                END");
        }
    }
}
