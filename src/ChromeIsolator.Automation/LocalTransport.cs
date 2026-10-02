using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
namespace ChromeIsolator.Automation;

public static class LocalTransport
{
    public static string PipeName => Environment.GetEnvironmentVariable("ISOLATOR_PIPE") ?? (OperatingSystem.IsWindows() ? "ChromeIsolator.Automation." + Convert.ToHexString(Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName)) : "");
    public static string SocketPath => Environment.GetEnvironmentVariable("ISOLATOR_SOCKET") ?? Path.Combine(Path.GetTempPath(), "chromeisolator-automation.sock");
    public static async Task<JsonNode> Request(JsonNode request, TimeSpan? requestTimeout = null)
    {
        using var timeout = new CancellationTokenSource(requestTimeout ?? TimeSpan.FromSeconds(330));
        Stream stream;
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(3000, timeout.Token);
            }
            catch { pipe.Dispose(); throw new AutomationException("app_not_running", "Start ChromeIsolator or pass --launch with application path"); }
            stream = pipe;
        }
        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), timeout.Token);
            }
            catch { socket.Dispose(); throw new AutomationException("app_not_running", "Local automation listener unavailable"); }
            stream = new NetworkStream(socket, true);
        }
        await using (stream)
        {
            await Write(stream, request, timeout.Token);
            return await Read(stream, 32 * 1024 * 1024, timeout.Token);
        }
    }
    internal static async Task Write(Stream stream, JsonNode value, CancellationToken ct)
    {
        var data = Encoding.UTF8.GetBytes(value.Text() + "\n");
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }
    internal static async Task<JsonNode> Read(Stream stream, int limit, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0)
                throw new AutomationException("transport_closed", "Local connection closed; do not replay actions");
            var end = Array.IndexOf(buffer, (byte)10, 0, n);
            var length = end < 0 ? n : end;
            if (data.Length + length > limit)
                throw new AutomationException("message_too_large", "Local message exceeds limit");
            data.Write(buffer, 0, length);
            if (end >= 0)
                return JsonNode.Parse(data.ToArray()) ?? throw new AutomationException("invalid_json", "Expected object");
        }
    }
}
public sealed class AutomationServer(Func<JsonNode, Task<JsonNode>> handler) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new(); private readonly SemaphoreSlim _slots = new(32); private Task? _listener;
    private volatile string? _listenerError;
    public string? ListenerError => _listenerError;
    public void Start()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Desktop automation server uses Windows named pipes");
        _listener = Listen();
    }
    private async Task Listen()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            var acquired = false;
            try
            {
                await _slots.WaitAsync(_stop.Token);
                acquired = true;
                pipe = new NamedPipeServerStream(LocalTransport.PipeName, PipeDirection.InOut, 32, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                _listenerError = null;
                await pipe.WaitForConnectionAsync(_stop.Token);
                _ = Client(pipe);
                pipe = null;
                acquired = false;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { _listenerError = e.Message; try { await Task.Delay(500, _stop.Token); } catch (OperationCanceledException) { break; } }
            finally { pipe?.Dispose(); if (acquired) _slots.Release(); }
        }
    }
    private async Task Client(Stream stream)
    {
        await using (stream)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(330));
            try
            {
                var request = await LocalTransport.Read(stream, 1024 * 1024, timeout.Token);
                var reply = await handler(request);
                await LocalTransport.Write(stream, reply, timeout.Token);
            }
            catch (Exception e) { try { await LocalTransport.Write(stream, Json.Failure(e), timeout.Token); } catch { } }
            finally { _slots.Release(); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_listener is not null)
            try
            {
                await _listener;
            }
            catch (OperationCanceledException) { }
    }
}
