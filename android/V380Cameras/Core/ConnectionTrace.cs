using System.Net.Sockets;
using System.Text.Json;

namespace V380Decoder.src;

// Only protocol stages and allowlisted error details belong here. Never append
// raw exception messages, endpoints, device IDs, response bodies or tickets.
internal sealed class ConnectionTrace
{
    private readonly object gate = new();
    private readonly Queue<string> events = new();
    private int attempt;
    private bool failed;
    private long started, retryAt;
    private string stage = "Starting";
    private string? lastFailure;

    public void Begin(bool remote, bool hd)
    {
        lock (gate)
        {
            attempt++;
            failed = false;
            started = Environment.TickCount64;
            retryAt = 0;
            Step($"Attempt {attempt} · {(remote ? "V380 relay" : "LAN")} · {(hd ? "HD" : "SD")}");
        }
    }

    public void Step(string name)
    {
        lock (gate)
        {
            stage = name;
            Record(name);
        }
    }

    public void Fail(string reason)
    {
        lock (gate)
        {
            failed = true;
            lastFailure = $"Attempt {attempt} · {stage} — {reason}";
            Record("Failed · " + reason);
        }
    }

    public void FailUnlessRecorded(Exception error)
    {
        lock (gate)
        {
            if (!failed) Fail(Describe(error));
        }
    }

    public void Retry(TimeSpan delay)
    {
        lock (gate)
        {
            retryAt = Environment.TickCount64 + (long)delay.TotalMilliseconds;
            Step($"Retry after {delay.TotalSeconds:0} s");
        }
    }

    public void Note(string message)
    {
        lock (gate) Record(message);
    }

    private void Record(string message)
    {
        if (events.Count >= 48) events.Dequeue();
        events.Enqueue($"{DateTimeOffset.Now:HH:mm:ss}  {message}");
    }

    public object Snapshot()
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            return new
            {
                attempt, stage, lastFailure,
                elapsedSeconds = attempt == 0 ? 0 : (now - started) / 1000,
                retrySeconds = Math.Max(0, (retryAt - now + 999) / 1000),
                events = events.ToArray()
            };
        }
    }

    public static string Describe(Exception error)
    {
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            if (e is SocketException socket) return $"Socket {socket.SocketErrorCode} ({socket.NativeErrorCode})";
#if IOS
            if (e is Foundation.NSErrorException apple) return $"iOS network error {apple.Error.Code}";
#endif
            if (e is HttpRequestException { StatusCode: { } status }) return $"HTTP {(int)status}";
        }
        return error switch
        {
            OperationCanceledException or TimeoutException => "Request timed out",
            HttpRequestException http => $"HTTP request failed ({http.HttpRequestError})",
            JsonException or KeyNotFoundException or FormatException => "Unexpected directory response format",
            _ => error.GetType().Name
        };
    }
}
