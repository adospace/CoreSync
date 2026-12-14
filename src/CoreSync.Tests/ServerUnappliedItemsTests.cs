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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CoreSync.Tests;

/// <summary>
/// Foreign key failures on the SQL Server, PostgreSQL and MySQL providers.
/// <para>
/// Those providers do not fail the change set on a foreign key violation: SQL Server's statements print
/// the error from a CATCH block, PostgreSQL rolls back to a savepoint, MySQL's INSERT IGNORE reports it
/// as a warning. The item is retried in later passes and, when it never applies, committed past with a
/// warning and listed in <see cref="IUnappliedItemsSource.UnappliedItems"/>.
/// </para>
/// <para>
/// The peer is a SQLite store with Parent 1 (Children 100, 101 and Config 10, whose foreign key does not
/// cascade) and Parent 2 (Child 200).
/// </para>
/// </summary>
[TestClass]
public class ServerUnappliedItemsTests
{
    private const string SqliteDdl = @"
        CREATE TABLE [Parent] ([Id] INTEGER PRIMARY KEY, [Name] TEXT NOT NULL);
        CREATE TABLE [Child] ([Id] INTEGER PRIMARY KEY, [ParentId] INTEGER NOT NULL REFERENCES [Parent]([Id]));
        CREATE TABLE [Config] ([Id] INTEGER PRIMARY KEY, [ParentId] INTEGER NOT NULL REFERENCES [Parent]([Id]));";

    private static readonly string[] Tables = { "Parent", "Child", "Config" };

    /// <summary>
    /// A provisioned store under test and the means to inspect it.
    /// </summary>
    private sealed class Store
    {
        public required ISyncProvider Provider { get; init; }
        public required Func<string, Task<long>> Count { get; init; }
        public required Func<string, Task> Execute { get; init; }
        public IUnappliedItemsSource Unapplied => (IUnappliedItemsSource)Provider;
    }

    #region Stores

    private static async Task InSqlServer(string dbName, Func<Store, Task> body)
    {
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
                CREATE TABLE [Child] ([Id] BIGINT PRIMARY KEY, [ParentId] BIGINT NOT NULL REFERENCES [Parent]([Id]));
                CREATE TABLE [Config] ([Id] BIGINT PRIMARY KEY, [ParentId] BIGINT NOT NULL REFERENCES [Parent]([Id]));");

            var builder = new SqlSyncConfigurationBuilder(connStr);
            foreach (var table in Tables) builder.Table(table);
            var provider = new SqlSyncProvider(builder.Build());
            await provider.ApplyProvisionAsync();

            await body(new Store
            {
                Provider = provider,
                Execute = sql => Execute(connStr, sql),
                Count = async table =>
                {
                    using var conn = new SqlConnection(connStr);
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT_BIG(*) FROM [{table}]";
                    return (long)(await cmd.ExecuteScalarAsync())!;
                }
            });
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Execute(master, drop);
        }
    }

    private static async Task InPostgreSQL(string dbName, Func<Store, Task> body)
    {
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
                CREATE TABLE ""Child"" (""Id"" BIGINT PRIMARY KEY, ""ParentId"" BIGINT NOT NULL REFERENCES ""Parent""(""Id""));
                CREATE TABLE ""Config"" (""Id"" BIGINT PRIMARY KEY, ""ParentId"" BIGINT NOT NULL REFERENCES ""Parent""(""Id""));");

            var builder = new PostgreSQLSyncConfigurationBuilder(connStr);
            foreach (var table in Tables) builder.Table(table);
            var provider = new PostgreSQLSyncProvider(builder.Build());
            await provider.ApplyProvisionAsync();

            await body(new Store
            {
                Provider = provider,
                Execute = sql => Execute(connStr, sql),
                Count = async table =>
                {
                    using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                    return (long)(await cmd.ExecuteScalarAsync())!;
                }
            });
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Execute(admin, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)");
        }
    }

    private static async Task InMySql(string dbName, Func<Store, Task> body)
    {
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
                CREATE TABLE `Child` (`Id` BIGINT PRIMARY KEY, `ParentId` BIGINT NOT NULL, FOREIGN KEY (`ParentId`) REFERENCES `Parent`(`Id`));
                CREATE TABLE `Config` (`Id` BIGINT PRIMARY KEY, `ParentId` BIGINT NOT NULL, FOREIGN KEY (`ParentId`) REFERENCES `Parent`(`Id`));");

            var builder = new MySqlSyncConfigurationBuilder(connStr);
            foreach (var table in Tables) builder.Table(table);
            var provider = new MySqlSyncProvider(builder.Build());
            await provider.ApplyProvisionAsync();

            await body(new Store
            {
                Provider = provider,
                Execute = sql => Execute(connStr, sql),
                Count = async table =>
                {
                    using var conn = new MySqlConnection(connStr);
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*) FROM `{table}`";
                    return Convert.ToInt64(await cmd.ExecuteScalarAsync());
                }
            });
        }
        finally
        {
            MySqlConnection.ClearAllPools();
            await Execute(admin, $"DROP DATABASE IF EXISTS `{dbName}`;");
        }
    }

    #endregion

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
    /// Runs <paramref name="body"/> with a provisioned SQLite peer and its connection string.
    /// </summary>
    private static async Task WithPeer(Func<SqliteSyncProvider, string, Task> body)
    {
        var peerFile = Path.Combine(Path.GetTempPath(), $"ServerUnapplied_peer_{Guid.NewGuid()}.sqlite");
        var peerConn = $"Data Source={peerFile}";
        try
        {
            await ExecuteSqlite(peerConn, SqliteDdl);
            var builder = new SqliteSyncConfigurationBuilder(peerConn);
            foreach (var table in Tables) builder.Table(table);
            var peer = new SqliteSyncProvider(builder.Build());
            await peer.ApplyProvisionAsync();

            await ExecuteSqlite(peerConn, @"
                INSERT INTO [Parent] VALUES (1, 'one'), (2, 'two');
                INSERT INTO [Child] VALUES (100, 1), (101, 1), (200, 2);
                INSERT INTO [Config] VALUES (10, 1);");

            await body(peer, peerConn);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(peerFile)) File.Delete(peerFile);
        }
    }

    private static long Id(SyncItem item) => Convert.ToInt64(item.Values["Id"].Value);

    #endregion

    #region Scenarios

    /// <summary>
    /// The peer uploads Children 100 and 101 without Parent 1: they are listed with a foreign key error and
    /// the rest of the change set commits. The full change set then applies and clears the list.
    /// </summary>
    private static Task OrphanedInserts(Store store) => WithPeer(async (peer, _) =>
    {
        store.Unapplied.UnappliedItems.ShouldBeEmpty();

        var all = await peer.GetChangesAsync(await store.Provider.GetStoreIdAsync());
        var withoutParentOne = all.Items
            .Where(_ => !(_.TableName == "Parent" && Id(_) == 1) && _.TableName != "Config")
            .ToList();

        var anchor = await store.Provider.ApplyChangesAsync(new SyncChangeSet(all.SourceAnchor, all.TargetAnchor, withoutParentOne));
        anchor.ShouldNotBeNull("the rest of the change set is still committed, as before");

        (await store.Count("Parent")).ShouldBe(1);
        (await store.Count("Child")).ShouldBe(1, "Child 200 has its parent; 100 and 101 do not");

        var unapplied = store.Unapplied.UnappliedItems;
        unapplied.Count.ShouldBe(2);
        unapplied.ShouldAllBe(_ => _.TableName == "Child");
        unapplied.Select(_ => Id(_.Item)).OrderBy(_ => _).ShouldBe(new long[] { 100, 101 });
        unapplied.ShouldAllBe(_ => _.AttemptedChangeType == ChangeType.Insert);
        unapplied.ShouldAllBe(_ => _.Error != null && _.Error.Message.IndexOf("foreign key", StringComparison.OrdinalIgnoreCase) >= 0);

        await store.Provider.ApplyChangesAsync(await peer.GetChangesAsync(await store.Provider.GetStoreIdAsync()), _ => ConflictResolution.ForceWrite);
        store.Unapplied.UnappliedItems.ShouldBeEmpty();
        (await store.Count("Child")).ShouldBe(3);
    });

    /// <summary>
    /// Syncs everything up, deletes Parent 1 and its rows on the peer, and returns the delete change set
    /// for the store, Parent first (the order a peer that walks tables parent-first sends).
    /// </summary>
    private static async Task<SyncChangeSet> ParentFirstDeletes(Store store, SqliteSyncProvider peer, string peerConn)
    {
        await new SyncAgent(peer, store.Provider).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);
        (await store.Count("Config")).ShouldBe(1);

        await ExecuteSqlite(peerConn, @"
            DELETE FROM [Child] WHERE [ParentId] = 1;
            DELETE FROM [Config];
            DELETE FROM [Parent] WHERE [Id] = 1;");

        var changeSet = await peer.GetChangesAsync(await store.Provider.GetStoreIdAsync());
        changeSet.Items.ShouldAllBe(_ => _.ChangeType == ChangeType.Delete);

        var order = new[] { "Parent", "Config", "Child" };
        return new SyncChangeSet(changeSet.SourceAnchor, changeSet.TargetAnchor,
            changeSet.Items.OrderBy(_ => Array.IndexOf(order, _.TableName)).ToList());
    }

    /// <summary>
    /// The parent delete fails on its children's foreign keys until they are deleted later in the same
    /// change set. With force-write resolution it used to be retried as a conflict, fail the same way and
    /// then be taken for an already deleted row: silently lost.
    /// </summary>
    private static Task ParentDeleteBeforeChildDeletes(Store store) => WithPeer(async (peer, peerConn) =>
    {
        var changeSet = await ParentFirstDeletes(store, peer, peerConn);

        await store.Provider.ApplyChangesAsync(changeSet, _ => ConflictResolution.ForceWrite);

        (await store.Count("Parent")).ShouldBe(1, "Parent 1 must be deleted once its rows are gone; Parent 2 stays");
        (await store.Count("Config")).ShouldBe(0);
        (await store.Count("Child")).ShouldBe(1);
        store.Unapplied.UnappliedItems.ShouldBeEmpty();
    });

    /// <summary>
    /// A row only the store has keeps Parent 1 referenced: its delete can never apply. It must be listed
    /// (with the error), not taken for an already deleted row.
    /// </summary>
    private static Task BlockedParentDelete(Store store, string localOnlyRowSql) => WithPeer(async (peer, peerConn) =>
    {
        var changeSet = await ParentFirstDeletes(store, peer, peerConn);

        await store.Execute(localOnlyRowSql);

        await store.Provider.ApplyChangesAsync(changeSet, _ => ConflictResolution.ForceWrite);

        (await store.Count("Parent")).ShouldBe(2, "the delete cannot succeed while the store's own row references Parent 1");
        (await store.Count("Child")).ShouldBe(2, "Child 200 and the store's own child");

        var unapplied = store.Unapplied.UnappliedItems;
        unapplied.Count.ShouldBe(1);
        unapplied[0].TableName.ShouldBe("Parent");
        unapplied[0].AttemptedChangeType.ShouldBe(ChangeType.Delete);
        unapplied[0].Error.ShouldNotBeNull();
    });

    #endregion

    [TestMethod]
    public Task SqlServer_OrphanedInserts_AreListedWithTheirError()
        => InSqlServer("CoreSync_ServerUnapplied_SqlServer_Orphans", OrphanedInserts);

    [TestMethod]
    public Task SqlServer_ParentDeleteBeforeChildDeletes_IsRetriedAndApplied()
        => InSqlServer("CoreSync_ServerUnapplied_SqlServer_Deletes", ParentDeleteBeforeChildDeletes);

    [TestMethod]
    public Task SqlServer_BlockedParentDelete_IsListedNotLost()
        => InSqlServer("CoreSync_ServerUnapplied_SqlServer_Blocked", store => BlockedParentDelete(store, "INSERT INTO [Child] VALUES (900, 1);"));

    [TestMethod]
    public Task PostgreSQL_OrphanedInserts_AreListedWithTheirError()
        => InPostgreSQL("coresync_server_unapplied_orphans", OrphanedInserts);

    [TestMethod]
    public Task PostgreSQL_ParentDeleteBeforeChildDeletes_IsRetriedAndApplied()
        => InPostgreSQL("coresync_server_unapplied_deletes", ParentDeleteBeforeChildDeletes);

    [TestMethod]
    public Task PostgreSQL_BlockedParentDelete_IsListedNotLost()
        => InPostgreSQL("coresync_server_unapplied_blocked", store => BlockedParentDelete(store, "INSERT INTO \"Child\" VALUES (900, 1);"));

    [TestMethod]
    public Task MySql_OrphanedInserts_AreListedWithTheirError()
        => InMySql("coresync_server_unapplied_orphans", OrphanedInserts);

    [TestMethod]
    public Task MySql_ParentDeleteBeforeChildDeletes_IsRetriedAndApplied()
        => InMySql("coresync_server_unapplied_deletes", ParentDeleteBeforeChildDeletes);

    [TestMethod]
    public Task MySql_BlockedParentDelete_IsListedNotLost()
        => InMySql("coresync_server_unapplied_blocked", store => BlockedParentDelete(store, "INSERT INTO `Child` VALUES (900, 1);"));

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
