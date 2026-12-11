using CoreSync.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CoreSync.Tests;

/// <summary>
/// <see cref="SqliteSyncProvider.UnappliedItems"/> lists the changes that an applied change set
/// committed without writing, so a client can tell that its store is missing rows the anchor has
/// already moved past (and reinitialize it from a snapshot).
/// <para>
/// The scenario is the one seen on devices: a filtered server sends a child row whose parent the
/// device never received and that is not in the change set either.
/// </para>
/// </summary>
[TestClass]
public class SqliteUnappliedItemsTests
{
    private static async Task Execute(string connectionString, string sql)
    {
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> Count(string connectionString, string table)
    {
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM [{table}]";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<SqliteSyncProvider> CreateProvider(string connectionString)
    {
        await Execute(connectionString, @"
            CREATE TABLE [Parent] ([Id] INTEGER PRIMARY KEY, [Name] TEXT NOT NULL);
            CREATE TABLE [Child] ([Id] INTEGER PRIMARY KEY, [ParentId] INTEGER NOT NULL REFERENCES [Parent]([Id]));");

        var config = new SqliteSyncConfigurationBuilder(connectionString)
            .Table("Parent")
            .Table("Child")
            .Build();

        var provider = new SqliteSyncProvider(config);
        await provider.ApplyProvisionAsync();
        return provider;
    }

    private static async Task RunInTempDbs(Func<string, string, Task> body)
    {
        var localDbFile = Path.Combine(Path.GetTempPath(), $"Unapplied_local_{Guid.NewGuid()}.sqlite");
        var remoteDbFile = Path.Combine(Path.GetTempPath(), $"Unapplied_remote_{Guid.NewGuid()}.sqlite");

        try
        {
            await body($"Data Source={localDbFile}", $"Data Source={remoteDbFile}");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(localDbFile)) File.Delete(localDbFile);
            if (File.Exists(remoteDbFile)) File.Delete(remoteDbFile);
        }
    }

    /// <summary>
    /// The remote change set for Parent 1 with Children 100 and 101, minus the parent: what a filtered
    /// server sends when the parent's own change is older than the device's anchor.
    /// </summary>
    private static async Task<SyncChangeSet> GetChangesWithoutParent(SqliteSyncProvider local, SqliteSyncProvider remote, string remoteConn)
    {
        await Execute(remoteConn, @"
            INSERT INTO [Parent] VALUES (1, 'parent');
            INSERT INTO [Child] VALUES (100, 1), (101, 1);");

        var changeSet = await remote.GetChangesAsync(await local.GetStoreIdAsync());
        return new SyncChangeSet(
            changeSet.SourceAnchor,
            changeSet.TargetAnchor,
            changeSet.Items.Where(_ => _.TableName != "Parent").ToList());
    }

    [TestMethod]
    public async Task IsEmptyBeforeAnyChangeSetIsApplied()
    {
        await RunInTempDbs(async (localConn, _) =>
        {
            var local = await CreateProvider(localConn);

            local.UnappliedItems.ShouldBeEmpty();
        });
    }

    [TestMethod]
    public async Task IsEmptyWhenEveryItemIsApplied()
    {
        await RunInTempDbs(async (localConn, remoteConn) =>
        {
            var remote = await CreateProvider(remoteConn);
            var local = await CreateProvider(localConn);

            await Execute(remoteConn, @"
                INSERT INTO [Parent] VALUES (1, 'parent');
                INSERT INTO [Child] VALUES (100, 1);");

            await new SyncAgent(local, remote).SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            (await Count(localConn, "Child")).ShouldBe(1);
            local.UnappliedItems.ShouldBeEmpty();
        });
    }

    [TestMethod]
    public async Task ListsChildrenWhoseParentIsMissing()
    {
        await RunInTempDbs(async (localConn, remoteConn) =>
        {
            var remote = await CreateProvider(remoteConn);
            var local = await CreateProvider(localConn);

            var changeSet = await GetChangesWithoutParent(local, remote, remoteConn);

            var anchor = await local.ApplyChangesAsync(changeSet, _ => ConflictResolution.ForceWrite);
            anchor.ShouldNotBeNull("the rest of the change set is still committed, as before");

            (await Count(localConn, "Child")).ShouldBe(0);

            local.UnappliedItems.Count.ShouldBe(2);
            local.UnappliedItems.ShouldAllBe(_ => _.TableName == "Child");
            local.UnappliedItems.Select(_ => Convert.ToInt64(_.Item.Values["Id"].Value)).OrderBy(_ => _).ShouldBe(new long[] { 100, 101 });
            local.UnappliedItems.ShouldAllBe(_ => _.AttemptedChangeType == ChangeType.Insert);
            local.UnappliedItems.ShouldAllBe(_ => _.Error is SqliteException);
        });
    }

    [TestMethod]
    public async Task IsResetByTheNextChangeSet()
    {
        await RunInTempDbs(async (localConn, remoteConn) =>
        {
            var remote = await CreateProvider(remoteConn);
            var local = await CreateProvider(localConn);

            var changeSet = await GetChangesWithoutParent(local, remote, remoteConn);
            await local.ApplyChangesAsync(changeSet, _ => ConflictResolution.ForceWrite);
            local.UnappliedItems.ShouldNotBeEmpty();

            // The full change set, parent included, now applies cleanly.
            var full = await remote.GetChangesAsync(await local.GetStoreIdAsync());
            await local.ApplyChangesAsync(
                new SyncChangeSet(full.SourceAnchor, full.TargetAnchor, full.Items.OrderBy(_ => _.TableName == "Parent" ? 0 : 1).ToList()),
                _ => ConflictResolution.ForceWrite);

            (await Count(localConn, "Child")).ShouldBe(2);
            local.UnappliedItems.ShouldBeEmpty();
        });
    }

    [TestMethod]
    public async Task IsReportedThroughSyncAgent()
    {
        await RunInTempDbs(async (localConn, remoteConn) =>
        {
            var remote = await CreateProvider(remoteConn);
            var local = await CreateProvider(localConn);

            // First sync brings Parent 1 down; then the parent is removed locally behind the sync's
            // back (a local-only cleanup), so the next child the remote sends has no parent.
            await Execute(remoteConn, "INSERT INTO [Parent] VALUES (1, 'parent');");
            var agent = new SyncAgent(local, remote);
            await agent.SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            // (Clearing the local change tracking keeps the delete from being uploaded.)
            await Execute(localConn, "DELETE FROM [Parent]; DELETE FROM [__CORE_SYNC_CT];");
            await Execute(remoteConn, "INSERT INTO [Child] VALUES (100, 1);");

            await agent.SynchronizeAsync(conflictResolutionOnLocalStore: ConflictResolution.ForceWrite);

            local.UnappliedItems.Count.ShouldBe(1);
            local.UnappliedItems[0].TableName.ShouldBe("Child");
        });
    }
}
