using BoltSharp.Messages;
using BoltSharp.PackStream;

namespace BoltSharp.Sessions;

/// <summary>A backend-neutral category a provider may explicitly report for query execution.</summary>
public enum BoltProviderFailureKind
{
    /// <summary>An unclassified or permanent internal backend failure.</summary>
    Unexpected,
    /// <summary>The query contains invalid syntax.</summary>
    InvalidQuery,
    /// <summary>The request attempts a write to a read-only database.</summary>
    ReadOnlyViolation,
    /// <summary>The requested operation is not implemented or not supported in this context.</summary>
    Unsupported,
    /// <summary>The backend is temporarily unavailable, including transient admission failures.</summary>
    Unavailable,
    /// <summary>The backend has cancelled or terminated the request.</summary>
    Cancelled,
    /// <summary>The authenticated client lacks permission for the operation.</summary>
    Forbidden,
    /// <summary>The client's credentials do not authorize backend authentication.</summary>
    AuthenticationRequired,
}

/// <summary>
/// Reports a classified provider failure during Prepare, field acquisition or ReadRow.
/// BoltSharp uses an allowlisted wire message. The inner exception is available to the provider
/// and is never serialized or logged by the transport.
/// </summary>
public sealed class BoltProviderFailureException(
    BoltProviderFailureKind kind,
    Exception? innerException = null)
    : Exception("The operation provider reported a classified failure.", innerException)
{
    /// <summary>The failure category selected by the provider.</summary>
    public BoltProviderFailureKind Kind { get; } = kind;
}

internal static class BoltProviderFailures
{
    internal static FailureResponse FromException(Exception ex) =>
        ex is BoltProviderFailureException failure ? FromKind(failure.Kind) : Unexpected();

    internal static FailureResponse FromKind(BoltProviderFailureKind kind) => kind switch
    {
        BoltProviderFailureKind.InvalidQuery => Classified(
            "42001", "Neo.ClientError.Statement.SyntaxError", "The query syntax is invalid.", "CLIENT_ERROR"),
        BoltProviderFailureKind.ReadOnlyViolation => Classified(
            "08N08", "Neo.ClientError.General.ForbiddenOnReadOnlyDatabase",
            "Writes are not permitted on this read-only database.", "CLIENT_ERROR"),
        BoltProviderFailureKind.Unsupported => Classified(
            "51N31", "Neo.ClientError.Statement.UnsupportedOperationError",
            "The requested operation is not supported.", "CLIENT_ERROR"),
        BoltProviderFailureKind.Unavailable => Classified(
            "08N09", "Neo.TransientError.General.DatabaseUnavailable",
            "The operation provider is temporarily unavailable.", "TRANSIENT_ERROR"),
        BoltProviderFailureKind.Cancelled => Classified(
            "25N14", "Neo.ClientError.Transaction.Terminated",
            "The operation provider cancelled the request.", "CLIENT_ERROR"),
        BoltProviderFailureKind.Forbidden => Classified(
            "42NFF", "Neo.ClientError.Security.Forbidden",
            "The client does not have permission for this operation.", "CLIENT_ERROR"),
        BoltProviderFailureKind.AuthenticationRequired => Classified(
            "50N42", "Neo.ClientError.Security.Unauthorized",
            "The operation provider could not authenticate the client.", "CLIENT_ERROR"),
        _ => Unexpected(),
    };

    internal static FailureResponse Interrupted() => Classified(
        "25N14", "Neo.ClientError.Transaction.Terminated",
        "The request was interrupted by connection control.", "CLIENT_ERROR");

    internal static FailureResponse ResetDidNotRetire() => Classified(
        "2DN03", "Neo.DatabaseError.Transaction.TransactionTerminationFailed",
        "RESET could not safely recover the connection.", "DATABASE_ERROR");

    internal static FailureResponse Unexpected() => FailureResponse.FromEntries(
        ("gql_status", new PackStreamString("50N00")),
        ("neo4j_code", new PackStreamString("Neo.DatabaseError.General.UnknownError")),
        ("description", new PackStreamString("The operation provider failed while executing the request.")),
        ("diagnostic_record", new PackStreamMap([])));

    private static FailureResponse Classified(string status, string code, string message, string classification) =>
        FailureResponse.FromEntries(
            ("gql_status", new PackStreamString(status)),
            ("neo4j_code", new PackStreamString(code)),
            ("message", new PackStreamString(message)),
            ("description", new PackStreamString(message)),
            ("diagnostic_record", new PackStreamMap([new("_classification", new PackStreamString(classification))])));
}
