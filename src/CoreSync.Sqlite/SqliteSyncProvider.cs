using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace CoreSync.Sqlite
{
    public class SqliteSyncProvider : ISyncProvider, IUnappliedItemsSource
    {
        private bool _initialized = false;
        private Guid _storeId;
        private readonly ISyncLogger? _logger;

        public SqliteSyncProvider(SqliteSyncConfiguration configuration, ProviderMode providerMode = ProviderMode.Bidirectional, ISyncLogger? logger = null)
        {
            Configuration = configuration;
            ProviderMode = providerMode;
            _logger = logger;

            if (configuration.Tables.Any(_ => _.SyncDirection != SyncDirection.UploadAndDownload) &&
                providerMode == ProviderMode.Bidirectional)
            {
                throw new InvalidOperationException("One or more table with sync direction different from Bidirectional: please must specify the provider mode to Local or Remote");
            }
        }

        public SqliteSyncConfiguration Configuration { get; }
        public ProviderMode ProviderMode { get; }
        public string[]? SyncTableNames => Configuration.Tables.Select(_ => _.Name).ToArray();

        /// <summary>
        /// Gets the changes that the most recent <see cref="ApplyChangesAsync"/> call on this instance
        /// committed without being able to write, after retrying them in later passes.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Empty until a change set is applied, reset when the next one starts, and left empty when the
        /// call throws (the transaction is rolled back, so nothing was committed). Conflicts that the
        /// conflict resolution function chose to skip are not included: those are decisions, not failures.
        /// </para>
        /// <para>
        /// The anchor still moves past these items, so an incremental synchronization will not send them
        /// again. The usual cause is a downloaded row whose parent is neither in the store nor in the change
        /// set; reinitializing the store from a fresh snapshot is the way to recover it. Each item is also
        /// reported through <see cref="ISyncLogger.Error"/>, as before this property existed.
        /// </para>
        /// <para>
        /// The value belongs to the instance, not to a call: read it after awaiting
        /// <see cref="ApplyChangesAsync"/> (or <see cref="SyncAgent.SynchronizeAsync"/>) and do not apply
        /// change sets concurrently on the same instance if you rely on it.
        /// </para>
        /// </remarks>
        public IReadOnlyList<UnappliedSyncItem> UnappliedItems { get; private set; } = Array.Empty<UnappliedSyncItem>();

        public async Task<SyncAnchor> ApplyChangesAsync([NotNull] SyncChangeSet changeSet, [CanBeNull] Func<SyncItem, ConflictResolution>? onConflictFunc = null, CancellationToken cancellationToken = default)
        {
            Validate.NotNull(changeSet, nameof(changeSet));
            Validate.NotNullAnchor(changeSet.SourceAnchor, nameof(changeSet), nameof(changeSet.SourceAnchor));
            Validate.NotNull(changeSet.TargetAnchor, nameof(changeSet), nameof(changeSet.TargetAnchor));

            UnappliedItems = Array.Empty<UnappliedSyncItem>();

            await InitializeStoreAsync(cancellationToken);

            var now = DateTime.Now;

            _logger?.Info($"[{_storeId}] Begin ApplyChanges(source={changeSet.SourceAnchor}, target={changeSet.TargetAnchor}, {changeSet.Items.Count} items)");

            using var c = new SqliteConnection(Configuration.ConnectionString); // +";Foreign Keys=False"))
            await c.OpenAsync(cancellationToken);

            using var cmd = new SqliteCommand();
            using var tr = c.BeginTransaction();
            cmd.Connection = c;
            cmd.Transaction = tr;

            // Reusable prepared commands, cached by (change type + table + column shape). The
            // per-item write loop then only binds parameter values instead of rebuilding the SQL
            // text and re-allocating parameters for each of (potentially) 100K+ items; SQLite keeps
            // the compiled statement as long as the command text is unchanged.
            var preparedCommands = new Dictionary<string, PreparedItemCommand>();
            var existsCommands = new Dictionary<string, SqliteCommand>();

            try
            {
                cmd.CommandText = "SELECT MAX(ID) FROM  __CORE_SYNC_CT";
                var version = await cmd.ExecuteLongScalarAsync(cancellationToken);

                cmd.CommandText = "SELECT MIN(ID) FROM  __CORE_SYNC_CT";
                var minVersion = await cmd.ExecuteLongScalarAsync(cancellationToken);

                var remainingItems = changeSet.Items.ToList();

                PreparedItemCommand GetItemCommand(SqliteSyncTable itemTable, ChangeType changeType, List<KeyValuePair<string, SyncItemValue>> validColumns)
                {
                    var columns = new string[validColumns.Count];
                    for (int i = 0; i < validColumns.Count; i++)
                    {
                        columns[i] = validColumns[i].Key;
                    }

                    var cacheKey = $"{(int)changeType}|{itemTable.Name}|{string.Join(",", columns)}";
                    if (preparedCommands.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }

                    var command = new SqliteCommand { Connection = c, Transaction = tr };
                    var valueParameters = new SqliteParameter[columns.Length];

                    void AddValueParameters()
                    {
                        for (int i = 0; i < columns.Length; i++)
                        {
                            var valueParameter = new SqliteParameter($"@p{i}", DBNull.Value);
                            command.Parameters.Add(valueParameter);
                            valueParameters[i] = valueParameter;
                        }
                    }

                    SqliteParameter? primaryKeyParameter = null;
                    SqliteParameter? lastSyncVersionParameter = null;
                    SqliteParameter? forceWriteParameter = null;

                    switch (changeType)
                    {
                        case ChangeType.Insert:
                            command.CommandText = itemTable.BuildInsertCommandText(columns);
                            AddValueParameters();
                            break;

                        case ChangeType.Update:
                            command.CommandText = itemTable.BuildUpdateCommandText(columns);
                            primaryKeyParameter = new SqliteParameter("@PrimaryColumnParameter", DBNull.Value);
                            command.Parameters.Add(primaryKeyParameter);
                            AddValueParameters();
                            lastSyncVersionParameter = new SqliteParameter("@last_sync_version", DBNull.Value);
                            command.Parameters.Add(lastSyncVersionParameter);
                            forceWriteParameter = new SqliteParameter("@sync_force_write", DBNull.Value);
                            command.Parameters.Add(forceWriteParameter);
                            break;

                        case ChangeType.Delete:
                            command.CommandText = itemTable.BuildDeleteCommandText();
                            valueParameters = Array.Empty<SqliteParameter>();
                            primaryKeyParameter = new SqliteParameter("@PrimaryColumnParameter", DBNull.Value);
                            command.Parameters.Add(primaryKeyParameter);
                            lastSyncVersionParameter = new SqliteParameter("@last_sync_version", DBNull.Value);
                            command.Parameters.Add(lastSyncVersionParameter);
                            forceWriteParameter = new SqliteParameter("@sync_force_write", DBNull.Value);
                            command.Parameters.Add(forceWriteParameter);
                            break;
                    }

                    var preparedCommand = new PreparedItemCommand(command, valueParameters, primaryKeyParameter, lastSyncVersionParameter, forceWriteParameter);
                    preparedCommands[cacheKey] = preparedCommand;
                    return preparedCommand;
                }

                SqliteCommand GetExistsCommand(SqliteSyncTable itemTable)
                {
                    if (!existsCommands.TryGetValue(itemTable.Name, out var existsCommand))
                    {
                        existsCommand = new SqliteCommand { Connection = c, Transaction = tr };
                        existsCommand.CommandText = itemTable.SelectExistingQuery;
                        existsCommand.Parameters.Add(new SqliteParameter("@PrimaryColumnParameter", DBNull.Value));
                        existsCommands[itemTable.Name] = existsCommand;
                    }

                    return existsCommand;
                }
                // Last write error per item, kept across passes so that an item that is eventually
                // applied is not reported, and one that never is gets reported once with its cause.
                // (SyncItem does not override Equals, so items are keyed by reference.)
                var lastWriteErrors = new Dictionary<SyncItem, (ChangeType ChangeType, Exception Error, string CommandText)>();

                // Operation last attempted for an item that was not handled without throwing (an insert
                // that affected no row and found no existing row, for example), for UnappliedItems.
                var lastUnhandledChangeTypes = new Dictionary<SyncItem, ChangeType>();
                var unappliedItems = new List<UnappliedSyncItem>();

                int pass = 0;
                while (remainingItems.Count > 0)
                {
                    pass++;
                    var failedItems = new List<SyncItem>();
                    int appliedInPass = 0;

                    foreach (var item in remainingItems)
                    {
                        var table = (SqliteSyncTable)Configuration.Tables.FirstOrDefault(_ => _.Name == item.TableName);
                        if (table == null)
                        {
                            continue;
                        }

                        bool syncForceWrite = false;
                        var itemChangeType = item.ChangeType;
                        bool itemHandled = false;

                    retryWrite:
                        var validColumns = table.GetValuesForValidColumns(item.Values);
                        var prepared = GetItemCommand(table, itemChangeType, validColumns);
                        var itemCommand = prepared.Command;

                        // ValueParameters is empty for deletes (which bind only the primary key);
                        // for inserts/updates it is parallel to validColumns.
                        for (int i = 0; i < prepared.ValueParameters.Length; i++)
                        {
                            prepared.ValueParameters[i].Value = validColumns[i].Value.Value ?? DBNull.Value;
                        }

                        if (prepared.PrimaryKeyParameter != null)
                        {
                            prepared.PrimaryKeyParameter.Value = item.Values[table.PrimaryColumnName].Value ?? DBNull.Value;
                        }

                        if (prepared.LastSyncVersionParameter != null)
                        {
                            prepared.LastSyncVersionParameter.Value = changeSet.TargetAnchor.Version;
                        }

                        if (prepared.ForceWriteParameter != null)
                        {
                            prepared.ForceWriteParameter.Value = syncForceWrite;
                        }

                        int affectedRows = 0;
                        Exception? writeError = null;

                        try
                        {
                            affectedRows = await itemCommand.ExecuteNonQueryAsync(cancellationToken);

                            if (affectedRows > 0)
                            {
                                _logger?.Trace($"[{_storeId}] Successfully applied {item}");
                            }
                            else
                            {
                                _logger?.Trace($"[{_storeId}] No row affected on insert for {item} (maybe it's a conflict? or a different table schema between client and server):{Environment.NewLine}Generated SQL:{Environment.NewLine}{itemCommand.CommandText}");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            writeError = ex;
                        }

                        if (writeError != null)
                        {
                            // The statement itself failed (typically a foreign key constraint, e.g. a
                            // parent delete that arrives before the delete of a child row that does not
                            // cascade). This is not a conflict: retrying it with force-write fails the
                            // same way, and the delete branch below would then mistake it for an already
                            // deleted row and drop it. Queue it for the next pass instead, where the rows
                            // blocking it may have been applied; it is reported only if it never succeeds.
                            _logger?.Warning($"[{_storeId}] Unable to {itemChangeType} item {item} in table {table} (pass {pass}), will retry: {writeError.Message}");
                            lastWriteErrors[item] = (itemChangeType, writeError, itemCommand.CommandText);
                            failedItems.Add(item);
                            continue;
                        }

                        if (affectedRows == 0)
                        {
                            if (itemChangeType == ChangeType.Insert)
                            {
                                //If we can't apply an insert means that we already
                                //applied the insert or another record with same values (see primary key)
                                //is already present in table.
                                //In any case we can't proceed
                                var existsCommand = GetExistsCommand(table);
                                existsCommand.Parameters[0].Value = item.Values[table.PrimaryColumnName].Value ?? DBNull.Value;
                                if (1 == (long)await existsCommand.ExecuteScalarAsync(cancellationToken) && !syncForceWrite)
                                {
                                    itemChangeType = ChangeType.Update;
                                    goto retryWrite;
                                }
                                else
                                {
                                    _logger?.Warning($"Unable to {item}: much probably there is a foreign key constraint issue logged before (pass {pass})");
                                }
                            }
                            else if (itemChangeType == ChangeType.Update ||
                                itemChangeType == ChangeType.Delete)
                            {
                                if (syncForceWrite)
                                {
                                    if (itemChangeType == ChangeType.Delete)
                                    {
                                        //item is already deleted in data store
                                        //so this means that we're going to delete a already deleted record
                                        //i.e. nothing to do
                                        _logger?.Trace($"[{_storeId}] Insert on delete conflict occurred for {item}");
                                        itemHandled = true;
                                    }
                                    else
                                    {
                                        //if user wants to update forcely a deleted record means that
                                        //he asctually wants to insert it again in store
                                        _logger?.Trace($"[{_storeId}] Insert on delete conflict occurred for {item}");
                                        itemChangeType = ChangeType.Insert;
                                        goto retryWrite;
                                    }
                                }
                                else
                                {
                                    //conflict detected
                                    var res = onConflictFunc?.Invoke(item);
                                    if (res.HasValue && res.Value == ConflictResolution.ForceWrite)
                                    {
                                        _logger?.Trace($"[{_storeId}] Force write on conflict occurred for {item}");

                                        syncForceWrite = true;
                                        goto retryWrite;
                                    }
                                    else
                                    {
                                        _logger?.Warning($"[{_storeId}] Skip conflict for {item}");
                                        itemHandled = true;
                                    }
                                }
                            }
                        }

                        if (affectedRows > 0)
                        {
                            itemHandled = true;
                            appliedInPass++;
                            lastWriteErrors.Remove(item);
                        }

                        if (!itemHandled)
                        {
                            lastUnhandledChangeTypes[item] = itemChangeType;
                            failedItems.Add(item);
                        }
                    }

                    if (failedItems.Count == 0 || appliedInPass == 0)
                    {
                        if (failedItems.Count > 0)
                        {
                            _logger?.Warning($"[{_storeId}] {failedItems.Count} item(s) could not be applied after {pass} pass(es) (possible unresolvable foreign key constraint)");

                            foreach (var failedItem in failedItems)
                            {
                                if (lastWriteErrors.TryGetValue(failedItem, out var failure))
                                {
                                    _logger?.Error($"Unable to {failure.ChangeType} item {failedItem} to store for table {failedItem.TableName}.{Environment.NewLine}{failure.Error}{Environment.NewLine}Generated SQL:{Environment.NewLine}{failure.CommandText}");
                                    unappliedItems.Add(new UnappliedSyncItem(failedItem, failure.ChangeType, failure.Error));
                                }
                                else
                                {
                                    unappliedItems.Add(new UnappliedSyncItem(
                                        failedItem,
                                        lastUnhandledChangeTypes.TryGetValue(failedItem, out var attempted) ? attempted : failedItem.ChangeType,
                                        null));
                                }
                            }
                        }
                        break;
                    }

                    _logger?.Info($"[{_storeId}] Pass {pass}: applied {appliedInPass} item(s), retrying {failedItems.Count} remaining item(s)");
                    remainingItems = failedItems;
                }

                // Stamp every change-tracking row produced while applying this change set as
                // originating from the source store, so those changes are not echoed back on the
                // next GetChanges (IncrementalAddOrUpdatesQuery filters on SRC != @sourceId).
                // The AFTER INSERT/UPDATE/DELETE triggers create these rows with SRC = NULL and
                // IDs strictly greater than the version captured before applying, so a single bulk
                // UPDATE here replaces the former per-item SELECT MAX(ID) + UPDATE (which executed
                // two extra statements for every applied item).
                cmd.CommandText = "UPDATE [__CORE_SYNC_CT] SET [SRC] = @sourceId WHERE [ID] > @version AND [SRC] IS NULL";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@sourceId", changeSet.SourceAnchor.StoreId.ToString());
                cmd.Parameters.AddWithValue("@version", version);
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = $"UPDATE [__CORE_SYNC_REMOTE_ANCHOR] SET [REMOTE_VERSION] = @version WHERE [ID] = @id";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", changeSet.SourceAnchor.StoreId.ToString());
                cmd.Parameters.AddWithValue("@version", changeSet.SourceAnchor.Version);

                if (0 == await cmd.ExecuteNonQueryAsync(cancellationToken))
                {
                    cmd.CommandText = "INSERT INTO [__CORE_SYNC_REMOTE_ANCHOR] ([ID], [REMOTE_VERSION]) VALUES (@id, @version)";

                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                tr.Commit();

                UnappliedItems = unappliedItems;

                var resAnchor = new SyncAnchor(_storeId, version);

                _logger?.Info($"[{_storeId}] Completed ApplyChanges(resAnchor={resAnchor}) in {(DateTime.Now - now).TotalMilliseconds}ms");

                return resAnchor;
            }
            catch (Exception ex)
            {
                _logger?.Error($"[{_storeId}] Unable to complete the apply changes:{Environment.NewLine}{ex}");
                tr.Rollback();
                throw;
            }
            finally
            {
                foreach (var preparedCommand in preparedCommands.Values)
                {
                    preparedCommand.Command.Dispose();
                }

                foreach (var existsCommand in existsCommands.Values)
                {
                    existsCommand.Dispose();
                }
            }
        }

        /// <summary>
        /// A reusable command for applying a single change type against a table with a fixed column
        /// shape. The command text is built once; each item only rebinds the parameter values.
        /// </summary>
        private sealed class PreparedItemCommand
        {
            public PreparedItemCommand(
                SqliteCommand command,
                SqliteParameter[] valueParameters,
                SqliteParameter? primaryKeyParameter,
                SqliteParameter? lastSyncVersionParameter,
                SqliteParameter? forceWriteParameter)
            {
                Command = command;
                ValueParameters = valueParameters;
                PrimaryKeyParameter = primaryKeyParameter;
                LastSyncVersionParameter = lastSyncVersionParameter;
                ForceWriteParameter = forceWriteParameter;
            }

            public SqliteCommand Command { get; }

            public SqliteParameter[] ValueParameters { get; }

            public SqliteParameter? PrimaryKeyParameter { get; }

            public SqliteParameter? LastSyncVersionParameter { get; }

            public SqliteParameter? ForceWriteParameter { get; }
        }

        public async Task SaveVersionForStoreAsync(Guid otherStoreId, long version, CancellationToken cancellationToken = default)
        {
            using var c = new SqliteConnection(Configuration.ConnectionString);
            await c.OpenAsync(cancellationToken);

            using var cmd = new SqliteCommand();
            using var tr = c.BeginTransaction();
            cmd.Connection = c;
            cmd.Transaction = tr;

            try
            {
                cmd.CommandText = $"UPDATE [__CORE_SYNC_REMOTE_ANCHOR] SET [LOCAL_VERSION] = @version WHERE [ID] = @id";
                cmd.Parameters.AddWithValue("@id", otherStoreId.ToString());
                cmd.Parameters.AddWithValue("@version", version);

                if (0 == await cmd.ExecuteNonQueryAsync(cancellationToken))
                {
                    cmd.CommandText = "INSERT INTO [__CORE_SYNC_REMOTE_ANCHOR] ([ID], [LOCAL_VERSION]) VALUES (@id, @version)";

                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                tr.Commit();

                _logger?.Trace($"[{_storeId}] Save version {version} for store {otherStoreId}");
            }
            catch (Exception)
            {
                tr.Rollback();
                throw;
            }
        }

        public async Task<SyncChangeSet> GetChangesAsync(Guid otherStoreId, SyncFilterParameter[]? syncFilterParameters = null, SyncDirection syncDirection = SyncDirection.UploadAndDownload, string[]? tables = null, CancellationToken cancellationToken = default)
        {
            syncFilterParameters ??= [];

            var tablesToSync = Configuration.ResolveTableFilter(tables);

            var fromAnchor = (await GetLastLocalAnchorForStoreAsync(otherStoreId, cancellationToken));

            //if fromVersion is 0 means that client needs actually to initialize its local datastore

            //await InitializeStoreAsync();

            var now = DateTime.Now;

            _logger?.Info($"[{_storeId}] Begin GetChanges(from={otherStoreId}, syncDirection={syncDirection}, fromVersion={fromAnchor})");

            using var c = new SqliteConnection(Configuration.ConnectionString);
            await c.OpenAsync(cancellationToken);

            using var cmd = new SqliteCommand();
            var items = new List<SqliteSyncItem>();

            using var tr = c.BeginTransaction();
            cmd.Connection = c;
            cmd.Transaction = tr;

            try
            {
                cmd.CommandText = "SELECT MAX(ID) FROM  __CORE_SYNC_CT";
                cmd.Parameters.Clear();
                var version = await cmd.ExecuteLongScalarAsync(cancellationToken);

                cmd.CommandText = "SELECT MIN(ID) FROM  __CORE_SYNC_CT";
                cmd.Parameters.Clear();
                var minVersion = await cmd.ExecuteLongScalarAsync(cancellationToken);

                // MIN(ID) is the oldest change still journalled, so the oldest anchor that can still be
                // served is the one immediately before it.
                if (!fromAnchor.IsNull() && fromAnchor.Version < minVersion - 1)
                {
                    // Traced before throwing: this runs ahead of the per-table loop below, so without
                    // it a session that fails here leaves no account of why it stopped.
                    var anchorTooOld = new SyncAnchorTooOldException(fromAnchor.Version, minVersion - 1);
                    _logger?.Error($"[{_storeId}] {anchorTooOld.Message}");
                    throw anchorTooOld;
                }

                foreach (var table in tablesToSync.Cast<SqliteSyncTable>().Where(_ => _.Columns.Any()))
                {
                    if (table.SyncDirection != SyncDirection.UploadAndDownload &&
                        table.SyncDirection != syncDirection)
                        continue;

                    //var snapshotItems = new HashSet<object>();

                    if (fromAnchor.IsNull() && !table.SkipInitialSnapshot)
                    {
                        if (string.IsNullOrWhiteSpace(table.InitialSnapshotQuery))
                        {
                            throw new InvalidOperationException($"InitialSnapshotQuery not specified for table");
                        }

                        cmd.CommandText = table.InitialSnapshotQuery;
                        cmd.Parameters.Clear();
                        foreach (var syncFilterParameter in syncFilterParameters)
                        {
                            cmd.Parameters.AddWithValue(syncFilterParameter.Name, syncFilterParameter.Value);
                        }

                        using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                        while (await r.ReadAsync(cancellationToken))
                        {
                            var values = Enumerable.Range(0, r.FieldCount)
                                .ToDictionary(_ => r.GetName(_), _ => GetValueFromRecord(table, r.GetName(_), _, r, _logger));
                            items.Add(new SqliteSyncItem(table, ChangeType.Insert, values));
                            //snapshotItems.Add(values[table.PrimaryColumnName]);
                            _logger?.Trace($"[{_storeId}] Initial snapshot {items.Last()}");
                        }
                    }

                    if (!fromAnchor.IsNull())
                    {
                        cmd.CommandText = table.IncrementalAddOrUpdatesQuery;
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@version", fromAnchor.Version);
                        cmd.Parameters.AddWithValue("@sourceId", otherStoreId.ToString());
                        foreach (var syncFilterParameter in syncFilterParameters)
                        {
                            cmd.Parameters.AddWithValue(syncFilterParameter.Name, syncFilterParameter.Value);
                        }

                        using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
                        {
                            while (await r.ReadAsync(cancellationToken))
                            {
                                var values = Enumerable.Range(0, r.FieldCount).ToDictionary(_ => r.GetName(_), _ => GetValueFromRecord(table, r.GetName(_), _, r, _logger));
                                //if (snapshotItems.Contains(values[table.PrimaryColumnName]))
                                //    continue;

                                items.Add(new SqliteSyncItem(table, DetectChangeType(values),
                                    values.Where(_ => _.Key != "__OP").ToDictionary(_ => _.Key, _ => _.Value == DBNull.Value ? null : _.Value)));
                                _logger?.Trace($"[{_storeId}] Incremental add or update {items.Last()}");
                            }
                        }

                        cmd.CommandText = table.IncrementalDeletesQuery;
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@version", fromAnchor.Version);
                        cmd.Parameters.AddWithValue("@sourceId", otherStoreId.ToString());
                        using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
                        {
                            while (await r.ReadAsync(cancellationToken))
                            {
                                var values = Enumerable.Range(0, r.FieldCount).ToDictionary(_ => r.GetName(_), _ => GetValueFromRecord(table, r.GetName(_), _, r, _logger));
                                items.Add(new SqliteSyncItem(table, ChangeType.Delete, values));
                                _logger?.Trace($"[{_storeId}] Incremental delete {items.Last()}");
                            }
                        }
                    }
                }

                tr.Commit();

                var resChangeSet = new SyncChangeSet(new SyncAnchor(_storeId, version), await GetLastRemoteAnchorForStoreAsync(otherStoreId, cancellationToken), items);

                _logger?.Info($"[{_storeId}] Completed GetChanges(to={version}, {items.Count} items) in {(DateTime.Now - now).TotalMilliseconds}ms");

                return resChangeSet;

            }
            catch (Exception)
            {
                tr.Rollback();
                throw;
            }

        }

        private async Task<SyncAnchor> GetLastLocalAnchorForStoreAsync(Guid otherStoreId, CancellationToken cancellationToken = default)
        {
            await InitializeStoreAsync(cancellationToken);

            using var c = new SqliteConnection(Configuration.ConnectionString);
            await c.OpenAsync(cancellationToken);

            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT [LOCAL_VERSION] FROM [__CORE_SYNC_REMOTE_ANCHOR] WHERE [ID] = @storeId";
            cmd.Parameters.AddWithValue("@storeId", otherStoreId.ToString());

            var version = await cmd.ExecuteScalarAsync(cancellationToken);

            if (version == null || version == DBNull.Value)
                return SyncAnchor.Null;

            return new SyncAnchor(_storeId, (long)version);
        }

        private async Task<SyncAnchor> GetLastRemoteAnchorForStoreAsync(Guid otherStoreId, CancellationToken cancellationToken = default)
        {
            //await InitializeAsync();

            using var c = new SqliteConnection(Configuration.ConnectionString);
            await c.OpenAsync(cancellationToken);

            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT [REMOTE_VERSION] FROM [__CORE_SYNC_REMOTE_ANCHOR] WHERE [ID] = @storeId";
            cmd.Parameters.AddWithValue("@storeId", otherStoreId.ToString());

            var version = await cmd.ExecuteScalarAsync(cancellationToken);

            if (version == null || version == DBNull.Value)
                return SyncAnchor.Null;

            return new SyncAnchor(otherStoreId, (long)version);
        }

        public async Task<Guid> GetStoreIdAsync(CancellationToken cancellationToken = default)
        {
            await InitializeStoreAsync(cancellationToken);

            return _storeId;
        }

        private static ChangeType DetectChangeType(Dictionary<string, object?> values)
        {
            if (values.TryGetValue("__OP", out var syncChangeOperation))
            {
                switch (syncChangeOperation?.ToString())
                {
                    case "I":
                        return ChangeType.Insert;

                    case "U":
                        return ChangeType.Update;

                    case "D":
                        return ChangeType.Delete;

                    default:
                        throw new NotSupportedException();
                }
            }

            return ChangeType.Insert;
        }

        private static object? GetValueFromRecord(SqliteSyncTable table, string columnName, int columnOrdinal, SqliteDataReader r, ISyncLogger? logger)
        {
            if (r.IsDBNull(columnOrdinal))
                return null;

            if (table.RecordType == null)
                return r.GetValue(columnOrdinal);

            var property = table.RecordType.GetProperty(columnName);
            if (property != null)
                return GetValueFromRecord(r, columnOrdinal, property.PropertyType, logger);

            property = table.RecordType.GetProperties().FirstOrDefault(_ =>
            {
                var columnAttribute = _.GetCustomAttribute<ColumnAttribute>(false);
                if (columnAttribute != null)
                {
                    return columnAttribute.Name == columnName;
                }

                return false;
            });

            if (property != null)
                return GetValueFromRecord(r, columnOrdinal, property.PropertyType, logger);

            //fallback to getvalue
            return r.GetValue(columnOrdinal);
        }

        private static object GetValueFromRecord(SqliteDataReader r, int columnOrdinal, Type propertyType, ISyncLogger? logger)
        {
            //a nullable property is read exactly like its underlying type: the caller has already
            //excluded DBNull. Without this, every nullable column fell through to GetValue() and was
            //read back as whatever SQLite stored it as (an INTEGER for a byte?, a string for a
            //TimeSpan?/DateTime?), which does not round-trip to the same SyncItemValueType the
            //server sends down for the very same column.
            propertyType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

            try
            {
                return GetTypedValueFromRecord(r, columnOrdinal, propertyType);
            }
            catch (Exception ex) when (
                ex is FormatException ||
                ex is InvalidCastException ||
                ex is OverflowException ||
                ex is ArgumentException)
            {
                //SQLite has no column types, only affinities, so a store written by something other
                //than this library (or by an older version of the application) can hold a value the
                //typed getter refuses to parse - a date in a legacy format, a decimal written as a
                //REAL, and so on. Returning the raw stored value keeps such a store synchronizable,
                //which is what this method did for every nullable column before typed reads were
                //extended to them.
                logger?.Warning($"Unable to read column {r.GetName(columnOrdinal)} as {propertyType}, falling back to the raw stored value: {ex.Message}");
                return r.GetValue(columnOrdinal);
            }
        }

        private static object GetTypedValueFromRecord(SqliteDataReader r, int columnOrdinal, Type propertyType)
        {
            if (propertyType == typeof(string))
                return r.GetString(columnOrdinal);
            if (propertyType == typeof(DateTime))
                return r.GetDateTime(columnOrdinal);
            if (propertyType == typeof(TimeSpan))
                return r.GetTimeSpan(columnOrdinal);
            if (propertyType == typeof(int))
                return r.GetInt32(columnOrdinal);
            if (propertyType == typeof(bool))
                return r.GetBoolean(columnOrdinal);
            if (propertyType == typeof(byte))
                return r.GetByte(columnOrdinal);
            if (propertyType == typeof(char))
                return r.GetChar(columnOrdinal);
            if (propertyType == typeof(short))
                return r.GetInt16(columnOrdinal);
            if (propertyType == typeof(long))
                return r.GetInt64(columnOrdinal);
            if (propertyType == typeof(decimal))
                return r.GetDecimal(columnOrdinal);
            if (propertyType == typeof(double))
                return r.GetDouble(columnOrdinal);
            if (propertyType == typeof(float))
                return r.GetFloat(columnOrdinal);

            //fallback to getvalue
            return r.GetValue(columnOrdinal);
        }

        private static string TypeToPrintFormat(string type)
        {
            if (type == "INTEGER")
                return "%d";
            if (type == "TEXT")
                return "%s";

            return "%s";
        }

        private async Task InitializeStoreAsync(CancellationToken cancellationToken = default)
        {
            if (_initialized)
                return;

            using (var connection = new SqliteConnection(Configuration.ConnectionString))
            {
                await connection.OpenAsync(cancellationToken);

                using var cmd = connection.CreateCommand();
                cmd.CommandText = $@"CREATE TABLE IF NOT EXISTS __CORE_SYNC_CT 
(ID INTEGER PRIMARY KEY, TBL TEXT NOT NULL COLLATE NOCASE, OP CHAR NOT NULL, PK_{SqlitePrimaryColumnType.Int} INTEGER NULL, PK_{SqlitePrimaryColumnType.Text} TEXT NULL COLLATE NOCASE, PK_{SqlitePrimaryColumnType.Blob} BLOB NULL, SRC TEXT NULL COLLATE NOCASE)";
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = $"CREATE INDEX IF NOT EXISTS __CORE_SYNC_CT_PK_{SqlitePrimaryColumnType.Int}_INDEX ON __CORE_SYNC_CT(PK_{SqlitePrimaryColumnType.Int})";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                cmd.CommandText = $"CREATE INDEX IF NOT EXISTS __CORE_SYNC_CT_PK_{SqlitePrimaryColumnType.Text}_INDEX ON __CORE_SYNC_CT(PK_{SqlitePrimaryColumnType.Text})";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                cmd.CommandText = $"CREATE INDEX IF NOT EXISTS __CORE_SYNC_CT_PK_{SqlitePrimaryColumnType.Blob}_INDEX ON __CORE_SYNC_CT(PK_{SqlitePrimaryColumnType.Blob})";
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = $"CREATE TABLE IF NOT EXISTS __CORE_SYNC_REMOTE_ANCHOR (ID TEXT NOT NULL PRIMARY KEY, LOCAL_VERSION LONG NULL, REMOTE_VERSION LONG NULL)";
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = $"CREATE TABLE IF NOT EXISTS __CORE_SYNC_LOCAL_ID (ID TEXT NOT NULL PRIMARY KEY)";
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = $"SELECT ID FROM __CORE_SYNC_LOCAL_ID LIMIT 1";
                var localId = await cmd.ExecuteScalarAsync(cancellationToken);
                if (localId == null)
                {
                    localId = Guid.NewGuid().ToString();
                    cmd.CommandText = $"INSERT INTO __CORE_SYNC_LOCAL_ID (ID) VALUES (@localId)";
                    cmd.Parameters.Add(new SqliteParameter("@localId", localId));
                    if (1 != await cmd.ExecuteNonQueryAsync(cancellationToken))
                    {
                        throw new InvalidOperationException();
                    }
                    cmd.Parameters.Clear();
                }

                _storeId = Guid.Parse((string)localId);

                foreach (SqliteSyncTable table in Configuration.Tables)
                {
                    cmd.CommandText = $"PRAGMA table_info('{table.Name}')";
                    using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                    {
                        /*
                        cid         name        type        notnull     dflt_value  pk
                        ----------  ----------  ----------  ----------  ----------  ----------
                        */
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var colName = reader.GetString(1);
                            var colType = reader.GetString(2);
                            var pk = reader.GetBoolean(5);

                            if (string.CompareOrdinal(colName, "__OP") == 0)
                            {
                                throw new NotSupportedException($"Unable to synchronize table '{table.Name}': one column has a reserved name '__OP'");
                            }

                            table.Columns.Add(colName, new SqliteColumn(colName, colType, pk));
                        }
                    }

                    if (table.Columns.Count == 0)
                    {
                        throw new InvalidOperationException($"Unable to configure table '{table}': does it exist with at least one column?");
                    }

                    if (table.Columns.Count(_ => _.Value.IsPrimaryKey) == 0)
                    {
                        throw new NotSupportedException($"Unable to configure table '{table}': no primary key defined");
                    }

                    if (table.Columns.Count(_ => _.Value.IsPrimaryKey) > 1)
                    {
                        throw new NotSupportedException($"Unable to configure table '{table}': it has more than one column as primary key");
                    }
                }
            }

            _initialized = true;
        }

        public async Task ApplyProvisionAsync(CancellationToken cancellationToken = default)
        {
            //if (_initialized)
            //    return;

            await InitializeStoreAsync(cancellationToken);

            using var connection = new SqliteConnection(Configuration.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            using var cmd = connection.CreateCommand();
            foreach (var table in Configuration.Tables.Cast<SqliteSyncTable>().Where(_ => _.Columns.Any()))
            {
                //var primaryKeyColumns = table.Columns.Where(_ => _.IsPrimaryKey).ToArray();
                //var tableColumns = table.Columns.Where(_ => !_.IsPrimaryKey).ToArray();

                if (table.SyncDirection == SyncDirection.UploadAndDownload ||
                    (table.SyncDirection == SyncDirection.UploadOnly && ProviderMode == ProviderMode.Local) ||
                    (table.SyncDirection == SyncDirection.DownloadOnly && ProviderMode == ProviderMode.Remote))
                {
                    await SetupTableForFullChangeDetection(table, cmd, cancellationToken);
                }
                else
                {
                    await SetupTableForUpdatesOrDeletesOnly(table, cmd, cancellationToken);
                }
            }

            //_initialized = true;
        }

        private async Task SetupTableForFullChangeDetection(SqliteSyncTable table, SqliteCommand cmd, CancellationToken cancellationToken = default)
        {
            var commandTextBase = new Func<string, string>((op) => $@"CREATE TRIGGER IF NOT EXISTS [__{table.Name}_ct-{op}__]
    AFTER {op} ON [{table.Name}]
    FOR EACH ROW
    BEGIN
    INSERT INTO [__CORE_SYNC_CT] (TBL, OP, PK_{table.PrimaryColumnType}) VALUES ('{table.Name}', '{op[0]}', {(op == "DELETE" ? "OLD" : "NEW")}.[{table.PrimaryColumnName}]);
    END");
            cmd.CommandText = commandTextBase("INSERT");
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            cmd.CommandText = commandTextBase("UPDATE");
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            cmd.CommandText = commandTextBase("DELETE");
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        private async Task SetupTableForUpdatesOrDeletesOnly(SqliteSyncTable table, SqliteCommand cmd, CancellationToken cancellationToken = default)
        {
            var commandTextBase = new Func<string, string>((op) => $@"CREATE TRIGGER IF NOT EXISTS [__{table.Name}_ct-{op}__]
    AFTER {op} ON [{table.Name}]
    FOR EACH ROW
    BEGIN
    INSERT INTO [__CORE_SYNC_CT] (TBL, OP, PK_{table.PrimaryColumnType}) VALUES ('{table.Name}', '{op[0]}', {(op == "DELETE" ? "OLD" : "NEW")}.[{table.PrimaryColumnName}]);
    END");

            cmd.CommandText = commandTextBase("UPDATE");
            await cmd.ExecuteNonQueryAsync(cancellationToken);

            cmd.CommandText = commandTextBase("DELETE");
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task RemoveProvisionAsync(CancellationToken cancellationToken = default)
        {
            using var connection = new SqliteConnection(Configuration.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            using var cmd = connection.CreateCommand();

            //1. drop ct table
            cmd.CommandText = $"DROP TABLE IF EXISTS __CORE_SYNC_CT";
            await cmd.ExecuteNonQueryAsync();

            //2. drop remote anchor table
            cmd.CommandText = $"DROP TABLE IF EXISTS __CORE_SYNC_REMOTE_ANCHOR";
            await cmd.ExecuteNonQueryAsync();

            //3. drop local anchor table
            cmd.CommandText = $"DROP TABLE IF EXISTS __CORE_SYNC_LOCAL_ID";
            await cmd.ExecuteNonQueryAsync();

            //4. drop triggers — iterate table names directly; DROP TRIGGER IF EXISTS is safe even if never provisioned
            foreach (SqliteSyncTable table in Configuration.Tables)
            {
                await DisableChangeTrackingForTable(cmd, table.Name, cancellationToken);
            }
        }

        public async Task<SyncVersion> GetSyncVersionAsync(CancellationToken cancellationToken = default)
        {
            await InitializeStoreAsync(cancellationToken);

            using var c = new SqliteConnection(Configuration.ConnectionString);
            try
            {
                await c.OpenAsync(cancellationToken);

                using var cmd = new SqliteCommand();
                using var tr = c.BeginTransaction();
                cmd.Connection = c;
                cmd.Transaction = tr;

                cmd.CommandText = "SELECT MAX(ID) FROM __CORE_SYNC_CT";
                var version = await cmd.ExecuteLongScalarAsync(cancellationToken);

                cmd.CommandText = "SELECT MIN(ID) FROM  __CORE_SYNC_CT";
                var minVersion = await cmd.ExecuteLongScalarAsync(cancellationToken);

                return new SyncVersion(version, minVersion);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Unable to get current/minimum version from store", ex);
            }
        }

        public async Task<SyncVersion> ApplyRetentionPolicyAsync(int minVersion, CancellationToken cancellationToken = default)
        {
            await InitializeStoreAsync(cancellationToken);

            using var c = new SqliteConnection(Configuration.ConnectionString);
            try
            {
                await c.OpenAsync();

                using var cmd = new SqliteCommand();
                using var tr = c.BeginTransaction();
                cmd.Connection = c;
                cmd.Transaction = tr;

                try
                {
                    cmd.CommandText = $"DELETE FROM __CORE_SYNC_CT WHERE ID < {minVersion}";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);

                    cmd.CommandText = "SELECT MAX(ID) FROM __CORE_SYNC_CT";
                    var version = await cmd.ExecuteLongScalarAsync(cancellationToken);

                    cmd.CommandText = "SELECT MIN(ID) FROM  __CORE_SYNC_CT";
                    var newMinVersion = await cmd.ExecuteLongScalarAsync(cancellationToken);

                    tr.Commit();

                    return new SyncVersion(version, newMinVersion);
                }
                catch (Exception)
                {
                    tr.Rollback();
                    throw;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Unable to apply version {minVersion} to tracking table of the store", ex);
            }
        }

        public async Task EnableChangeTrackingForTable(string name, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace", nameof(name));
            }

            await InitializeStoreAsync(cancellationToken);

            var table = Configuration.Tables.Cast<SqliteSyncTable>().FirstOrDefault(_ => _.Name == name);

            if (table == null)
            {
                throw new InvalidOperationException($"Unable to find table with name '{name}'");
            }

            using var connection = new SqliteConnection(Configuration.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            using var cmd = connection.CreateCommand();

            if (table.SyncDirection == SyncDirection.UploadAndDownload ||
                (table.SyncDirection == SyncDirection.UploadOnly && ProviderMode == ProviderMode.Local) ||
                (table.SyncDirection == SyncDirection.DownloadOnly && ProviderMode == ProviderMode.Remote))
            {
                await SetupTableForFullChangeDetection(table, cmd, cancellationToken);
            }
            else
            {
                await SetupTableForUpdatesOrDeletesOnly(table, cmd, cancellationToken);
            }
        }

        public async Task DisableChangeTrackingForTable(string name, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException($"'{nameof(name)}' cannot be null or whitespace", nameof(name));
            }

            var table = Configuration.Tables.Cast<SqliteSyncTable>().FirstOrDefault(_ => _.Name == name) ?? throw new InvalidOperationException($"Unable to find table with name '{name}'");
            using var connection = new SqliteConnection(Configuration.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            using var cmd = connection.CreateCommand();
            await DisableChangeTrackingForTable(cmd, name, cancellationToken);
        }

        private async Task DisableChangeTrackingForTable(SqliteCommand cmd, string tableName, CancellationToken cancellationToken)
        {
            var commandTextBase = new Func<string, string>((op) => $@"DROP TRIGGER IF EXISTS [__{tableName}_ct-{op}__]");
            cmd.CommandText = commandTextBase("INSERT");
            await cmd.ExecuteNonQueryAsync();

            cmd.CommandText = commandTextBase("UPDATE");
            await cmd.ExecuteNonQueryAsync();

            cmd.CommandText = commandTextBase("DELETE");
            await cmd.ExecuteNonQueryAsync();
        }

    }
}