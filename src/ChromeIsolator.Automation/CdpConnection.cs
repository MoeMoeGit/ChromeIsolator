using System.Net.WebSockets;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
namespace ChromeIsolator.Automation;
public sealed class CdpConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _send = new(1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> _pending = new();
    private readonly Queue<JsonNode> _events = new();
    private readonly Queue<int> _eventSizes=new();
    private int _eventBytes;
    private int _next, _sequence; private Task? _reader;
    private volatile bool _closed;
    public bool IsClosed=>_closed;
    public int Cursor
    {
        get
        {
            lock (_events)
                return _sequence;
        }
    }
    public JsonNode[] EventsSince(int cursor)
    {
        lock (_events)
            return _events.Where(e => e.I("sequence") > cursor).Select(e => e.Clone()!).ToArray();
    }
    public async Task Connect(Uri uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _socket.ConnectAsync(uri, timeout.Token);
        _reader = Receive();
    }
    public async Task<JsonNode> Send(string method, JsonNode? p = null, string? session = null)
    {
        var id = Interlocked.Increment(ref _next);
        var t = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = t;
        var command = Json.Obj(("id", id), ("method", method), ("params", p ?? new JsonObject()));
        if (session is not null)
            command["sessionId"] = session;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await _send.WaitAsync(timeout.Token);
            try
            {
                await _socket.SendAsync(Encoding.UTF8.GetBytes(command.Text()), WebSocketMessageType.Text, true, timeout.Token);
            }
            finally { _send.Release(); }
            return await t.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) { throw new AutomationException("timeout", "CDP operation timed out; do not automatically replay actions"); }
        finally { _pending.TryRemove(id, out _); }
    }
    private async Task Receive()
    {
        var bytes = new byte[8192];
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _socket.ReceiveAsync(bytes, _lifetime.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                        throw new IOException("Browser closed connection");
                    if (message.Length + r.Count > 32 * 1024 * 1024)
                        throw new IOException("CDP message exceeds 32 MiB");
                    message.Write(bytes, 0, r.Count);
                } while (!r.EndOfMessage);
                var json = JsonNode.Parse(message.ToArray())!;
                var id = json.I("id");
                if (id > 0)
                {
                    if (_pending.TryRemove(id, out var p))
                    {
                        if (json["error"] is not null)
                            p.TrySetException(new AutomationException("cdp_error", json["error"].S("message")));
                        else
                            p.TrySetResult(json["result"] ?? new JsonObject());
                    }
                }
                else
                {
                    lock (_events)
                    {
                        json["sequence"] = ++_sequence;
                        json["observedAt"] = DateTimeOffset.UtcNow.ToString("O");
                        _events.Enqueue(json);_eventSizes.Enqueue((int)message.Length);_eventBytes+=(int)message.Length;
                        while(_events.Count>1000||_eventBytes>4194304){_events.Dequeue();_eventBytes-=_eventSizes.Dequeue();}
                    }
                }
            }
        }
        catch (Exception e) { _closed=true;foreach (var p in _pending.Values) p.TrySetException(e); }
    }
    public async Task<JsonNode?> Evaluate(string expression, string session, int context)
    {
        var result = await Send("Runtime.evaluate", Json.Obj(("expression", expression), ("contextId", context), ("returnByValue", true), ("awaitPromise", true)), session);
        if (result["exceptionDetails"] is not null)
        {
            var message = result["exceptionDetails"]?["exception"].S("description") ?? "JavaScript exception";
            var clean = message.Replace("Error: ", "");
            throw new AutomationException(clean.Split(':')[0], message);
        }
        return result["result"]?["value"].Clone();
    }
    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _socket.Abort();
        if (_reader is not null)
            try
            {
                await _reader;
            }
            catch { }
        _socket.Dispose();
        _lifetime.Dispose();
        _send.Dispose();
    }
}
