using System.Buffers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

using BoltSharp.Framing;
using BoltSharp.Handshake;
using BoltSharp.Messages;
using BoltSharp.Sessions;

namespace BoltSharp.Transport;

/// <summary>
/// The per-connection pipeline: TLS authentication (when configured), the B2 Bolt handshake,
/// then a single-owner Bolt session and response writer with bounded message lookahead.
/// <para>
/// <b>Single ownership.</b> A provider invocation runs outside the transport loop. The transport
/// may detect control messages while it waits, but only the invocation can access the session
/// until it returns. The pipeline remains under listener ownership until provider cleanup ends.
/// </para>
/// <para>
/// <b>Terminal behavior.</b> When the session reports ShouldClose (GOODBYE, terminal failure,
/// failed retirement) the pipeline writes any final responses, flushes and closes. For GOODBYE
/// no response is fabricated. Cancellation, EOF and transport faults close the connection and
/// dispose the session exactly once.
/// </para>
/// </summary>
internal static class BoltTcpConnection
{
    internal static async Task RunAsync(
        TcpClient client,
        BoltTcpServerOptions options,
        BoltTransportDiagnostics diagnostics,
        string connectionId,
        BoltPlaintextTerminalClose? plaintextClose,
        CancellationToken shutdownCancellationToken)
    {
        using var clientOwnership = client;
        var networkStream = client.GetStream();
        var failed = false;
        var outcome = "closed";
        BoltConnectionSession? session = null;
        SslStream? secureStream = null;
        var transportClosed = false;

        try
        {
            Stream protocolStream = networkStream;

            // B5-A2: TLS authentication happens before any Bolt byte, fails closed, and never
            // downgrades to plaintext.
            if (options.Tls is not null)
            {
                using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCancellationToken);
                tlsCts.CancelAfter(options.TlsHandshakeTimeout);
                var sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
                try
                {
                    // B5B-CI-RACE-REMED-01-R3/F-01: the cancellation token is passed into the
                    // handshake itself, so listener shutdown and the handshake timeout abort the
                    // underlying operation. Task.WaitAsync would cancel only the wait, abandoning a
                    // still-running handshake whose fault is then never observed. The options
                    // reproduce the former overload exactly: same certificate, client-certificate
                    // requirement, protocol set and disabled revocation checking.
                    var authenticationOptions = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = options.Tls.ServerCertificate,
                        ClientCertificateRequired = options.Tls.ClientCertificateRequired,
                        EnabledSslProtocols = options.Tls.EnabledProtocols,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    };
                    await sslStream.AuthenticateAsServerAsync(authenticationOptions, tlsCts.Token)
                        .ConfigureAwait(false);
                    diagnostics.Report(
                        BoltTransportEventKind.TlsHandshakeCompleted,
                        connectionId,
                        sslStream.SslProtocol.ToString());
                    protocolStream = sslStream;
                    secureStream = sslStream;
                }
                catch (Exception ex)
                {
                    // Shutdown cancellation is a lifecycle outcome, not a TLS authentication
                    // failure; only a genuine handshake fault is counted as one.
                    if (!shutdownCancellationToken.IsCancellationRequested)
                    {
                        diagnostics.Report(BoltTransportEventKind.TlsHandshakeFailed, connectionId, ex.GetType().Name);
                    }

                    await sslStream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            // B5-A3: the B2 Bolt handshake, bounded, before any message framing. The negotiator
            // reads exactly the handshake bytes, so pipelined protocol bytes beyond the handshake
            // remain in the stream for the framing reader.
            var negotiator = new BoltHandshakeNegotiator(options.HandshakeOptions);
            BoltHandshakeResult handshake;
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCancellationToken))
            {
                handshakeCts.CancelAfter(options.HandshakeTimeout);
                handshake = await negotiator.NegotiateAsync(protocolStream, handshakeCts.Token)
                    .ConfigureAwait(false);
            }

            if (!handshake.Accepted || handshake.ShouldClose)
            {
                diagnostics.Report(
                    BoltTransportEventKind.BoltHandshakeFailed,
                    connectionId,
                    $"accepted={handshake.Accepted} version={handshake.SelectedVersion?.ToString() ?? "none"}");
                return;
            }

            diagnostics.Report(
                BoltTransportEventKind.BoltHandshakeCompleted,
                connectionId,
                $"v{handshake.SelectedVersion} mode={handshake.Mode}");

            // B5-A5: one B3-B session per negotiated connection, initialized in NEGOTIATION with
            // the configured verifier (fail-closed when none) and the B3-C reference backend.
            var operationProvider = options.OperationProviderFactory!();
            session = new BoltConnectionSession(
                operationProvider,
                new BoltSessionOptions { Verifier = options.CredentialVerifier },
                new BoltMessageCodec());

            var terminal = await RunMessageLoopAsync(
                    session,
                    protocolStream,
                    options,
                    diagnostics,
                    connectionId,
                    client,
                    options.Tls is null ? plaintextClose : null,
                    CloseTransport,
                    shutdownCancellationToken)
                .ConfigureAwait(false);
            if (terminal is { } disposition)
            {
                failed = disposition.Failed;
                outcome = disposition.Detail;
            }
        }
        catch (Exception ex) when (IsClientDisconnect(ex))
        {
            // Clean client disconnect or deliberate closure: classified, not an error.
            outcome = "client-disconnect";
        }
        catch (OperationCanceledException) when (shutdownCancellationToken.IsCancellationRequested)
        {
            // Listener shutdown: classified as completed shutdown cleanup.
            outcome = "listener-shutdown";
        }
        catch (OperationCanceledException)
        {
            // A bounded phase (TLS/handshake/read/write) timed out: fail closed.
            failed = true;
            outcome = "timeout";
        }
        catch (BoltFramingException ex)
        {
            // Accepted B2 framing error classification: fail closed.
            failed = true;
            outcome = $"framing:{ex.GetType().Name}";
        }
        catch (BoltHandshakeTruncatedException)
        {
            // EOF while reading the handshake: the client disconnected during negotiation. Per the
            // B0-A closure classifications this is a clean disconnect, not a transport fault.
            outcome = "client-disconnect-during-handshake";
        }
        catch (BoltHandshakeException ex)
        {
            failed = true;
            outcome = $"handshake:{ex.GetType().Name}";
            diagnostics.Report(BoltTransportEventKind.BoltHandshakeFailed, connectionId, ex.GetType().Name);
        }
        catch (BoltMessageException ex)
        {
            // Defensive classification: under the accepted B3-B contract the session's payload
            // entry point owns decoding and answers malformed or unsupported messages itself
            // (B5-B-F01-R1); a codec fault escaping that boundary would still be a transport error.
            failed = true;
            outcome = $"codec:{ex.Category}";
        }
        catch (Exception ex)
        {
            failed = true;
            outcome = ex.GetType().Name;
        }
        finally
        {
            if (session is not null)
            {
                // The message loop has joined its worker and callbacks. A cursor's disposal can
                // itself block, so keep this pipeline registered while cleanup runs off the pool.
                if (session.HasActiveOperation)
                {
                    await BoltProviderDispatch.OnWorker(session.Dispose).ConfigureAwait(false);
                }
                else
                {
                    session.Dispose();
                }

                if (session.LastCleanupFailure is not null)
                {
                    diagnostics.Report(BoltTransportEventKind.ProviderLifecycleFailed, connectionId, "operation-dispose");
                }
            }

            // Connection accounting is reported exactly once per connection (the early returns
            // above must never double-report: active-count bookkeeping would drift).
            diagnostics.Report(
                failed ? BoltTransportEventKind.ConnectionFailed : BoltTransportEventKind.ConnectionCompleted,
                connectionId,
                outcome);

            // Preserve the accepted diagnostic-before-close ordering when no provider owns work.
            // The message loop can close earlier when it still has to join a provider.
            CloseTransport();
        }

        void CloseTransport()
        {
            if (transportClosed)
            {
                return;
            }

            transportClosed = true;
            try
            {
                try
                {
                    client.Dispose();
                }
                finally
                {
                    secureStream?.Dispose();
                }
            }
            catch (Exception)
            {
                // Socket/TLS disposal can race a force-close.
            }

            if (session is not null)
            {
                diagnostics.Report(BoltTransportEventKind.TransportClosed, connectionId, null);
            }
        }
    }

    private static async Task<(bool Failed, string Detail)?> RunMessageLoopAsync(
        BoltConnectionSession session,
        Stream stream,
        BoltTcpServerOptions options,
        BoltTransportDiagnostics diagnostics,
        string connectionId,
        TcpClient client,
        BoltPlaintextTerminalClose? plaintextClose,
        Action closeTransport,
        CancellationToken shutdownCancellationToken)
    {
        var codec = new BoltMessageCodec();
        var readAhead = new BoltConnectionReadAhead(stream, options, shutdownCancellationToken);
        BoltProviderDispatch? dispatch = null;

        try
        {
            while (!shutdownCancellationToken.IsCancellationRequested)
            {
                var message = await readAhead.ReadNextAsync().ConfigureAwait(false);
                if (message is null)
                {
                    return null;
                }

                BoltSessionResult result;
                if (IsControl(message, BoltMessageSignatures.Reset))
                {
                    result = await ResetAsync(message).ConfigureAwait(false);
                }
                else if (IsControl(message, BoltMessageSignatures.Goodbye))
                {
                    ReportProcessed(message, 0, BoltConnectionState.Defunct);
                    return null;
                }
                else if (MayExecuteProviderWork(message, session.State))
                {
                    dispatch = new BoltProviderDispatch(session, message);
                    while (!dispatch.Work.IsCompleted)
                    {
                        await Task.WhenAny(dispatch.Work, readAhead.ReadPending()).ConfigureAwait(false);
                        if (dispatch.Work.IsCompleted)
                        {
                            // Completion wins a tie. The read remains available in wire order.
                            break;
                        }

                        var next = await readAhead.TakePendingAsync().ConfigureAwait(false);
                        if (next is null)
                        {
                            return null;
                        }

                        if (IsControl(next, BoltMessageSignatures.Goodbye))
                        {
                            return null;
                        }

                        if (IsControl(next, BoltMessageSignatures.Reset))
                        {
                            var reset = await ResetAsync(next).ConfigureAwait(false);
                            await WriteInterruptedResetAsync(message, next, reset).ConfigureAwait(false);
                            if (reset.ShouldClose)
                            {
                                return (false, "reset-failed");
                            }
                            break;
                        }

                        if (!readAhead.TryBuffer(next))
                        {
                            return (true, "lookahead-capacity");
                        }
                    }

                    if (dispatch is null)
                    {
                        // A successful interrupt has already written both responses.
                        continue;
                    }
                    result = await FinishDispatchAsync(shutdownCancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Session owns all decoding and refusal classification. A terminal request
                    // can dispose a cursor too. Keep that path tracked off the transport pool.
                    if (session.HasActiveOperation)
                    {
                        dispatch = new BoltProviderDispatch(session, message);
                        result = await FinishDispatchAsync(shutdownCancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        result = session.ReceiveBytes(message);
                    }
                }

                if (plaintextClose is not null && result.PlaintextCloseEligible)
                {
                    await readAhead.StopAsync().ConfigureAwait(false);
                    var plaintext = (NetworkStream)stream;
                    return await plaintextClose.RunAsync(client, plaintext, connectionId, options.WriteTimeout,
                        (cancellation, pending) => WritePlaintextTerminalResponseAsync(
                            plaintext, codec, result.Responses, cancellation, pending),
                        () => ReportProcessed(message, result.Responses.Count, result.State),
                        shutdownCancellationToken).ConfigureAwait(false);
                }

                await WriteResponsesAsync(stream, codec, result.Responses, options.WriteTimeout, shutdownCancellationToken)
                    .ConfigureAwait(false);
                ReportProcessed(message, result.Responses.Count, result.State);
                if (result.ShouldClose)
                {
                    return null;
                }
            }
            return null;
        }
        finally
        {
            dispatch?.RequestCancellation();
            if (dispatch is not null || session.HasActiveOperation)
            {
                // Close the socket independently of an invocation or cursor that still owns
                // backend resources. Otherwise publish the terminal outcome before socket EOF.
                closeTransport();
            }

            try
            {
                await readAhead.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                if (dispatch is not null)
                {
                    // A wait timeout is a wire outcome. Observe the actual invocation and any
                    // callback, regardless of how long they take, before session disposal.
                    await FinishDispatchAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        async Task<BoltSessionResult> ResetAsync(byte[] reset)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(shutdownCancellationToken);
            budget.CancelAfter(options.ResetRecoveryTimeout);
            try
            {
                if (dispatch is not null)
                {
                    dispatch.RequestCancellation();
                    var interrupted = await FinishDispatchAsync(budget.Token).ConfigureAwait(false);
                    if (interrupted.ShouldClose)
                    {
                        return ResetFailed();
                    }
                }

                if (!session.HasActiveOperation)
                {
                    return session.ReceiveBytes(reset);
                }

                dispatch = new BoltProviderDispatch(session, reset);
                return await FinishDispatchAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!shutdownCancellationToken.IsCancellationRequested)
            {
                return ResetFailed();
            }
        }

        async Task<BoltSessionResult> FinishDispatchAsync(CancellationToken waitToken)
        {
            var current = dispatch!;
            BoltSessionResult result;
            try
            {
                result = await current.Work.WaitAsync(waitToken).ConfigureAwait(false);
            }
            catch when (current.Work.IsFaulted)
            {
                // When the worker itself faults, still observe any cancellation callback before
                // releasing the ownership. A mere wait timeout leaves this dispatch registered.
                await current.ObserveCancellationAsync(waitToken).ConfigureAwait(false);
                current.Dispose();
                dispatch = null;
                throw;
            }

            var cancellationSucceeded = await current.ObserveCancellationAsync(waitToken).ConfigureAwait(false);
            current.Dispose();
            dispatch = null;
            if (!cancellationSucceeded)
            {
                diagnostics.Report(BoltTransportEventKind.ProviderLifecycleFailed, connectionId, "cancellation-callback");
                return ResetFailed();
            }

            return result;
        }

        async Task WriteInterruptedResetAsync(byte[] work, byte[] reset, BoltSessionResult result)
        {
            var ignored = new List<byte[]>();
            var responses = new List<BoltResponse> { BoltProviderFailures.Interrupted() };
            while (readAhead.TryDequeue(out var queued))
            {
                responses.Add(IgnoredResponse.Instance);
                ignored.Add(queued);
            }
            responses.AddRange(result.Responses);
            await WriteResponsesAsync(stream, codec, responses, options.WriteTimeout, shutdownCancellationToken)
                .ConfigureAwait(false);
            ReportProcessed(work, 1, BoltConnectionState.Interrupted);
            foreach (var queued in ignored)
            {
                ReportProcessed(queued, 1, BoltConnectionState.Interrupted);
            }
            ReportProcessed(reset, result.Responses.Count, result.State);
        }

        void ReportProcessed(byte[] message, int responses, BoltConnectionState state) =>
            diagnostics.Report(BoltTransportEventKind.MessageProcessed, connectionId,
                $"sig={DescribePayloadSignature(message)} responses={responses} state={state}");
    }

    private static BoltSessionResult ResetFailed() =>
        BoltSessionResult.Single(BoltConnectionState.Defunct, BoltProviderFailures.ResetDidNotRetire(), shouldClose: true);

    private static bool IsControl(ReadOnlySpan<byte> payload, byte signature) =>
        payload.Length == 2 && payload[0] == 0xB0 && payload[1] == signature;

    private static bool MayExecuteProviderWork(ReadOnlySpan<byte> payload, BoltConnectionState state) =>
        payload.Length >= 2 && state switch
        {
            BoltConnectionState.Ready => payload[1] == BoltMessageSignatures.Run,
            BoltConnectionState.Streaming => payload[1] is BoltMessageSignatures.Pull or BoltMessageSignatures.Discard,
            _ => false,
        };

    private static async Task WriteResponsesAsync(
        Stream stream,
        BoltMessageCodec codec,
        IReadOnlyList<BoltResponse> responses,
        TimeSpan writeTimeout,
        CancellationToken shutdownCancellationToken)
    {
        if (responses.Count == 0)
        {
            // GOODBYE: no response is fabricated and nothing is written.
            return;
        }

        var buffer = FrameResponses(codec, responses);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCancellationToken);
        writeCts.CancelAfter(writeTimeout);
        var payload = buffer.WrittenSpan.ToArray();
        var written = 0;
        while (written < payload.Length)
        {
            // NetworkStream/SslStream on a blocking socket write the whole buffer; the loop
            // bounds repeated writes for partial-write robustness across stream types.
            await stream.WriteAsync(payload.AsMemory(written), writeCts.Token).ConfigureAwait(false);
            written = payload.Length;
        }

        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private static async Task WritePlaintextTerminalResponseAsync(
        NetworkStream stream,
        BoltMessageCodec codec,
        IReadOnlyList<BoltResponse> responses,
        CancellationToken cancellation,
        Action reportPendingWrite)
    {
        var payload = FrameResponses(codec, responses).WrittenMemory;
        var operation = stream.WriteAsync(payload, cancellation);
        if (!operation.IsCompleted)
            reportPendingWrite();
        await operation.ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private static ArrayBufferWriter<byte> FrameResponses(BoltMessageCodec codec, IReadOnlyList<BoltResponse> responses)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new BoltMessageWriter(buffer);
        foreach (var response in responses)
        {
            // B3-A owns response encoding; B2 owns chunk framing.
            writer.WriteMessage(codec.EncodeResponse(response));
        }
        return buffer;
    }

    /// <summary>
    /// Diagnostic-only peek at the message signature byte. A Bolt message payload is a PackStream
    /// structure whose tag byte identifies the message; decoding and validation remain owned by
    /// the B3-B session entry point, and this label is used only in the transport diagnostic event.
    /// </summary>
    private static string DescribePayloadSignature(ReadOnlySpan<byte> payload) =>
        payload.Length >= 2 && (payload[0] & 0xF0) == 0xB0
            ? $"0x{payload[1]:X2}"
            : "unknown";

    /// <summary>
    /// Clean client disconnects (EOF, connection reset, orderly socket closure) are completion,
    /// not transport faults.
    /// </summary>
    private static bool IsClientDisconnect(Exception exception) =>
        exception is IOException or SocketException or ObjectDisposedException;
}
