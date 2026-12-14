using System.Collections.Generic;

namespace CoreSync
{
    /// <summary>
    /// Implemented by providers that report the changes their most recent
    /// <see cref="ISyncProviderBase.ApplyChangesAsync"/> call committed without writing.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="ISyncProviderBase"/> so that custom providers keep compiling. Every
    /// provider in this repository implements it; code holding an <see cref="ISyncProviderBase"/> can
    /// test for it (<c>provider is IUnappliedItemsSource source</c>).
    /// </remarks>
    public interface IUnappliedItemsSource
    {
        /// <summary>
        /// Gets the changes that the most recent <see cref="ISyncProviderBase.ApplyChangesAsync"/> call on
        /// this instance committed without writing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Empty until a change set is applied, reset when the next one starts, and left empty when the call
        /// throws (the transaction is rolled back, so nothing was committed). Conflicts that the conflict
        /// resolution function chose to skip are not included: those are decisions, not failures.
        /// </para>
        /// <para>
        /// The anchor still moves past these items, so an incremental synchronization will not send them
        /// again. Which failures end up here rather than in an exception depends on the provider: see its
        /// own documentation of this property.
        /// </para>
        /// <para>
        /// The value belongs to the instance, not to a call: read it after awaiting the apply (or
        /// <see cref="SyncAgent.SynchronizeAsync"/>) and do not apply change sets concurrently on the same
        /// instance if you rely on it.
        /// </para>
        /// </remarks>
        IReadOnlyList<UnappliedSyncItem> UnappliedItems { get; }
    }
}
