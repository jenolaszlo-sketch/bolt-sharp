# BoltSharp consumer remediation

The published `1.0.0-preview.2` source routes provider exceptions from preparation, field
acquisition and row access to one failure. Its transport calls the synchronous session entry
point before reading the next message. A provider that stalls there keeps the connection,
operation and cursor alive and prevents the reader from acting on RESET or peer EOF.

The consumer's binding `BOLTSHARP-BACKEND-GATES-01` requires classified failures, redaction,
optional cooperative cancellation, observable retirement, retained ownership and DISCARD drain
semantics. A terminal RESET failure is the bounded policy when a prior execution context cannot
retire safely. The consumer retains responsibility for native error translation, cancellation
capabilities and database-close guards.

## Provider failure contract

`BoltSharp.Sessions.BoltProviderFailureException` takes a `BoltProviderFailureKind` and an
optional inner exception for diagnostics at the provider. The category selects fixed Bolt 5.8
FAILURE metadata. The wire message and transport diagnostics carry no exception message, stack,
inner exception, native code, query text or credentials. Ordinary LOGON credential verification
retains its existing fail-closed policy for rejected credentials and verifier exceptions.

| Provider outcome | GQLSTATUS | Neo4j code | .NET driver 6.4.0 class | Retriable |
| --- | --- | --- | --- | --- |
| `InvalidQuery` | `42001` | `Neo.ClientError.Statement.SyntaxError` | `ClientException` | No |
| `ReadOnlyViolation` | `08N08` | `Neo.ClientError.General.ForbiddenOnReadOnlyDatabase` | `ClientException` | No |
| `Unsupported` | `51N31` | `Neo.ClientError.Statement.UnsupportedOperationError` | `ClientException` | No |
| `Unavailable` | `08N09` | `Neo.TransientError.General.DatabaseUnavailable` | `TransientException` | Yes |
| `Cancelled` | `25N14` | `Neo.ClientError.Transaction.Terminated` | `ClientException` | No |
| `Forbidden` | `42NFF` | `Neo.ClientError.Security.Forbidden` | `ForbiddenException` | No |
| `AuthenticationRequired` | `50N42` | `Neo.ClientError.Security.Unauthorized` | `AuthenticationException` | No |
| `Unexpected`, undefined category or an unclassified exception | `50N00` | `Neo.DatabaseError.General.UnknownError` | `DatabaseException` | No |
| Legacy `Prepare` returning null | `50N42` | `Neo.ClientError.Request.Invalid` | `ProtocolException` | No |
| Rejected LOGON, including a throwing verifier | `50N42` | `Neo.ClientError.Security.Unauthorized` | `AuthenticationException` | No |

Use `InvalidQuery` for statement syntax and `Unsupported` for a recognized operation that
the provider cannot offer. Use `Unavailable` only for failures the provider considers temporary,
including transient capacity pressure. A permanent internal failure uses `Unexpected`. A provider
explicitly chooses `Cancelled` for its own termination. A legacy `OperationCanceledException`
outside connection control retains the generic fallback.

The allowlist follows the documented server error categories and Bolt 5.8 FAILURE fields.
`ProviderFailureMappingTests` exercises exact driver class, wire code and GQLSTATUS, a
single auto-commit attempt, redaction and a successful follow-up in the same driver session.
The driver decides whether a physical connection can be pooled or should be replaced. BoltSharp
continues to make recoverable execution failures enter FAILED, ignore pending work in order,
and recover through RESET when operation cleanup succeeds. A pre-existing cursor retirement
failure still makes the connection terminal.
[Bolt request and summary messages](https://neo4j.com/docs/bolt/current/bolt/message/)
· [Neo4j error categories](https://neo4j.com/docs/status-codes/current/errors/)
· [Neo4j server error codes](https://neo4j.com/docs/status-codes/current/errors/all-errors/)
· [Neo4j GQL status codes](https://neo4j.com/docs/status-codes/current/errors/gql-errors/)
· [Official .NET driver 6.4.0 exception factory](https://github.com/neo4j/neo4j-dotnet-driver/blob/4ed413b01906c5d1682c62a3ee3c982cb28f99cd/Neo4j.Driver/Neo4j.Driver/Internal/ExceptionHandling/Neo4jExceptionFactory.cs)

## Transport and session ownership

The read and write continuations run independently of one provider-capable session dispatch.
Each dispatch has exclusive access to the session. The transport can receive complete framed
messages while the call runs and requests cancellation through the dispatch's token source. A
single writer publishes responses. The transport gives an already-observed worker completion
precedence if both completion and read are ready to observe. Once an interrupt wins, the
transport suppresses the former dispatch's buffered results and never applies them to a later
logical context.

| Event | Wire outcome and resource state |
| --- | --- |
| Normal execution completes before interrupt | Publish its ordered summary and any buffered records. Process a pending RESET in wire order. |
| Valid RESET arrives during active RUN, PULL or DISCARD | Signal cancellation and fence that dispatch. The wire sequence is interrupted work `FAILURE` (`25N14`, `Neo.ClientError.Transaction.Terminated`), one `IGNORED` per intervening buffered message, then the RESET summary. |
| Prior call, callbacks and operation cleanup finish within the RESET budget | The RESET summary is SUCCESS and the connection can enter READY. |
| The RESET budget expires while the prior owner or cleanup is still active | The RESET summary is FAILURE (`2DN03`, `Neo.DatabaseError.Transaction.TransactionTerminationFailed`) followed by connection closure. Socket closure and logical invalidation precede eventual backend retirement. |
| RESET arrives with an idle result handle | Retire the cursor in a worker before responding. An exceeded recovery budget closes the connection with FAILURE while retaining the cleanup owner. A throwing Dispose preserves the existing fail-closed provider error. |
| A subsequent RESET arrives | It is processed in wire order after successful recovery. A failed RESET terminates that connection. |
| Peer EOF, write or framed-read fault, GOODBYE or listener stop ends the socket | Close transport and request cancellation of any active invocation. GOODBYE sends no summary. Join the provider call and callbacks, then dispose any outstanding operation before releasing admission. |
| A cancellation callback throws | Observe the exception, report a sanitized lifecycle failure and fail closed. |
| Provider call continues after transport close | Keep its session, operation and connection admission until the call and cleanup return. Observe any late exception and discard the stale result. |
| Shutdown budget expires with a tracked owner | The shutdown result is `Incomplete`. Repeated calls observe the same shutdown attempt. Connection accounting continues to reflect eventual retirement. |

Bolt defines RESET as a jump-ahead interrupt and specifies a terminal outcome when RESET fails.
`25N14` reports interruption of the logical request and conveys that its results are unavailable.
The separate RESET failure signals that the connection could not safely recover. `2DN03`
describes the failed termination or recovery attempt. A blocked worker retains the underlying
operation even after these summaries. [Bolt RESET and GOODBYE](https://neo4j.com/docs/bolt/current/bolt/message/#messages-reset)
· [Bolt v5.1+ message state transitions](https://neo4j.com/docs/bolt/current/appendix/version-5/)
· [Bolt server states](https://neo4j.com/docs/bolt/current/bolt/server-state/)

## Compatibility and resource limits

- Existing `IBoltOperationProvider`, `IBoltOperation` and synchronous `BoltConnectionSession`
  members retain their signatures and ownership rules. Direct session users still provide
  exclusive access and call the existing synchronous methods. An async adapter that already
  bridges the synchronous interface can continue using that interface.
- `IBoltCancellableOperationProvider.Prepare(run, token)` and
  `IBoltCancellableOperation.ReadRow(token)` are independent opt-ins. TCP/TLS selects an overload
  when the relevant object implements the capability. A cursor can opt in separately from
  preparation. The synchronous return or throw proves the call has ended. A returned cursor
  transfers ownership before the session checks cancellation or reads field metadata.
- A token requests cancellation. A callback can signal a thread-safe cancellation primitive
  across threads. Callback registrations belong to the call. Providers must unregister before
  returning and keep callbacks out of cursor and database ownership and any wait for the
  original invocation. Native work can outlast cancellation indefinitely. The session and
  listener continue to retain its owner. Field access and cursor disposal retain their
  synchronous signatures and are subject to the same retirement boundary.
- Each admitted connection has at most one in-flight session dispatch, one in-flight
  cancellation task and one pending framed read. The listener can admit at most
  `MaxConnections`, including closed sockets with retiring providers. Potentially blocking
  calls and cancellation callbacks run on bounded dedicated dispatches off the transport pool.
  This count bounds BoltSharp's simultaneously live dispatches and advances on observed
  completion. Provider-created work and native allocations follow the provider's own contract.
- During active work, framed lookahead retains up to 64 queued requests and at most
  `FramingLimits.MaxMessageSize` total queued payload bytes. One active request and a pending
  read have their own per-message ceilings. Framing scratch buffers, encoded response buffers
  and provider results add memory. Lookahead overflow closes the connection and uses the same
  tracked cleanup path. DISCARD continues to read and dispose through the cursor.
- `ResetRecoveryTimeout` defaults to 250 ms and bounds the recovery wait after the full RESET
  frame is observed. Wire writes retain their configured `WriteTimeout` and a peer or listener
  can close the transport first. Idle `MessageReadTimeout` applies when waiting for the next
  dispatch. A speculative read during provider work is separate.
- TLS framing uses the same control pump following authentication. The TLS handshake retains
  its existing timeout and cancellation. Existing credential verifiers and provider factories
  run during connection setup and should return promptly. Provider instances shared across
  sessions require thread-safe independent operations and their own backend admission. The
  transport cap applies per listener. Hosts with multiple listeners or backend instances must
  account for aggregate memory, connections and native resources.
- `Dispose` is attempted once under exclusive session ownership. An exception is an observed
  failed attempt and has its own sanitized diagnostic. The connection fails closed. Provider
  close guards remain responsible for native ownership that the provider could not release or
  report through that call.
- For negotiated sessions, `TransportClosed` distinguishes socket closure from `ConnectionCompleted` or
  `ConnectionFailed`. Connection completion is accounted after the tracked dispatch and
  cleanup have returned. `ProviderLifecycleFailed` reports cancellation or operation-dispose
  exceptions without exposing diagnostics supplied by provider code.

## Concurrency campaign deadlines

The transport campaign gates the provider at Prepare, ReadRow, the cancellation callback, or
Dispose and waits for explicit entry before sending control messages. It holds the release gate
until after assertions on the wire response, cursor disposal and registered connections. A
per-read and per-write five-second test timeout and five-second barrier watchdog keep a
regression from hanging the test runner. The failure scenarios use 150 ms for the server RESET
recovery budget and 200 ms for the bounded repeated-stop scenario. Cooperative and normal
completion races use a two-second recovery budget. Timing checks use the wire and the still-held
gate as evidence of responsiveness. The broader watchdog allows test-host scheduling variance.
The completion race is repeated 16 times, with response order and successful subsequent work
asserted in every attempt.
