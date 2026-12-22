using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Guardian.Core.Diagnostics;
using Guardian.Core.Model;

namespace Guardian.Core.Ipc;

/// <summary>以具名管道溝通，限同一個 Windows 使用者連線，不開啟任何網路連接埠。</summary>
public static class AgentPipe
{
    public static string Name(string instance) => "SystemGuardian." + instance;
    private const int MaxMessage = 8 * 1024 * 1024;

    internal static async Task WriteAsync<T>(Stream stream, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, type);
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<T?> ReadAsync<T>(Stream stream, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessage) throw new InvalidDataException("訊息長度不合法");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, type);
    }
}

public sealed class AgentPipeServer(string instance, Func<AgentRequest, AgentReply> handle) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public void Start() => _loop = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var pipe = new NamedPipeServerStream(AgentPipe.Name(instance), PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false); }
                catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
                _ = ServeAsync(pipe);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                Log.Warn("管道伺服器錯誤", e);
                try { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
            try
            {
                while (pipe.IsConnected)
                {
                    var request = await AgentPipe.ReadAsync(pipe, GuardianJson.Default.AgentRequest, _stop.Token).ConfigureAwait(false);
                    AgentReply reply;
                    try { reply = request is null ? new AgentReply { Error = "空白要求" } : handle(request); }
                    catch (Exception e) { Log.Warn("處理要求失敗", e); reply = new AgentReply { Error = e.Message }; }
                    await AgentPipe.WriteAsync(pipe, reply, GuardianJson.Default.AgentReply, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception e) { Log.Warn("管道連線錯誤", e); }
    }

    public void Dispose() { _stop.Cancel(); try { _loop?.Wait(1000); } catch (AggregateException) { } }
}

/// <summary>Dashboard 端用戶端；斷線時自動於下次呼叫重連。</summary>
public sealed class AgentPipeClient(string instance) : IDisposable
{
    private NamedPipeClientStream? _pipe;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _disposed;

    /// <summary>無法連線、逾時或已釋放時回傳 null，不擲出例外。</summary>
    public async Task<AgentReply?> SendAsync(AgentRequest request, int timeoutMs = 3000)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            using var timeout = new CancellationTokenSource(timeoutMs);
            if (_pipe is not { IsConnected: true })
            {
                _pipe?.Dispose();
                _pipe = new NamedPipeClientStream(".", AgentPipe.Name(instance), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await _pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            }
            await AgentPipe.WriteAsync(_pipe, request, GuardianJson.Default.AgentRequest, timeout.Token).ConfigureAwait(false);
            return await AgentPipe.ReadAsync(_pipe, GuardianJson.Default.AgentReply, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            _pipe?.Dispose(); _pipe = null;
            return null;
        }
        finally { if (_disposed) _pipe?.Dispose(); _gate.Release(); }
    }

    // 視窗關閉時可能仍有查詢進行中，因此不釋放 _gate；它沒有使用需要釋放的系統資源。
    public void Dispose() { _disposed = true; _pipe?.Dispose(); }
}
