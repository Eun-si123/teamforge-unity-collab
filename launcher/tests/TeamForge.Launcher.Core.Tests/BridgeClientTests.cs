using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TeamForge.Launcher.Core;

internal static class BridgeClientTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    // A test-only converter writes the actual UTF-8 Hangul bytes without the
    // default serializer's ASCII escaping. Production serialization is unchanged.
    [JsonConverter(typeof(RawUnicodeStringConverter))]
    public sealed class RawUnicodeString
    {
        public RawUnicodeString(string value) { Value = value; }
        public string Value { get; }
    }

    public sealed class RawUnicodeStringConverter : JsonConverter<RawUnicodeString>
    {
        public override RawUnicodeString Read(ref Utf8JsonReader reader, Type typeToConvert,
            JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, RawUnicodeString value,
            JsonSerializerOptions options)
        {
            writer.WriteRawValue(JsonSerializer.Serialize(value.Value, new JsonSerializerOptions
            { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
    }

    // This child only handles synthetic protocol frames; it never loads a
    // packaged runtime, project, invite, access code, or persistent user state.
    public static async Task<int> RunChildAsync(string mode)
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            if (mode == "guest-limit" && Encoding.UTF8.GetByteCount(line) > 1_048_576)
            {
                Console.WriteLine("{\"id\":\"\",\"event\":\"error\",\"error\":{\"code\":\"invalid_guest_request\"}}");
                continue;
            }
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "shutdown") return 0;
            if (type == "hold" || type == "inspect" && mode == "hold-inspect") continue;
            if (type == "reject")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = root.GetProperty("id").GetString(), @event = "error",
                    error = new { code = "public_request_rejected", message = "Public fixture rejection." },
                }));
                continue;
            }
            if (type == "trigger")
            {
                if (mode == "exit") return 0;
                var output = Console.OpenStandardOutput();
                var response = "{\"id\":\"" + root.GetProperty("id").GetString() +
                    "\",\"event\":\"complete\",\"result\":{\"text\":\"";
                const string suffix = "\"}}";
                if (mode == "invalid-utf8")
                {
                    await output.WriteAsync(Encoding.UTF8.GetBytes(response));
                    await output.WriteAsync(new byte[] { 0xff });
                    await output.WriteAsync(Encoding.UTF8.GetBytes(suffix + "\n"));
                    await output.FlushAsync();
                    continue;
                }
                if (mode == "unterminated-unicode")
                {
                    var oversized = new string('가', BridgeClient.MaximumBridgeFrameBytes / 3 + 1);
                    await output.WriteAsync(Encoding.UTF8.GetBytes(response + oversized));
                    await output.FlushAsync();
                    continue;
                }
                if (mode == "exact-limit")
                {
                    var allowed = BridgeClient.MaximumBridgeFrameBytes - Encoding.UTF8.GetByteCount(response + suffix);
                    var exact = new string('가', allowed / 3) + new string('x', allowed % 3);
                    await output.WriteAsync(Encoding.UTF8.GetBytes(response + exact + suffix + "\r"));
                    await output.FlushAsync();
                    await output.WriteAsync(new byte[] { (byte)'\n' });
                    await output.FlushAsync();
                    continue;
                }
                if (mode == "stderr-burst")
                {
                    var errorOutput = Console.OpenStandardError();
                    var privateLine = Encoding.UTF8.GetBytes(new string('x', 16_384));
                    for (var index = 0; index < 80; index++) await errorOutput.WriteAsync(privateLine);
                    await errorOutput.WriteAsync(Encoding.UTF8.GetBytes("\nfirst fixture line\nsecond fixture line\n"));
                    await errorOutput.FlushAsync();
                }
                else
                {
                    Console.WriteLine(mode == "oversized" ? new string('x', 1024 * 1024 + 1) : "{public malformed frame");
                    Console.Out.Flush();
                    continue;
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                id = root.GetProperty("id").GetString(),
                @event = "complete", result = new { publicFixture = true },
            }));
        }
        return 0;
    }

    public static async Task HealthyAsync()
    {
        await using var fixture = new Fixture("healthy");
        for (var index = 0; index < 2; index++)
        {
            using var timeout = new CancellationTokenSource(Deadline);
            var result = await fixture.Bridge.SendRequestAsync("health", cancellationToken: timeout.Token);
            Require(result.GetProperty("publicFixture").GetBoolean(), "Healthy bridge result was not delivered.");
        }
        Require(PendingCount(fixture.Bridge) == 0, "Healthy requests left pending entries.");
        using var rejectionTimeout = new CancellationTokenSource(Deadline);
        var rejection = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("reject", cancellationToken: rejectionTimeout.Token));
        Require(rejection.Code == "public_request_rejected", "Ordinary request error was not preserved.");
        using var recoveryTimeout = new CancellationTokenSource(Deadline);
        await fixture.Bridge.SendRequestAsync("health", cancellationToken: recoveryTimeout.Token);
        await fixture.Bridge.DisposeAsync();
        var shutdown = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health"));
        Require(shutdown.Code == "runtime_shutdown", "Disposed clients must retain shutdown semantics.");
    }

    public static async Task RequestFrameBudgetAsync()
    {
        await using var fixture = new Fixture("guest-limit");
        var values = new Dictionary<string, object?>
        {
            ["invite"] = "",
            ["managedRoot"] = "m",
            ["stateRoot"] = "s",
        };
        var template = new Dictionary<string, object?>
        {
            ["id"] = new string('0', 32),
            ["type"] = "inspect",
            ["invite"] = "",
            ["managedRoot"] = "m",
            ["stateRoot"] = "s",
        };
        var remaining = 1_048_576 - Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(template));
        Require(remaining > 0, "Invalid synthetic Guest frame budget.");
        values["invite"] = new string('x', remaining);
        using (var timeout = new CancellationTokenSource(Deadline))
        {
            var exact = await fixture.Bridge.SendRequestAsync("inspect", values, timeout.Token);
            Require(exact.GetProperty("publicFixture").GetBoolean(), "Exactly 1 MiB must remain valid.");
        }

        values["invite"] = new string('x', remaining + 1);
        var over = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("inspect", values));
        Require(over.Code == "invalid_guest_request", "Oversized Guest request must fail before write.");
        Require(PendingCount(fixture.Bridge) == 0, "Oversized request left a pending entry.");
        values["invite"] = new string('가', 200_000);
        var unicode = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("inspect", values));
        Require(unicode.Code == "invalid_guest_request", "Serialized Unicode request must use UTF-8 frame bytes.");
        Require(PendingCount(fixture.Bridge) == 0, "Unicode rejection left a pending entry.");

        // The default encoder escapes Hangul as ASCII. Explicitly exercise a
        // test-only raw-Unicode JSON value to prove UTF-8 byte, not char, limits.
        var raw = new RawUnicodeString(new string('가', 350_000));
        var rawJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["invite"] = raw });
        Require(rawJson.Length < 1_048_576, "Raw Unicode fixture is not below the character limit.");
        Require(Encoding.UTF8.GetByteCount(rawJson) > 1_048_576,
            "Raw Unicode fixture must exceed the UTF-8 byte limit.");
        values["invite"] = raw;
        var rawFailure = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("inspect", values));
        Require(rawFailure.Code == "invalid_guest_request", "Raw multi-byte Unicode must be rejected before write.");
        Require(PendingCount(fixture.Bridge) == 0, "Raw Unicode rejection left a pending entry.");

        using var recoveryTimeout = new CancellationTokenSource(Deadline);
        await fixture.Bridge.SendRequestAsync("health", cancellationToken: recoveryTimeout.Token);
    }

    public static Task MalformedAsync() => BrokenReaderAsync("malformed");
    public static Task OversizedAsync() => BrokenReaderAsync("oversized");
    public static Task UnterminatedUnicodeAsync() => BrokenReaderAsync("unterminated-unicode", "1 MiB UTF-8 frame limit");
    public static Task InvalidUtf8Async() => BrokenReaderAsync("invalid-utf8", "invalid UTF-8");

    public static async Task ExactResponseBudgetAsync()
    {
        await using var fixture = new Fixture("exact-limit");
        using var timeout = new CancellationTokenSource(Deadline);
        var result = await fixture.Bridge.SendRequestAsync("trigger", cancellationToken: timeout.Token);
        var value = result.GetProperty("text").GetString()!;
        Require(value.StartsWith('가') && Encoding.UTF8.GetByteCount(value) > 1_048_000,
            "The exact-size multibyte frame was not delivered.");
        var next = await fixture.Bridge.SendRequestAsync("health", cancellationToken: timeout.Token);
        Require(next.GetProperty("publicFixture").GetBoolean(), "A frame after an exact-limit response was lost.");
    }

    public static async Task StderrBurstAsync()
    {
        await using var fixture = new Fixture("stderr-burst");
        using var timeout = new CancellationTokenSource(Deadline);
        var notification = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        fixture.Bridge.DiagnosticReceived += (_, diagnostic) =>
        {
            Interlocked.Increment(ref count);
            notification.TrySetResult(diagnostic);
        };
        for (var index = 0; index < 2; index++)
        {
            var result = await fixture.Bridge.SendRequestAsync("trigger", cancellationToken: timeout.Token);
            Require(result.GetProperty("publicFixture").GetBoolean(), "A private stderr burst blocked response delivery.");
        }
        Require(await notification.Task.WaitAsync(Deadline) == "runtime_stderr", "The stderr notice exposed private child output.");
        Require(Volatile.Read(ref count) == 1, "Repeated child diagnostics were sent to the UI.");
    }

    public static async Task EofAsync()
    {
        foreach (var partial in new[] { false, true })
        {
            await using var fixture = new Fixture("healthy", controlledOutput: true);
            using var timeout = new CancellationTokenSource(Deadline);
            var request = fixture.Bridge.SendRequestAsync("hold", cancellationToken: timeout.Token);
            Require(PendingCount(fixture.Bridge) == 1, "EOF fixture did not register its request.");
            if (partial) await fixture.WriteOutputAsync("{\"event\":\"complete\"}", timeout.Token);
            fixture.CloseOutput();
            var failure = await ExpectBridgeFailureAsync(request);
            Require(failure.Code == "runtime_protocol_error", "Unexpected stdout EOF must fail the pending request.");
            if (partial)
                Require(failure.AdvancedDetail.Contains("middle of a frame", StringComparison.Ordinal),
                    "An unterminated frame reached JSON dispatch.");
            Require(!fixture.Process.HasExited, "The EOF test must not rely on process exit.");
            using var retryTimeout = new CancellationTokenSource(Deadline);
            var retry = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health", cancellationToken: retryTimeout.Token));
            Require(retry.Code == failure.Code, "EOF must preserve the failure for subsequent requests.");
            Require(PendingCount(fixture.Bridge) == 0, "EOF left a pending request.");
        }
    }

    private static async Task BrokenReaderAsync(string mode, string? detail = null)
    {
        await using var fixture = new Fixture(mode);
        using var timeout = new CancellationTokenSource(Deadline);
        var failure = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("trigger", cancellationToken: timeout.Token));
        Require(failure.Code == "runtime_protocol_error", "A dead stdout reader must report a stable protocol failure.");
        if (detail is not null)
            Require(failure.AdvancedDetail.Contains(detail, StringComparison.Ordinal), "The local frame failure detail was lost.");
        Require(!fixture.Process.HasExited, "The fixture must stay alive after its stdout fails.");
        using var retryTimeout = new CancellationTokenSource(Deadline);
        var retryFailure = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health", cancellationToken: retryTimeout.Token));
        Require(retryFailure.Code == failure.Code, "A subsequent request must preserve the terminal failure category.");
        Require(PendingCount(fixture.Bridge) == 0, "Terminal bridge failure left a pending request.");
        Require(!fixture.Process.HasExited, "Terminal rejection must not depend on process exit.");
    }

    public static async Task ExitedAsync()
    {
        await using var fixture = new Fixture("exit");
        using var timeout = new CancellationTokenSource(Deadline);
        var failure = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("trigger", cancellationToken: timeout.Token));
        await fixture.Process.WaitForExitAsync().WaitAsync(Deadline);
        // EOF and the process observer can race. The first failure remains the
        // stable reason, whichever of those signals arrives first.
        Require(failure.Code is "runtime_exited" or "runtime_protocol_error", "Exited runtime had no stable failure category.");
        using var retryTimeout = new CancellationTokenSource(Deadline);
        var retryFailure = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health", cancellationToken: retryTimeout.Token));
        Require(retryFailure.Code == failure.Code, "Requests after exit lost the terminal failure category.");
        Require(PendingCount(fixture.Bridge) == 0, "Process exit left a pending request.");
    }

    public static async Task QueuedWriterAsync()
    {
        await using var fixture = new Fixture("malformed");
        var writeLock = (SemaphoreSlim)typeof(BridgeClient).GetField("_writeLock", PrivateInstance)!.GetValue(fixture.Bridge)!;
        await writeLock.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(Deadline);
            var request = fixture.Bridge.SendRequestAsync("health", cancellationToken: timeout.Token);
            Require(PendingCount(fixture.Bridge) == 1, "Synthetic writer did not queue before failure.");
            // Test-only bypass of the held writer sends the child's failure frame.
            // The request must settle before this test releases the semaphore.
            await fixture.Process.StandardInput.WriteLineAsync("{\"id\":\"public-trigger\",\"type\":\"trigger\"}");
            await fixture.Process.StandardInput.FlushAsync();
            var failure = await ExpectBridgeFailureAsync(request);
            Require(failure.Code == "runtime_protocol_error", "Queued writer did not receive the terminal failure.");
            Require(PendingCount(fixture.Bridge) == 0, "Queued writer left a pending entry.");
        }
        finally { writeLock.Release(); }
    }

    public static async Task CallerCancellationAsync()
    {
        await using var fixture = new Fixture("hold-inspect");
        foreach (var finishStartedFrame in new[] { false, true })
        foreach (var queued in new[] { false, true })
        {
            var writeLock = WriteLock(fixture.Bridge);
            if (queued) await writeLock.WaitAsync();
            try
            {
                using var cancellation = new CancellationTokenSource();
                var request = fixture.Bridge.SendRequestAsync("inspect", cancellationToken: cancellation.Token,
                    finishStartedFrameOnCancellation: finishStartedFrame);
                Require(PendingCount(fixture.Bridge) == 1, "Cancellation fixture did not register its request.");
                // Pending registration alone does not mean the frame was sent.
                // Acquire the gate after the writer to prove WriteLine/Flush finished.
                if (!queued)
                {
                    Require(await writeLock.WaitAsync(Deadline), "Response-only fixture did not finish writing.");
                    writeLock.Release();
                    Require(PendingCount(fixture.Bridge) == 1, "Response-only fixture unexpectedly completed.");
                }
                cancellation.Cancel();
                try
                {
                    await request.WaitAsync(Deadline);
                    throw new InvalidOperationException("Caller cancellation was ignored.");
                }
                catch (OperationCanceledException exception)
                {
                    Require(exception.CancellationToken == cancellation.Token, "Caller cancellation lost its token.");
                }
                Require(PendingCount(fixture.Bridge) == 0, "Caller cancellation left a pending request.");
            }
            finally { if (queued) writeLock.Release(); }
            using var timeout = new CancellationTokenSource(Deadline);
            await fixture.Bridge.SendRequestAsync("health", cancellationToken: timeout.Token);
        }
    }

    private sealed class InterruptedInput(bool blockFlush) : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => Writes++;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Writes++;
            if (!blockFlush)
            {
                await InterruptOnCancellationAsync(token);
            }
        }
        public override async Task FlushAsync(CancellationToken token)
        {
            if (blockFlush)
            {
                await InterruptOnCancellationAsync(token);
            }
        }

        private async Task InterruptOnCancellationAsync(CancellationToken token)
        {
            // Exercise inline write/flush cancellation, which may finish before
            // the request's own cancellation registration is invoked.
            var interrupted = new TaskCompletionSource();
            using var registration = token.Register(() => interrupted.TrySetCanceled(token));
            Entered.TrySetResult();
            await interrupted.Task;
        }
    }

    public static async Task InterruptedFrameAsync()
    {
        foreach (var blockFlush in new[] { false, true })
        {
            using var input = new InterruptedInput(blockFlush);
            await using var fixture = new Fixture("healthy", controlledInput: input);
            using var cancellation = new CancellationTokenSource();
            using var queuedTimeout = new CancellationTokenSource(Deadline);
            var active = fixture.Bridge.SendRequestAsync("inspect",
                new Dictionary<string, object?> { ["fixture"] = new string('x', 65536) }, cancellation.Token);
            await input.Entered.Task.WaitAsync(Deadline);
            var queued = fixture.Bridge.SendRequestAsync("health", cancellationToken: queuedTimeout.Token);
            cancellation.Cancel();
            try
            {
                await active.WaitAsync(Deadline);
                throw new InvalidOperationException("Interrupted request unexpectedly succeeded.");
            }
            catch (OperationCanceledException exception)
            {
                Require(exception.CancellationToken == cancellation.Token, "Caller cancellation lost its token.");
            }
            var failure = await ExpectBridgeFailureAsync(queued);
            Require(failure.Code == "runtime_protocol_error", "Queued writer must observe interrupted transport failure.");
            var writes = input.Writes;
            var retry = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health"));
            Require(retry.Code == failure.Code && input.Writes == writes, "Retired transport accepted another frame.");
            Require(PendingCount(fixture.Bridge) == 0, "Interrupted frame left pending requests.");
            await fixture.Bridge.DisposeAsync().AsTask().WaitAsync(Deadline);
            Require(input.Writes == writes, "Shutdown appended a frame to an uncertain stream.");
        }
    }

    public static async Task PipeBackpressureCancellationAsync()
    {
        // Use an actual bounded, asynchronous OS pipe, not a Stream that
        // cooperatively simulates cancellation. Keep the reader under test control.
        var name = "teamforge-test-" + Guid.NewGuid().ToString("N");
        using var readEnd = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        using var writeEnd = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        using var deadline = new CancellationTokenSource(Deadline + Deadline);
        var connected = readEnd.WaitForConnectionAsync(deadline.Token);
        await writeEnd.ConnectAsync(deadline.Token);
        await connected;
        await using var fixture = new Fixture("healthy", controlledInput: writeEnd);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var active = fixture.Bridge.SendRequestAsync("inspect",
            new Dictionary<string, object?> { ["fixture"] = new string('x', 512 * 1024) }, cancellation.Token);
        try
        {
            var prefix = new byte[512];
            Require(await readEnd.ReadAsync(prefix, deadline.Token) > 0, "No frame bytes reached the OS pipe.");
            // Intentionally stop draining. The gate must still be held by the
            // unfinished frame, rather than an operation waiting for a reply.
            Require(WriteLock(fixture.Bridge).CurrentCount == 0, "The fixture did not reach pipe backpressure.");
            var queued = fixture.Bridge.SendRequestAsync("health", cancellationToken: deadline.Token);
            cancellation.Cancel();
            try
            {
                await active.WaitAsync(Deadline);
                throw new InvalidOperationException("Interrupted pipe request unexpectedly succeeded.");
            }
            catch (OperationCanceledException exception)
            {
                Require(exception.CancellationToken == cancellation.Token, "Caller cancellation lost its token.");
            }
            var failure = await ExpectBridgeFailureAsync(queued);
            Require(failure.Code == "runtime_protocol_error", "An interrupted OS write must retire the transport.");
            var retry = await ExpectBridgeFailureAsync(fixture.Bridge.SendRequestAsync("health"));
            Require(retry.Code == failure.Code && PendingCount(fixture.Bridge) == 0,
                "A retired OS pipe must reject later writes and retire all requests.");
        }
        finally
        {
            // Release the OS handle before teardown, including assertion failure.
            // Bridge must not attempt a graceful frame on the retired transport.
            readEnd.Dispose();
        }
    }

    public static async Task CancelReadOnlyInspectionDuringFrameAsync()
    {
        var name = "teamforge-test-" + Guid.NewGuid().ToString("N");
        using var readEnd = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        using var writeEnd = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        using var deadline = new CancellationTokenSource(Deadline + Deadline);
        var connected = readEnd.WaitForConnectionAsync(deadline.Token);
        await writeEnd.ConnectAsync(deadline.Token);
        await connected;
        await using var fixture = new Fixture("healthy", controlledOutput: true, controlledInput: writeEnd);
        using var reader = new StreamReader(readEnd);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var payload = new string('x', 512 * 1024);
        var inspecting = fixture.Bridge.SendRequestAsync("inspect",
            new Dictionary<string, object?> { ["fixture"] = payload }, cancellation.Token, finishStartedFrameOnCancellation: true);
        var first = new char[1];
        Require(await reader.ReadAsync(first, deadline.Token) == 1 && first[0] == '{',
            "No inspection frame reached the pipe.");
        Require(WriteLock(fixture.Bridge).CurrentCount == 0, "Inspection frame was not backpressured.");
        cancellation.Cancel();
        Require(PendingCount(fixture.Bridge) == 0, "Cancel must retire the inspection reply before flushing the frame.");
        var replacement = fixture.Bridge.SendRequestAsync("health", cancellationToken: deadline.Token);
        var rest = await reader.ReadLineAsync(deadline.Token);
        Require(rest is not null && rest.Length > payload.Length,
            "A cancelled read-only inspection truncated the transport frame.");
        using var discarded = JsonDocument.Parse(first[0] + rest);
        Require(discarded.RootElement.GetProperty("fixture").GetString() == payload,
            "A cancelled read-only inspection changed the remaining frame bytes.");
        try
        {
            await inspecting.WaitAsync(Deadline);
            throw new InvalidOperationException("Retired inspection unexpectedly completed.");
        }
        catch (OperationCanceledException exception)
        {
            Require(exception.CancellationToken == cancellation.Token, "Read-only cancellation lost its token.");
        }

        using var next = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
        Require(next.RootElement.GetProperty("type").GetString() == "health", "Replacement request was lost.");
        var oldId = discarded.RootElement.GetProperty("id").GetString();
        var nextId = next.RootElement.GetProperty("id").GetString();
        var late = JsonSerializer.Serialize(new { id = oldId, @event = "complete", result = new { ready = false } });
        var live = JsonSerializer.Serialize(new { id = nextId, @event = "complete", result = new { ready = true } });
        await fixture.WriteOutputAsync(late + "\n" + live + "\n", deadline.Token);
        Require((await replacement.WaitAsync(Deadline)).GetProperty("ready").GetBoolean() &&
            PendingCount(fixture.Bridge) == 0, "A stale completion contaminated the replacement request.");
        readEnd.Dispose();
    }

    public static async Task StalledInspectionFrameStillRetiresTransportAsync()
    {
        using var input = new InterruptedInput(blockFlush: false);
        await using var fixture = new Fixture("healthy", controlledInput: input);
        using var cancel = new CancellationTokenSource();
        var stalled = fixture.Bridge.SendRequestAsync("inspect",
            new Dictionary<string, object?> { ["fixture"] = new string('x', 65536) }, cancel.Token,
            finishStartedFrameOnCancellation: true);
        await input.Entered.Task.WaitAsync(Deadline);
        cancel.Cancel();
        var replacement = fixture.Bridge.SendRequestAsync("health");
        try
        {
            await stalled.WaitAsync(TimeSpan.FromSeconds(15));
            throw new InvalidOperationException("Retired stalled inspection unexpectedly succeeded.");
        }
        catch (OperationCanceledException exception)
        {
            Require(exception.CancellationToken == cancel.Token, "Stalled inspection lost caller cancellation.");
        }
        Require((await ExpectBridgeFailureAsync(replacement)).Code == "runtime_protocol_error" &&
            PendingCount(fixture.Bridge) == 0, "A genuinely timed-out frame did not retire the uncertain transport.");
    }

    public static async Task ShutdownPendingAsync()
    {
        foreach (var queued in new[] { false, true })
        {
            await using var fixture = new Fixture("healthy");
            var writeLock = WriteLock(fixture.Bridge);
            if (queued) await writeLock.WaitAsync();
            Task disposal;
            try
            {
                var request = fixture.Bridge.SendRequestAsync(queued ? "health" : "hold");
                Require(PendingCount(fixture.Bridge) == 1, "Shutdown fixture did not register its request.");
                disposal = fixture.Bridge.DisposeAsync().AsTask();
                var failure = await ExpectBridgeFailureAsync(request);
                Require(failure.Code == "runtime_shutdown", "Shutdown must retire the pending operation consistently.");
                Require(PendingCount(fixture.Bridge) == 0, "Shutdown left a pending request.");
            }
            finally { if (queued) writeLock.Release(); }
            await disposal.WaitAsync(Deadline);
        }
    }

    private static SemaphoreSlim WriteLock(BridgeClient bridge) =>
        (SemaphoreSlim)typeof(BridgeClient).GetField("_writeLock", PrivateInstance)!.GetValue(bridge)!;

    private static async Task<BridgeException> ExpectBridgeFailureAsync(Task<JsonElement> request)
    {
        try { await request.WaitAsync(Deadline + TimeSpan.FromSeconds(1)); }
        catch (BridgeException exception) { return exception; }
        throw new InvalidOperationException("The broken bridge accepted a request instead of rejecting it.");
    }

    private static int PendingCount(BridgeClient bridge)
    {
        var pending = typeof(BridgeClient).GetField("_pending", PrivateInstance)!.GetValue(bridge)!;
        return (int)pending.GetType().GetProperty("Count")!.GetValue(pending)!;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly StreamReader? _originalOutput;
        private readonly StreamWriter? _originalInput;
        private readonly AnonymousPipeClientStream? _outputWriter;
        public Process Process { get; }
        public BridgeClient Bridge { get; }

        public Fixture(string mode, bool controlledOutput = false, Stream? controlledInput = null)
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable is unavailable.");
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            info.ArgumentList.Add("--bridge-fixture");
            info.ArgumentList.Add(mode);
            EnvironmentPolicy.Scrub(info.Environment);
            Process = Process.Start(info) ?? throw new InvalidOperationException("Synthetic bridge did not start.");
            if (controlledOutput)
            {
                // A parent-controlled real pipe gives deterministic EOF without
                // relying on the child runtime's duplicated OS console handles.
                // Only the test Process's reader is substituted, before the
                // production BridgeClient starts reading it.
                _originalOutput = Process.StandardOutput;
                var output = new AnonymousPipeServerStream(PipeDirection.In);
                _outputWriter = new AnonymousPipeClientStream(PipeDirection.Out, output.ClientSafePipeHandle);
                typeof(Process).GetField("_standardOutput", PrivateInstance)!.SetValue(Process, new StreamReader(output));
            }
            if (controlledInput is not null)
            {
                _originalInput = Process.StandardInput;
                typeof(Process).GetField("_standardInput", PrivateInstance)!.SetValue(Process,
                    new StreamWriter(controlledInput, new UTF8Encoding(false), 1024, leaveOpen: true));
            }
            // Production Start still requires a pinned verified Runtime layout.
            Bridge = (BridgeClient)typeof(BridgeClient).GetConstructor(PrivateInstance, null,
                new[] { typeof(Process) }, null)!.Invoke(new object[] { Process });
        }

        public void CloseOutput() => _outputWriter!.Dispose();

        public ValueTask WriteOutputAsync(string frame, CancellationToken token) =>
            _outputWriter!.WriteAsync(Encoding.UTF8.GetBytes(frame), token);

        public async ValueTask DisposeAsync()
        {
            try { await Bridge.DisposeAsync(); }
            finally
            {
                _outputWriter?.Dispose();
                _originalOutput?.Dispose();
                _originalInput?.Dispose();
            }
        }
    }
}
