using System;

namespace CoreSync
{
    /// <summary>
    /// A change from an applied change set that the provider could not write to its store,
    /// even after retrying it in later passes.
    /// </summary>
    /// <remarks>
    /// The provider still commits the rest of the change set and advances the anchor past it, so the
    /// item will not be sent again by an incremental synchronization. The typical cause is a row whose
    /// parent is not in the store and was not in the change set either (a foreign key violation). A
    /// caller that wants the row can reinitialize the store from a fresh snapshot.
    /// </remarks>
    public sealed class UnappliedSyncItem
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UnappliedSyncItem"/> class.
        /// </summary>
        /// <param name="item">The change that could not be applied.</param>
        /// <param name="attemptedChangeType">
        /// The operation last attempted for it, which can differ from <see cref="SyncItem.ChangeType"/>
        /// (an insert for a row that already exists is retried as an update, for example).
        /// </param>
        /// <param name="error">The error raised by the last attempt, if the write threw one.</param>
        /// <exception cref="ArgumentNullException"><paramref name="item"/> is <c>null</c>.</exception>
        public UnappliedSyncItem(SyncItem item, ChangeType attemptedChangeType, Exception? error)
        {
            Item = item ?? throw new ArgumentNullException(nameof(item));
            AttemptedChangeType = attemptedChangeType;
            Error = error;
        }

        /// <summary>
        /// Gets the change that could not be applied.
        /// </summary>
        public SyncItem Item { get; }

        /// <summary>
        /// Gets the name of the table the change belongs to.
        /// </summary>
        public string TableName => Item.TableName;

        /// <summary>
        /// Gets the operation last attempted for the change.
        /// </summary>
        public ChangeType AttemptedChangeType { get; }

        /// <summary>
        /// Gets the error raised by the last attempt, or <c>null</c> when the write did not throw but
        /// affected no row (for example an insert ignored by a constraint other than the primary key).
        /// </summary>
        public Exception? Error { get; }

        /// <inheritdoc />
        public override string ToString()
            => Error == null
                ? $"Unable to {AttemptedChangeType} {Item}"
                : $"Unable to {AttemptedChangeType} {Item}: {Error.Message}";
    }
}
