using BoltSharp.Backend;
using BoltSharp.Handshake;
using BoltSharp.Messages;
using BoltSharp.PackStream;
using BoltSharp.Sessions;
using BoltSharp.Tests.Sessions;
using BoltSharp.Transport;
using Xunit;

namespace BoltSharp.Tests.Transport;

public sealed class ProviderControlTests
{
    private const int IoTimeout = 5_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(IoTimeout);
    private const string Stall = "STALL";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ResetClosesBeforeUncooperativeInvocationRetires(bool optionalCancellation, bool lateFailure)
    {
        var gate = new Gate { OptionalCancellation = optionalCancellation, ThrowFromRead = lateFailure };
        var provider = new Provider(gate);
        await using var server = await StartAsync(provider, resetMilliseconds: 150);
        using var client = Connect(server, Stall);
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            client.SendRequest(SessionHarness.Run(ReferenceQueryEvaluator.ScalarQueryText));
            client.SendRequest(new ResetRequest());
            AssertInterrupted(client.ReadResponse());
            Assert.IsType<IgnoredResponse>(client.ReadResponse());
            AssertFailure(client.ReadResponse(), "2DN03", "Neo.DatabaseError.Transaction.TransactionTerminationFailed");
            Assert.Equal("closed", client.WaitForClose(IoTimeout));
            if (optionalCancellation)
            {
                await gate.Cancelled.Task.WaitAsync(Deadline);
            }
            Assert.Equal(1, provider.Prepares);
            AssertHeld(server, gate);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        AssertRetired(server, gate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooperativeResetRetiresCursorBeforeRepeatedResetAndNewWork(bool discard)
    {
        var gate = new Gate { OptionalCancellation = true, FinishOnCancellation = true };
        var provider = new Provider(gate);
        await using var server = await StartAsync(provider);
        using var client = Connect(server, Stall);
        client.SendRequest(discard ? new DiscardRequest(1, null) : new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            client.SendRequest(SessionHarness.Run(ReferenceQueryEvaluator.ScalarQueryText));
            client.SendRequest(new ResetRequest());
            client.SendRequest(new ResetRequest());
            client.SendRequest(SessionHarness.Run(ReferenceQueryEvaluator.ScalarQueryText));
            AssertInterrupted(client.ReadResponse());
            Assert.IsType<IgnoredResponse>(client.ReadResponse());
            Assert.IsType<SuccessResponse>(client.ReadResponse());
            Assert.IsType<SuccessResponse>(client.ReadResponse());
            Assert.IsType<SuccessResponse>(client.ReadResponse());
            await gate.Cancelled.Task.WaitAsync(Deadline);
            Assert.Equal(0, gate.ActiveReads);
            Assert.Equal(1, gate.Disposals);
            Assert.Equal(2, provider.Prepares);
            AssertScalarResult(client);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task TlsCanReadResetWhileProviderOwnsTheSession()
    {
        var gate = new Gate { OptionalCancellation = true, FinishOnCancellation = true };
        using var certificate = TransportTestSupport.CreateSelfSignedCertificate();
        await using var server = await TransportTestSupport.StartServerAsync(() => new BoltTcpServerOptions
        {
            Tls = new BoltTlsServerOptions(certificate),
            CredentialVerifier = TestCredentialVerifier.AcceptAll(),
            OperationProviderFactory = () => new Provider(gate),
            ResetRecoveryTimeout = TimeSpan.FromSeconds(2),
        });
        using var client = TestBoltClient.ConnectTls(server.BoundEndPoint!, certificate, ioTimeout: IoTimeout);
        client.Handshake(new BoltProtocolVersion(5, 8));
        client.SendRequest(SessionHarness.Hello());
        Assert.IsType<SuccessResponse>(client.ReadResponse());
        client.SendRequest(SessionHarness.Logon());
        Assert.IsType<SuccessResponse>(client.ReadResponse());
        client.SendRequest(SessionHarness.Run(Stall));
        Assert.IsType<SuccessResponse>(client.ReadResponse());
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            client.SendRequest(new ResetRequest());
            AssertInterrupted(client.ReadResponse());
            Assert.IsType<SuccessResponse>(client.ReadResponse());
            await gate.Cancelled.Task.WaitAsync(Deadline);
            Assert.Equal(1, gate.Disposals);
            AssertScalar(client);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task LookaheadOverflowClosesTransportAndRetainsTheOnlyProviderOwner()
    {
        var gate = new Gate { OptionalCancellation = true };
        var provider = new Provider(gate);
        await using var server = await StartAsync(provider);
        using var client = Connect(server, Stall);
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            var request = TransportRequestEncoder.Encode(SessionHarness.Run(ReferenceQueryEvaluator.ScalarQueryText));
            var frame = TransportTestSupport.Frame(request);
            var pipeline = Enumerable.Repeat(frame, BoltSessionOptions.Default.MaxBatchSize + 1)
                .SelectMany(bytes => bytes).ToArray();
            client.SendRaw(pipeline);
            Assert.Equal("closed", client.WaitForClose(IoTimeout));
            await gate.Cancelled.Task.WaitAsync(Deadline);
            AssertHeld(server, gate);
            Assert.Equal(1, provider.Prepares);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        AssertRetired(server, gate);
        Assert.Equal(1, server.Diagnostics.ConnectionsFailed);
    }

    [Fact]
    public async Task ResetCanInterruptPrepareAndRetireHandleReturnedAfterCancellation()
    {
        var gate = new Gate();
        var provider = new Provider(gate) { StallPrepare = true };
        await using var server = await StartAsync(provider);
        using var client = Connect(server);
        client.SendRequest(SessionHarness.Run(Stall));
        try
        {
            await provider.PrepareEntered.Task.WaitAsync(Deadline);
            client.SendRequest(new ResetRequest());
            await gate.Cancelled.Task.WaitAsync(Deadline);
            Assert.Equal(0, gate.Disposals);
            provider.ReleasePrepare.TrySetResult();
            AssertInterrupted(client.ReadResponse());
            Assert.IsType<SuccessResponse>(client.ReadResponse());
            Assert.Equal(1, gate.Disposals);
            Assert.False(gate.Entered.Task.IsCompleted);
            AssertScalar(client);
        }
        finally
        {
            provider.ReleasePrepare.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetRecoveryOrGoodbyeClosesWhileDisposeStillOwnsCursor(bool goodbye)
    {
        var gate = new Gate { StallDispose = true };
        await using var server = await StartAsync(new Provider(gate), resetMilliseconds: 150);
        using var client = Connect(server, Stall);
        try
        {
            client.SendRequest(goodbye ? new GoodbyeRequest() : new ResetRequest());
            await gate.DisposeEntered.Task.WaitAsync(Deadline);
            if (!goodbye)
            {
                AssertFailure(client.ReadResponse(), "2DN03", "Neo.DatabaseError.Transaction.TransactionTerminationFailed");
            }
            Assert.Equal("closed", client.WaitForClose(IoTimeout));
            Assert.Equal(1, gate.Disposals);
            Assert.Equal(1, server.Diagnostics.ConnectionsActive);
        }
        finally
        {
            gate.ReleaseDispose.TrySetResult();
        }
        AssertRetired(server, gate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupOrCancellationCallbackFailureFailsClosed(bool callbackFailure)
    {
        var gate = new Gate
        {
            OptionalCancellation = true, FinishOnCancellation = true,
            ThrowFromDispose = !callbackFailure, ThrowFromCallback = callbackFailure,
        };
        await using var server = await StartAsync(new Provider(gate));
        var lifecycleFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Diagnostics.Event += e =>
        {
            if (e.Kind == BoltTransportEventKind.ProviderLifecycleFailed)
            {
                lifecycleFailure.TrySetResult(e.Detail!);
            }
        };
        using var client = Connect(server, Stall);
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            client.SendRequest(new ResetRequest());
            AssertInterrupted(client.ReadResponse());
            Assert.IsType<FailureResponse>(client.ReadResponse());
            Assert.Equal("closed", client.WaitForClose(IoTimeout));
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        Assert.Equal(callbackFailure ? "cancellation-callback" : "operation-dispose",
            await lifecycleFailure.Task.WaitAsync(Deadline));
        AssertRetired(server, gate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAndRepeatedShutdownRetainActiveInvocation(bool raceReset)
    {
        var gate = new Gate { OptionalCancellation = true };
        await using var server = await StartAsync(new Provider(gate), shutdownMilliseconds: 200);
        var closed = Barrier();
        server.Diagnostics.Event += e =>
        {
            if (e.Kind == BoltTransportEventKind.TransportClosed)
            {
                closed.TrySetResult();
            }
        };
        using var client = Connect(server, Stall);
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            if (raceReset)
            {
                client.SendRequest(new ResetRequest());
            }
            client.Dispose();
            await gate.Cancelled.Task.WaitAsync(Deadline);
            await Task.WhenAll(server.StopAsync(), server.StopAsync()).WaitAsync(Deadline);
            await closed.Task.WaitAsync(Deadline);
            Assert.Equal(BoltShutdownOutcome.Incomplete, server.ShutdownOutcome);
            AssertHeld(server, gate);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        AssertRetired(server, gate);
        await server.StopAsync().WaitAsync(Deadline);
        Assert.Equal(BoltShutdownOutcome.Incomplete, server.ShutdownOutcome);
    }

    [Fact]
    public async Task RunningCancellationCallbackRetainsOwnershipThroughTransportClosure()
    {
        var gate = new Gate { OptionalCancellation = true, FinishOnCancellation = true, StallCallback = true };
        await using var server = await StartAsync(new Provider(gate), resetMilliseconds: 150);
        using var client = Connect(server, Stall);
        client.SendRequest(new PullRequest(1, null));
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            client.SendRequest(new ResetRequest());
            await gate.Cancelled.Task.WaitAsync(Deadline);
            AssertInterrupted(client.ReadResponse());
            AssertFailure(client.ReadResponse(), "2DN03", "Neo.DatabaseError.Transaction.TransactionTerminationFailed");
            Assert.Equal("closed", client.WaitForClose(IoTimeout));
            AssertHeld(server, gate);
        }
        finally
        {
            gate.ReleaseCallback.TrySetResult();
            gate.Release.TrySetResult();
        }
        AssertRetired(server, gate);
    }

    [Fact]
    public async Task ResetAndNormalCompletionRaceHasOnlyTwoOrderedOutcomes()
    {
        for (var i = 0; i < 16; i++)
        {
            var gate = new Gate();
            await using var server = await StartAsync(new Provider(gate));
            using var client = Connect(server, Stall);
            client.SendRequest(new PullRequest(1, null));
            try
            {
                await gate.Entered.Task.WaitAsync(Deadline);
                await Task.WhenAll(
                    Task.Run(() => client.SendRequest(new ResetRequest())),
                    Task.Run(() => gate.Release.TrySetResult()));
                var prior = client.ReadResponse();
                if (prior is RecordResponse)
                {
                    Assert.IsType<SuccessResponse>(client.ReadResponse());
                }
                else
                {
                    AssertInterrupted(prior);
                }
                Assert.IsType<SuccessResponse>(client.ReadResponse());
                Assert.Equal(1, gate.Disposals);
                AssertScalar(client);
            }
            finally
            {
                gate.Release.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task ClosedButBlockedConnectionsKeepAdmissionAndIndependentSessionsRun()
    {
        const int limit = 4;
        var gates = Enumerable.Range(0, limit).Select(_ => new Gate()).ToArray();
        var providers = new Queue<Provider>(gates.Select(gate => new Provider(gate)));
        await using var server = await TransportTestSupport.StartServerAsync(() => new BoltTcpServerOptions
        {
            MaxConnections = limit,
            ResetRecoveryTimeout = TimeSpan.FromMilliseconds(150),
            CredentialVerifier = TestCredentialVerifier.AcceptAll(),
            OperationProviderFactory = () =>
            {
                lock (providers)
                {
                    return providers.Count == 0 ? new Provider(new Gate()) : providers.Dequeue();
                }
            },
        });
        var clients = new List<TestBoltClient>();
        try
        {
            foreach (var gate in gates.Take(limit - 1))
            {
                var client = Connect(server, Stall);
                clients.Add(client);
                client.SendRequest(new PullRequest(1, null));
                await gate.Entered.Task.WaitAsync(Deadline);
            }

            var independent = Connect(server);
            clients.Add(independent);
            AssertScalar(independent);
            independent.SendRequest(SessionHarness.Run(Stall));
            Assert.IsType<SuccessResponse>(independent.ReadResponse());
            independent.SendRequest(new PullRequest(1, null));
            await gates[^1].Entered.Task.WaitAsync(Deadline);

            foreach (var client in clients)
            {
                client.SendRequest(new ResetRequest());
            }
            foreach (var client in clients)
            {
                AssertInterrupted(client.ReadResponse());
                Assert.IsType<FailureResponse>(client.ReadResponse());
                Assert.Equal("closed", client.WaitForClose(IoTimeout));
            }

            for (var i = 0; i < 2 * limit; i++)
            {
                using var rejected = TestBoltClient.Connect(server.BoundEndPoint!, IoTimeout);
                Assert.Equal("closed", rejected.WaitForClose(IoTimeout));
            }

            Assert.Equal(limit, server.Diagnostics.ConnectionsActive);
            Assert.Equal(limit, server.Diagnostics.ConnectionsAccepted);
            Assert.True(TransportTestSupport.WaitUntil(
                () => server.Diagnostics.ConnectionsRejectedForCapacity == 2 * limit, Deadline));
            Assert.All(gates, gate => Assert.Equal(0, gate.Disposals));
        }
        finally
        {
            foreach (var gate in gates)
            {
                gate.Release.TrySetResult();
            }
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }

        Assert.True(TransportTestSupport.WaitUntil(() => server.Diagnostics.ConnectionsActive == 0, Deadline));
        Assert.All(gates, gate => Assert.Equal(1, gate.Disposals));
        using var recoveredCapacity = Connect(server);
        AssertScalar(recoveredCapacity);
    }

    private static TestBoltClient Connect(BoltTcpServer server, string? query = null) =>
        TransportTestSupport.ConnectAndAuthorize(server, query, IoTimeout);

    private static Task<BoltTcpServer> StartAsync(
        Provider provider, int resetMilliseconds = 2000, int shutdownMilliseconds = 1000) =>
        TransportTestSupport.StartServerAsync(() => new BoltTcpServerOptions
        {
            CredentialVerifier = TestCredentialVerifier.AcceptAll(),
            OperationProviderFactory = () => provider,
            ResetRecoveryTimeout = TimeSpan.FromMilliseconds(resetMilliseconds),
            ShutdownTimeout = TimeSpan.FromMilliseconds(shutdownMilliseconds),
        });

    private static void AssertHeld(BoltTcpServer server, Gate gate)
    {
        Assert.Equal(1, gate.ActiveReads);
        Assert.Equal(0, gate.Disposals);
        Assert.Equal(1, server.Diagnostics.ConnectionsActive);
    }

    private static void AssertRetired(BoltTcpServer server, Gate gate)
    {
        Assert.True(TransportTestSupport.WaitUntil(() => server.Diagnostics.ConnectionsActive == 0, Deadline));
        Assert.Equal(1, gate.Disposals);
        Assert.Equal(0, gate.ActiveReads);
        Assert.Equal(1, server.Diagnostics.ConnectionsAccepted);
        Assert.Equal(1, server.Diagnostics.ConnectionsCompleted + server.Diagnostics.ConnectionsFailed);
    }

    private static void AssertScalar(TestBoltClient client)
    {
        client.SendRequest(SessionHarness.Run(ReferenceQueryEvaluator.ScalarQueryText));
        Assert.IsType<SuccessResponse>(client.ReadResponse());
        AssertScalarResult(client);
    }

    private static void AssertScalarResult(TestBoltClient client)
    {
        client.SendRequest(new PullRequest(1, null));
        var record = Assert.IsType<RecordResponse>(client.ReadResponse());
        Assert.Equal(42, Assert.IsType<PackStreamInteger>(Assert.Single(record.Data.Items)).Value);
        Assert.IsType<SuccessResponse>(client.ReadResponse());
    }

    private static void AssertInterrupted(BoltResponse response) =>
        AssertFailure(response, "25N14", "Neo.ClientError.Transaction.Terminated");

    private static void AssertFailure(BoltResponse response, string status, string code)
    {
        var failure = Assert.IsType<FailureResponse>(response);
        Assert.Equal(status, TransportTestSupport.GetStringEntry(failure.Metadata, "gql_status"));
        Assert.Equal(code, TransportTestSupport.GetStringEntry(failure.Metadata, "neo4j_code"));
    }

    private static TaskCompletionSource Barrier() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Gate
    {
        public bool OptionalCancellation { get; init; }
        public bool FinishOnCancellation { get; init; }
        public bool ThrowFromRead { get; init; }
        public bool ThrowFromDispose { get; init; }
        public bool StallDispose { get; init; }
        public bool StallCallback { get; init; }
        public bool ThrowFromCallback { get; init; }
        public TaskCompletionSource Entered { get; } = Barrier();
        public TaskCompletionSource Cancelled { get; } = Barrier();
        public TaskCompletionSource Release { get; } = Barrier();
        public TaskCompletionSource DisposeEntered { get; } = Barrier();
        public TaskCompletionSource ReleaseDispose { get; } = Barrier();
        public TaskCompletionSource ReleaseCallback { get; } = Barrier();
        public int ActiveReads;
        public int Disposals;
    }

    private sealed class Provider(Gate gate) : IBoltCancellableOperationProvider
    {
        private readonly ReferenceOperationProvider _reference = new();
        public bool StallPrepare { get; init; }
        public TaskCompletionSource PrepareEntered { get; } = Barrier();
        public TaskCompletionSource ReleasePrepare { get; } = Barrier();
        public int Prepares;

        public IBoltOperation? Prepare(RunRequest run) => Prepare(run, CancellationToken.None);

        public IBoltOperation? Prepare(RunRequest run, CancellationToken token)
        {
            Interlocked.Increment(ref Prepares);
            if (run.Query != Stall)
            {
                return _reference.Prepare(run);
            }
            if (StallPrepare)
            {
                using var registration = token.Register(() => gate.Cancelled.TrySetResult());
                PrepareEntered.TrySetResult();
                ReleasePrepare.Task.GetAwaiter().GetResult();
            }
            return gate.OptionalCancellation ? new CancellableCursor(gate) : new LegacyCursor(gate);
        }
    }

    private class LegacyCursor(Gate gate) : IBoltOperation
    {
        private bool _read;
        public IReadOnlyList<string> Fields => ["value"];

        public IReadOnlyList<PackStreamValue?>? ReadRow() => Read(CancellationToken.None);

        protected IReadOnlyList<PackStreamValue?>? Read(CancellationToken token)
        {
            if (_read)
            {
                return null;
            }
            _read = true;
            Interlocked.Increment(ref gate.ActiveReads);
            try
            {
                using var registration = token.Register(() =>
                {
                    gate.Cancelled.TrySetResult();
                    if (gate.StallCallback)
                    {
                        gate.ReleaseCallback.Task.GetAwaiter().GetResult();
                    }
                    if (gate.ThrowFromCallback)
                    {
                        throw new InvalidOperationException("private callback error");
                    }
                });
                gate.Entered.TrySetResult();
                if (gate.FinishOnCancellation)
                {
                    // Use the observing callback as the sole cancellation wake-up. A second
                    // token registration can run first and let this one be unregistered.
                    Task.WhenAny(gate.Release.Task, gate.Cancelled.Task).GetAwaiter().GetResult();
                    token.ThrowIfCancellationRequested();
                }
                else
                {
                    gate.Release.Task.GetAwaiter().GetResult();
                }
                if (gate.ThrowFromRead)
                {
                    throw new InvalidOperationException("private read error");
                }
                return [new PackStreamInteger(7)];
            }
            finally
            {
                Interlocked.Decrement(ref gate.ActiveReads);
            }
        }

        public void Dispose()
        {
            Assert.Equal(0, gate.ActiveReads);
            Interlocked.Increment(ref gate.Disposals);
            gate.DisposeEntered.TrySetResult();
            if (gate.StallDispose)
            {
                gate.ReleaseDispose.Task.GetAwaiter().GetResult();
            }
            if (gate.ThrowFromDispose)
            {
                throw new InvalidOperationException("private cleanup error");
            }
        }
    }

    private sealed class CancellableCursor(Gate gate) : LegacyCursor(gate), IBoltCancellableOperation
    {
        public IReadOnlyList<PackStreamValue?>? ReadRow(CancellationToken token) => Read(token);
    }
}
