using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace EverDefault.Next;

// Only rule IDs from the active snapshot can be authorized. No registry paths,
// values, shell commands or files arrive over IPC. Both peers must be the same user.
public static class WorkerHost
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    public static async Task<WorkerReply> SendAsync(string name, WorkerRequest request,
        CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.Action == WorkerAction.Status ? 3 : 45));
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(800, timeout.Token).ConfigureAwait(false);
        await Write(pipe, request, timeout.Token).ConfigureAwait(false);
        // 10,000 paused rules plus bounded recent events and protection status.
        var reply = await Read<WorkerReply>(pipe, 2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
        if (reply.Protocol != 3) throw new InvalidDataException("后台协议版本不兼容。");
        return reply;
    }

    public static async Task RunAsync(string root, string name, string mode, IRuntimeEnvironment environment,
        CancellationToken cancellation)
    {
        using var engine = new WorkerEngine(root, environment, mode, DateTime.UtcNow);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var gate = new object();
        var ticker = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                    lock (gate)
                    {
                        if (!engine.StopRequested) engine.Tick(DateTime.UtcNow);
                    }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await stop.CancelAsync(); }
        });
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, Options);
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var message = await Read<WorkerRequest>(pipe, 4096, timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    WorkerReply response;
                    lock (gate) response = engine.Execute(message, DateTime.UtcNow);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await Write(pipe, response, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException
                    or OperationCanceledException) { /* A malformed or lost client cannot stop the worker. */ }
                if (engine.StopRequested) break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync();
            await ticker.ConfigureAwait(false);
        }
    }

    private static async Task Write<T>(Stream pipe, T value, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, body.Length);
        await pipe.WriteAsync(size, token);
        await pipe.WriteAsync(body, token);
        await pipe.FlushAsync(token);
    }

    private static async Task<T> Read<T>(Stream pipe, int maximum, CancellationToken token)
    {
        var size = new byte[4];
        await pipe.ReadExactlyAsync(size, token);
        int count = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (count <= 0 || count > maximum) throw new InvalidDataException("后台消息长度异常。");
        var body = new byte[count];
        await pipe.ReadExactlyAsync(body, token);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException("后台消息为空。");
    }
}
