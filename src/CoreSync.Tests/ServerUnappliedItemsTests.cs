using CoreSync.MySql;
using CoreSync.PostgreSQL;
using CoreSync.Sqlite;
using CoreSync.SqlServer;
using CoreSync.SqlServerCT;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySqlConnector;
using Npgsql;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CoreSync.Tests;

/// <summary>
/// <see cref="IUnappliedItemsSource.UnappliedItems"/> on the SQL Server, PostgreSQL and MySQL providers.
/// <para>
/// Those providers do not fail the change set on a foreign key violation: SQL Server's statements print
/// the error from a CATCH block, PostgreSQL and MySQL roll back to a savepoint. The item is retried in
/// later passes and, when it never applies, committed past with a warning. The scenario is a peer that
/// uploads children whose parent is in neither the store nor the change set.
/// </para>
/// </summary>
[TestClass]
public class ServerUnappliedItemsTests
{
    private const string SqliteDdl = @"
        CREATE TABLE [Parent] ([Id] INTEGER PRIMARY KEY, [Name] TEXT NOT NULL);
        CREATE TABLE [Child] ([Id] INTEGER PRIMARY KEY, [ParentId] INTEGER NOT NULL REFERENCES [Parent]([Id]));";

    #region Peer

    private static async Task ExecuteSqlite(string connectionString, string sql)
    {
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Runs <paramref name="body"/> with a provisioned SQLite peer holding Parent 1 (Children 100, 101) and
    /// Parent 2 (Child 200).
    /// </summary>
    private static async Task WithPeer(Func<SqliteSyncProvider, Task> body)
    {
        var peerFile = Path.Combine(Path.GetTempPath(), $"ServerUnapplied_peer_{Guid.NewGuid()}.sqlite");
        var peerConn = $"Data Source={peerFile}";
        try
        {
            await ExecuteSqlite(peerConn, SqliteDdl);
            var peer = new SqliteSyncProvider(new SqliteSyncConfigurationBuilder(peerConn).Table("Parent").Table("Child").Build());
            await peer.ApplyProvisionAsync();

            await ExecuteSqlite(peerConn, @"
                INSERT INTO [Parent] VALUES (1, 'one'), (2, 'two');
                INSERT INTO [Child] VALUES (100, 1), (101, 1), (200, 2);");

            await body(peer);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(peerFile)) File.Delete(peerFile);
        }
    }

    /// <summary>
    /// The peer's changes for <paramref name="store"/>, without Parent 1: Children 100 and 101 are orphans.
    /// </summary>
    private static async Task<SyncChangeSet> ChangesWithoutParentOne(SqliteSyncProvider peer, ISyncProvider store)
    {
        var changeSet = await peer.GetChangesAsync(await store.GetStoreIdAsync());
        return new SyncChangeSet(
            changeSet.SourceAnchor,
            changeSet.TargetAnchor,
            changeSet.Items.Where(_ => !(_.TableName == "Parent" && Convert.ToInt64(_.Values["Id"].Value) == 1)).ToList());
    }

    #endregion

    /// <summary>
    /// The scenario every provider goes through, given a way to count rows in its store.
    /// </summary>
    private static async Task OrphansAreListedWithTheirError(ISyncProvider store, Func<string, Task<long>> count)
    {
        store.ShouldBeAssignableTo<IUnappliedItemsSource>();
        var source = (IUnappliedItemsSource)store;
        source.UnappliedItems.ShouldBeEmpty();

        await WithPeer(async peer =>
        {
            var anchor = await store.ApplyChangesAsync(await ChangesWithoutParentOne(peer, store));
            anchor.ShouldNotBeNull("the rest of the change set is still committed, as before");

            (await count("Parent")).ShouldBe(1);
            (await count("Child")).ShouldBe(1, "Child 200 has its parent; 100 and 101 do not");

            source.UnappliedItems.Count.ShouldBe(2);
            source.UnappliedItems.ShouldAllBe(_ => _.TableName == "Child");
            source.UnappliedItems.Select(_ => Convert.ToInt64(_.Item.Values["Id"].Value)).OrderBy(_ => _).ShouldBe(new long[] { 100, 101 });
            source.UnappliedItems.ShouldAllBe(_ => _.AttemptedChangeType == ChangeType.Insert);
            source.UnappliedItems.ShouldAllBe(_ => _.Error != null && _.Error.Message.IndexOf("foreign key", StringComparison.OrdinalIgnoreCase) >= 0);

            // The full change set, Parent 1 included, applies cleanly and resets the list.
            await store.ApplyChangesAsync(await peer.GetChangesAsync(await store.GetStoreIdAsync()), _ => ConflictResolution.ForceWrite);
            source.UnappliedItems.ShouldBeEmpty();
            (await count("Child")).ShouldBe(3);
        });
    }

    [TestMethod]
    public async Task SqlServer_OrphanedChildren_AreListedWithTheirError()
    {
        const string dbName = "CoreSync_ServerUnapplied_SqlServer";
        var master = new SqlConnectionStringBuilder(IntegrationTests.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var connStr = new SqlConnectionStringBuilder(IntegrationTests.ConnectionString) { InitialCatalog = dbName }.ConnectionString;

        async Task Execute(string cs, string sql)
        {
            using var conn = new SqlConnection(cs);
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        var drop = $"IF DB_ID('{dbName}') IS NOT NULL BEGIN ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]; END";
        await Execute(master, drop + $" CREATE DATABASE [{dbName}];");
        try
        {
            await Execute(connStr, @"
                CREATE TABLE [Parent] ([Id] BIGINT PRIMARY KEY, [Name] NVARCHAR(50) NOT NULL);
                CREATE TABLE [Child] ([Id] BIGINT PRIMARY KEY, [ParentId] BIGINT NOT NULL REFERENCES [Parent]([Id]));");

            var store = new SqlSyncProvider(new SqlSyncConfigurationBuilder(connStr).Table("Parent").Table("Child").Build());
            await store.ApplyProvisionAsync();

            await OrphansAreListedWithTheirError(store, async table =>
            {
                using var conn = new SqlConnection(connStr);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT_BIG(*) FROM [{table}]";
                return (long)(await cmd.ExecuteScalarAsync())!;
            });
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Execute(master, drop);
        }
    }

    [TestMethod]
    public async Task PostgreSQL_OrphanedChildren_AreListedWithTheirError()
    {
        const string dbName = "coresync_server_unapplied";
        var admin = IntegrationTests.PostgreSQLConnectionString;
        var connStr = new NpgsqlConnectionStringBuilder(admin) { Database = dbName }.ConnectionString;

        async Task Execute(string cs, string sql)
        {
            using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        NpgsqlConnection.ClearAllPools();
        await Execute(admin, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)");
        await Execute(admin, $"CREATE DATABASE \"{dbName}\"");
        try
        {
            await Execute(connStr, @"
                CREATE TABLE ""Parent"" (""Id"" BIGINT PRIMARY KEY, ""Name"" TEXT NOT NULL);
                CREATE TABLE ""Child"" (""Id"" BIGINT PRIMARY KEY, ""ParentId"" BIGINT NOT NULL REFERENCES ""Parent""(""Id""));");

            var store = new PostgreSQLSyncProvider(new PostgreSQLSyncConfigurationBuilder(connStr).Table("Parent").Table("Child").Build());
            await store.ApplyProvisionAsync();

            await OrphansAreListedWithTheirError(store, async table =>
            {
                using var conn = new NpgsqlConnection(connStr);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                return (long)(await cmd.ExecuteScalarAsync())!;
            });
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Execute(admin, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)");
        }
    }

    [TestMethod]
    public async Task MySql_OrphanedChildren_AreListedWithTheirError()
    {
        const string dbName = "coresync_server_unapplied";
        var admin = IntegrationTests.MySqlConnectionString;
        var connStr = IntegrationTests.GetMySqlConnectionString(dbName);

        async Task Execute(string cs, string sql)
        {
            using var conn = new MySqlConnection(cs);
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        MySqlConnection.ClearAllPools();
        await Execute(admin, $"DROP DATABASE IF EXISTS `{dbName}`; CREATE DATABASE `{dbName}`;");
        try
        {
            await Execute(connStr, @"
                CREATE TABLE `Parent` (`Id` BIGINT PRIMARY KEY, `Name` VARCHAR(50) NOT NULL);
                CREATE TABLE `Child` (`Id` BIGINT PRIMARY KEY, `ParentId` BIGINT NOT NULL, FOREIGN KEY (`ParentId`) REFERENCES `Parent`(`Id`));");

            var store = new MySqlSyncProvider(new MySqlSyncConfigurationBuilder(connStr).Table("Parent").Table("Child").Build());
            await store.ApplyProvisionAsync();

            await OrphansAreListedWithTheirError(store, async table =>
            {
                using var conn = new MySqlConnection(connStr);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM `{table}`";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            });
        }
        finally
        {
            MySqlConnection.ClearAllPools();
            await Execute(admin, $"DROP DATABASE IF EXISTS `{dbName}`;");
        }
    }

    [TestMethod]
    public void EveryProviderImplementsTheInterface()
    {
        typeof(IUnappliedItemsSource).IsAssignableFrom(typeof(SqliteSyncProvider)).ShouldBeTrue();
        typeof(IUnappliedItemsSource).IsAssignableFrom(typeof(SqlSyncProvider)).ShouldBeTrue();
        typeof(IUnappliedItemsSource).IsAssignableFrom(typeof(SqlServerCTProvider)).ShouldBeTrue();
        typeof(IUnappliedItemsSource).IsAssignableFrom(typeof(PostgreSQLSyncProvider)).ShouldBeTrue();
        typeof(IUnappliedItemsSource).IsAssignableFrom(typeof(MySqlSyncProvider)).ShouldBeTrue();
    }
}
