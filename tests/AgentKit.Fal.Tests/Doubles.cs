using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AgentKit.Fal.Tests;

/// <summary>
/// The two ways a test reaches a client, and the only two: every client in these tests is made by
/// <see cref="Clients.Fake"/> (an in-process transport: nothing leaves the process) or <see cref="Clients.Real"/>
/// (the client's own transport, held to a loopback server of the test's own). Both refuse, failing the test, any
/// request to a host that is not fal's queue answered in process, or a loopback IP literal.
/// </summary>
internal static class Clients
{
    public static FalQueueClient Fake(FakeFal fal, List<string>? log = null) => new(new FalQueueClientOptions { Transport = fal, Log = log is null ? null : log.Add });

    public static FalQueueClient Real(Uri loopback, TimeSpan? timeout = null) =>
        new(new FalQueueClientOptions { LoopbackOverride = loopback, WrapTransport = own => new LoopbackOnly(own), Timeout = timeout ?? TimeSpan.FromSeconds(10) });
}

/// <summary>A transport that answers in process and keeps what was sent. A request to any host but fal's queue fails the test.</summary>
internal sealed class FakeFal : HttpMessageHandler
{
    public sealed record Sent(HttpMethod Method, Uri Uri, string? Authorization, string? Body, IReadOnlyList<string> Headers);

    public List<Sent> Requests { get; } = [];

    /// <summary>Each request's X-Fal-Request-Start-Timeout, or null when it had none.</summary>
    public List<string?> StartTimeouts { get; } = [];

    public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => Json(HttpStatusCode.OK, "{}");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.True(uri.Scheme == "https" && uri.Host == "queue.fal.run" && uri.IsDefaultPort, $"the client asked {uri}, which is not fal's queue");
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        StartTimeouts.Add(request.Headers.TryGetValues("X-Fal-Request-Start-Timeout", out var deadline) ? deadline.FirstOrDefault() : null);
        Requests.Add(new Sent(request.Method, uri, request.Headers.Authorization?.ToString(), body,
            [.. request.Headers.Select(h => h.Key), .. request.Content?.Headers.Select(h => h.Key) ?? []]));
        return Answer(request);
    }

    public static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>Lets through only requests to a loopback IP literal; anything else fails the test and is not sent.</summary>
internal sealed class LoopbackOnly(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.True(LoopbackAddress.IsLoopbackIpLiteral(request.RequestUri!), $"the client asked {request.RequestUri}, which is not on this machine");
        return base.SendAsync(request, ct);
    }
}

/// <summary>
/// A plain HTTP/1.1 server on 127.0.0.1 that does what a test tells it with each request it reads: answer some bytes,
/// close the connection at once, or hold it open and say nothing.
/// </summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    public enum Then { Answer, Close, Hold }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Func<string, (Then Then, string Answer)> _handle;
    private int _connections;

    public LoopbackServer(Func<string, (Then Then, string Answer)> handle)
    {
        _handle = handle;
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public Uri Address => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    /// <summary>How many connections were made to it.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Each request's head and body as it arrived.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Set once a request was read whole (the test knows the client sent it).</summary>
    public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static string Response(int code, string body = "{}", string? extra = null) =>
        $"HTTP/1.1 {code} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n{extra}\r\n{body}";

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream);
                lock (Requests) Requests.Add(request);
                Received.TrySetResult();
                var (then, answer) = _handle(request);
                switch (then)
                {
                    case Then.Answer:
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(answer), _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                        break;
                    case Then.Hold:
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        break;
                    case Then.Close:
                        client.Client.LingerState = new LingerOption(true, 0); // a reset, the way a connection that broke off looks
                        break;
                }
            }
            catch (Exception) { /* the client went away, or the server is stopping */ }
        }
    }

    private static async Task<string> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        int headEnd;
        while ((headEnd = IndexOf(buffer, "\r\n\r\n"u8.ToArray())) < 0)
        {
            var read = await stream.ReadAsync(chunk);
            if (read == 0) throw new IOException("the client closed before its request was whole");
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }
        var head = Encoding.ASCII.GetString([.. buffer.Take(headEnd)]);
        var length = head.Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(p => int.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
        while (buffer.Count < headEnd + 4 + length)
        {
            var read = await stream.ReadAsync(chunk);
            if (read == 0) break;
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }
        return head + "\r\n\r\n" + Encoding.UTF8.GetString([.. buffer.Skip(headEnd + 4)]);
    }

    private static int IndexOf(List<byte> haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Count; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length && match; j++) match = haystack[i + j] == needle[j];
            if (match) return i;
        }
        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _loop; } catch (Exception) { }
        _stop.Dispose();
    }
}
