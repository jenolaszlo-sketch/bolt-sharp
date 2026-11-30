using System.Buffers;
using System.Net.Sockets;
using BoltSharp.Framing;
using BoltSharp.Messages;
using BoltSharp.PackStream;
using BoltSharp.Sessions;
using BoltSharp.Transport;
using Neo4j.Driver;

var deadline = TimeSpan.FromSeconds(10);
var provider = new Provider();
await using var server = BoltTcpServer.Create(new BoltTcpServerOptions
{
    CredentialVerifier = new Verifier(),
    OperationProviderFactory = () => provider,
    ShutdownTimeout = TimeSpan.FromMilliseconds(300),
});
await server.StartAsync();

var address = $"bolt://{server.BoundEndPoint}";
await using (var driver = GraphDatabase.Driver(address, AuthTokens.Basic("probe", "probe")))
{
    foreach (var query in new[] { "invalid", "read-only" })
    {
        await using var session = driver.AsyncSession();
        try
        {
            var cursor = await session.RunAsync(query).WaitAsync(deadline);
            await cursor.ConsumeAsync().WaitAsync(deadline);
            throw new InvalidOperationException("A deliberately failed query succeeded");
        }
        catch (Neo4jException error)
        {
            Console.WriteLine($"BOLT-01 provider={query}, driver={error.GetType().Name}, code={error.Code}, gql={error.GqlStatus}, retryable={error.IsRetriable}");
            Require(error.Code == "Neo.DatabaseError.General.UnknownError" && error.GqlStatus == "50N00"
                && !error.IsRetriable && !error.Message.Contains("private"), "expected collapsed, redacted failure");
        }

        var recovered = await session.RunAsync("ok").WaitAsync(deadline);
        Require(await recovered.FetchAsync().WaitAsync(deadline) && recovered.Current[0].As<long>() == 42, "expected official-driver recovery");
        await recovered.ConsumeAsync().WaitAsync(deadline);
        Console.WriteLine("BOLT-01 same official-driver session completed a follow-up query");
    }
}

foreach (var probe in new[] { "RESET", "disconnect", "shutdown" })
{
    var gate = provider.EnqueueStall();
    using var client = new TcpClient();
    await client.ConnectAsync(server.BoundEndPoint!).WaitAsync(deadline);
    using var stream = client.GetStream();
    var reader = new BoltMessageReader(stream);
    var codec = new BoltMessageCodec();
    await stream.WriteAsync(Convert.FromHexString("6060B01700000805000000000000000000000000"));
    var version = new byte[4];
    await stream.ReadExactlyAsync(version).AsTask().WaitAsync(deadline);
    Require(Convert.ToHexString(version) == "00000805", "expected Bolt 5.8");
    async Task Send(byte signature, params PackStreamValue?[] fields)
    {
        var payload = new ArrayBufferWriter<byte>();
        new PackStreamWriter(payload).WriteStructure(signature, fields);
        var buffer = new ArrayBufferWriter<byte>();
        new BoltMessageWriter(buffer).WriteMessage(payload.WrittenSpan);
        await stream.WriteAsync(buffer.WrittenMemory);
    }
    async Task<BoltResponse?> Read()
    {
        var bytes = await reader.ReadMessageAsync();
        return bytes is null ? null : codec.DecodeResponse(bytes);
    }
    await Send(0x01, new PackStreamMap([
        new("user_agent", new PackStreamString("published-baseline-probe")),
        new("bolt_agent", Map(("product", "baseline-probe/1"))),
    ]));
    Require(await Read().WaitAsync(deadline) is SuccessResponse, "HELLO");
    await Send(0x6A, Map(("scheme", "basic"), ("principal", "probe"), ("credentials", "probe")));
    Require(await Read().WaitAsync(deadline) is SuccessResponse, "LOGON");
    await Send(0x10, new PackStreamString("stall"), new PackStreamMap([]), new PackStreamMap([]));
    Require(await Read().WaitAsync(deadline) is SuccessResponse, "RUN");
    await Send(0x3F, new PackStreamMap([new("n", new PackStreamInteger(1))]));
    await gate.Entered.Task.WaitAsync(deadline);
    try
    {
        if (probe == "RESET")
        {
            await Send(0x0F);
            var response = Read();
            try
            {
                await response.WaitAsync(TimeSpan.FromMilliseconds(250));
                throw new InvalidOperationException("Baseline responded while the synchronous provider was held");
            }
            catch (TimeoutException)
            {
                Require(gate.DisposeCount == 0 && !gate.Retired.Task.IsCompleted, "provider still owns cursor");
                Console.WriteLine("BOLT-02 RESET no wire response at the 250 ms observation deadline while ReadRow was held");
            }
            gate.Release.TrySetResult();
            Require(await response.WaitAsync(deadline) is RecordResponse, "late in-flight record first");
            Require(await Read().WaitAsync(deadline) is SuccessResponse, "late in-flight summary second");
            Require(await Read().WaitAsync(deadline) is SuccessResponse, "RESET success third");
            Console.WriteLine("BOLT-02 provider release publishes its result before queued RESET succeeds");
        }
        else if (probe == "disconnect")
        {
            client.Close();
            Require(server.Diagnostics.ConnectionsActive == 1 && gate.DisposeCount == 0,
                "closed peer still owns server admission and provider cursor");
            Console.WriteLine("BOLT-02 peer closure leaves server admission and provider cursor active while ReadRow is held");
        }
        else
        {
            await server.StopAsync().WaitAsync(deadline);
            Require(server.ShutdownOutcome == BoltShutdownOutcome.Incomplete
                && server.Diagnostics.ConnectionsActive == 1 && gate.DisposeCount == 0,
                "bounded stop is incomplete with active cursor");
            Console.WriteLine($"BOLT-02 shutdown={server.ShutdownOutcome}, active={server.Diagnostics.ConnectionsActive}, provider_dispose_count={gate.DisposeCount}");
            try
            {
                Require(await Read().WaitAsync(deadline) is null, "shutdown closed transport before retirement");
            }
            catch (IOException)
            {
                Console.WriteLine("BOLT-02 shutdown aborted the transport before retirement");
            }
        }
    }
    finally
    {
        gate.Release.TrySetResult();
        await gate.Retired.Task.WaitAsync(deadline);
    }
    Require(gate.DisposeCount == 1, "exactly-once cursor disposal");
    client.Close();
    await WaitForConnectionRetirement();
    Console.WriteLine($"BOLT-02 {probe} after release: provider_dispose_count={gate.DisposeCount}, active={server.Diagnostics.ConnectionsActive}");
}

async Task WaitForConnectionRetirement()
{
    using var timeout = new CancellationTokenSource(deadline);
    while (server.Diagnostics.ConnectionsActive != 0)
        await Task.Delay(10, timeout.Token);
}

static void Require(bool condition, string detail)
{
    if (!condition)
        throw new InvalidOperationException(detail);
}

static PackStreamMap Map(params (string Key, string Value)[] fields) =>
    new(fields.Select(field => new KeyValuePair<string, PackStreamValue?>(
        field.Key, new PackStreamString(field.Value))).ToArray());

sealed class Verifier : IBoltCredentialVerifier
{
    public bool Verify(LogonRequest request) => true;
}

sealed class Provider : IBoltOperationProvider
{
    private readonly Queue<Stall> _stalls = new();

    public Stall EnqueueStall()
    {
        var stall = new Stall();
        lock (_stalls)
            _stalls.Enqueue(stall);
        return stall;
    }

    public IBoltOperation Prepare(RunRequest run)
    {
        if (run.Query == "invalid")
            throw new FormatException("private invalid query details");
        if (run.Query == "read-only")
            throw new UnauthorizedAccessException("private read-only details");
        if (run.Query != "stall")
            return new Cursor(null);
        lock (_stalls)
            return new Cursor(_stalls.Dequeue());
    }
}

sealed class Stall
{
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int DisposeCount;
}

sealed class Cursor(Stall? stall) : IBoltOperation
{
    private bool _done;
    public IReadOnlyList<string> Fields => ["answer"];

    public IReadOnlyList<PackStreamValue?>? ReadRow()
    {
        if (_done)
            return null;
        _done = true;
        if (stall is not null)
        {
            stall.Entered.TrySetResult();
            stall.Release.Task.GetAwaiter().GetResult();
        }
        return [new PackStreamInteger(42)];
    }

    public void Dispose()
    {
        if (stall is null)
            return;
        Interlocked.Increment(ref stall.DisposeCount);
        stall.Retired.TrySetResult();
    }
}
