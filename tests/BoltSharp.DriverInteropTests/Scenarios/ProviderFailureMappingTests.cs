using System.Text;
using BoltSharp.Backend;
using BoltSharp.DriverInteropTests.Infrastructure;
using BoltSharp.Messages;
using BoltSharp.PackStream;
using BoltSharp.Sessions;
using BoltSharp.Transport;
using Neo4j.Driver;
using Xunit;

namespace BoltSharp.DriverInteropTests.Scenarios;

[Collection("B5-B")]
public sealed class ProviderFailureMappingTests
{
    private const string PrivateDetail = "private-storage-diagnostic-sentinel";

    [Theory]
    [InlineData("InvalidQuery", "42001", "Neo.ClientError.Statement.SyntaxError", typeof(ClientException), false)]
    [InlineData("ReadOnlyViolation", "08N08", "Neo.ClientError.General.ForbiddenOnReadOnlyDatabase", typeof(ClientException), false)]
    [InlineData("Unsupported", "51N31", "Neo.ClientError.Statement.UnsupportedOperationError", typeof(ClientException), false)]
    [InlineData("Unavailable", "08N09", "Neo.TransientError.General.DatabaseUnavailable", typeof(TransientException), true)]
    [InlineData("Cancelled", "25N14", "Neo.ClientError.Transaction.Terminated", typeof(ClientException), false)]
    [InlineData("Forbidden", "42NFF", "Neo.ClientError.Security.Forbidden", typeof(ForbiddenException), false)]
    [InlineData("AuthenticationRequired", "50N42", "Neo.ClientError.Security.Unauthorized", typeof(AuthenticationException), false)]
    [InlineData("Unexpected", "50N00", "Neo.DatabaseError.General.UnknownError", typeof(DatabaseException), false)]
    [InlineData("UndefinedKind", "50N00", "Neo.DatabaseError.General.UnknownError", typeof(DatabaseException), false)]
    [InlineData("LegacyException", "50N00", "Neo.DatabaseError.General.UnknownError", typeof(DatabaseException), false)]
    [InlineData("LegacyCancellation", "50N00", "Neo.DatabaseError.General.UnknownError", typeof(DatabaseException), false)]
    [InlineData("LegacyRefusal", "50N42", "Neo.ClientError.Request.Invalid", typeof(ProtocolException), false)]
    [InlineData("ReadRow", "25N14", "Neo.ClientError.Transaction.Terminated", typeof(ClientException), false)]
    [InlineData("Fields", "08N09", "Neo.TransientError.General.DatabaseUnavailable", typeof(TransientException), true)]
    public async Task ExactWireAndDriverFailureWithSuccessfulFollowup(
        string query, string status, string code, Type driverType, bool retriable)
    {
        var provider = new FailingProvider();
        await using var server = BoltTcpServer.Create(new BoltTcpServerOptions
        {
            CredentialVerifier = TestCredentials.Verifier,
            OperationProviderFactory = () => provider,
        });
        await server.StartAsync();
        await using var tap = await WireTapProxy.StartAsync(server.BoundEndPoint!);
        Neo4jException error;
        await using (var driver = DriverFactory.Plaintext(tap.HostPort,
            configure: cfg => cfg.WithMaxConnectionPoolSize(1)))
        {
            await using var session = driver.AsyncSession();
            error = await Assert.ThrowsAnyAsync<Neo4jException>(async () =>
            {
                var cursor = await DriverFactory.Bounded(session.RunAsync(query));
                await DriverFactory.Bounded(cursor.ConsumeAsync());
            });
            Assert.IsType(driverType, error);
            Assert.Equal(status, error.GqlStatus);
            Assert.Equal(code, error.Code);
            Assert.Equal(retriable, error.IsRetriable);
            Assert.DoesNotContain(PrivateDetail, error.Message, StringComparison.Ordinal);

            var followup = await DriverFactory.Bounded(session.RunAsync(ReferenceQueryEvaluator.ScalarQueryText));
            Assert.True(await DriverFactory.Bounded(followup.FetchAsync()));
            Assert.Equal(42L, followup.Current["answer"].As<long>());
            await DriverFactory.Bounded(followup.ConsumeAsync());
        }

        Assert.Equal(1, provider.FailedAttempts);
        Assert.Equal(query is "ReadRow" or "Fields" ? 1 : 0, provider.Disposals);
        Assert.True(await tap.WaitForClosedConnectionsAsync(1, DriverFactory.DefaultBound));
        var (connection, transcript) = tap.FindConnection(t => t.CountServer("FAILURE") == 1);
        var failure = Assert.Single(transcript.ServerMessages, m => m.Name == "FAILURE");
        Assert.Contains($"gql_status={status}", failure.Description, StringComparison.Ordinal);
        Assert.Contains(code, failure.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(Encoding.UTF8.GetBytes(PrivateDetail)), failure.Hex);
        EvidenceWriter.Write($"provider-mapping-{query}", new
        {
            query,
            status,
            code,
            driver_class = error.GetType().Name,
            retriable = error.IsRetriable,
            provider.FailedAttempts,
            provider.Disposals,
            transcript = transcript.ToDocument(connection),
        });
    }

    private sealed class FailingProvider : IBoltOperationProvider
    {
        private readonly ReferenceOperationProvider _reference = new();
        public int FailedAttempts;
        public int Disposals;

        public IBoltOperation? Prepare(RunRequest run)
        {
            if (run.Query == ReferenceQueryEvaluator.ScalarQueryText)
            {
                return _reference.Prepare(run);
            }

            Interlocked.Increment(ref FailedAttempts);
            return run.Query switch
            {
                "UndefinedKind" => throw new BoltProviderFailureException((BoltProviderFailureKind)999, Diagnostic()),
                "LegacyException" => throw Diagnostic(),
                "LegacyCancellation" => throw new OperationCanceledException(PrivateDetail),
                "LegacyRefusal" => null,
                "ReadRow" or "Fields" => new ClassifiedCursor(this, run.Query),
                _ => throw new BoltProviderFailureException(Enum.Parse<BoltProviderFailureKind>(run.Query), Diagnostic()),
            };
        }
    }

    private sealed class ClassifiedCursor(FailingProvider owner, string fault) : IBoltOperation
    {
        public IReadOnlyList<string> Fields => fault == "Fields"
            ? throw new BoltProviderFailureException(BoltProviderFailureKind.Unavailable, Diagnostic())
            : ["answer"];

        public IReadOnlyList<PackStreamValue?>? ReadRow() =>
            throw new BoltProviderFailureException(BoltProviderFailureKind.Cancelled, Diagnostic());

        public void Dispose() => Interlocked.Increment(ref owner.Disposals);
    }

    private static InvalidOperationException Diagnostic() => new(PrivateDetail);
}
