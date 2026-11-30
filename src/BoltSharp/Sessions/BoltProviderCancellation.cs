using BoltSharp.Messages;
using BoltSharp.PackStream;

namespace BoltSharp.Sessions;

/// <summary>Optional cooperative cancellation for preparing an operation.</summary>
public interface IBoltCancellableOperationProvider : IBoltOperationProvider
{
    /// <summary>
    /// Prepares a result using the token for this call. Cancellation requests can be delivered
    /// concurrently. Return only when preparation has physically ended, releasing any resources
    /// that are not handed back in the returned handle.
    /// </summary>
    /// <remarks>
    /// Keep registrations scoped to the call. A callback may signal a thread-safe cancellation
    /// primitive. It must neither access or release resources owned by the call nor wait for the
    /// call to return. Unregister before returning.
    /// </remarks>
    IBoltOperation? Prepare(RunRequest run, CancellationToken cancellationToken);
}

/// <summary>Optional cooperative cancellation for reading the next result row.</summary>
public interface IBoltCancellableOperation : IBoltOperation
{
    /// <summary>
    /// Reads a row using the token for this call. Cancellation requests can be delivered concurrently.
    /// Return only when row access has physically ended.
    /// </summary>
    /// <remarks>
    /// Keep registrations scoped to the call. A callback may signal a thread-safe cancellation
    /// primitive. It must neither access or release resources owned by the call nor wait for the
    /// call to return. Unregister before returning.
    /// </remarks>
    IReadOnlyList<PackStreamValue?>? ReadRow(CancellationToken cancellationToken);
}
