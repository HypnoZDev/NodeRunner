using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NodeRunner.Editor;

// A player seen by the live link: where they stand and where the game camera looks (GTA V world space, degrees for
// the game's own rotations).
public sealed record GameLinkPlayer(int Id, string Name, Vector3 Position, float Heading, Vector3 CameraPosition, Vector3 CameraRotation,
    int PreviewRevision = 0)
{
    // Editor camera angles (radians) from the game camera: the game's yaw 0 looks north and turns left.
    public float CameraYaw => (CameraRotation.Z + 90f) * MathF.PI / 180f;

    public float CameraPitch => CameraRotation.X * MathF.PI / 180f;
}

// What came back about one reload of a resource: the server took the command, the state FiveM gives the resource on the
// server once restarted ("started", "stopped"...), and the players whose game started it again or not.
public sealed class RestartReport(string resource)
{
    private readonly object _lock = new();
    private readonly Dictionary<int, bool> _players = [];
    private volatile bool _taken;
    private volatile string? _serverState;

    public string Resource => resource;

    public DateTime SentAt { get; } = DateTime.UtcNow;

    public bool Taken { get => _taken; internal set => _taken = value; }

    public string? ServerState { get => _serverState; internal set => _serverState = value; }

    public bool StartedOnServer => ServerState == "started";

    public (int Started, int Failed) Players
    {
        get
        {
            lock (_lock)
                return (_players.Count(p => p.Value), _players.Count(p => !p.Value));
        }
    }

    internal void Player(int id, bool started)
    {
        lock (_lock)
            _players[id] = started;
    }
}

// The editor side of the live link: a tiny HTTP endpoint on the loopback only, polled by the noderunner-link resource
// of the local FiveM server. Each poll brings the players' state and takes the waiting commands back.
public sealed class GameLinkHost : IDisposable
{
    public const int DefaultPort = 47160;
    public const string Route = "/link";
    private const int MaxRequest = 1 << 20;
    private static readonly TimeSpan ConnectedFor = TimeSpan.FromSeconds(2.5);

    // The resource polls a few times a second with one request at a time: more than this is not the resource.
    internal const int MaxClients = 16;
    internal const int MaxCommands = 256;

    // A whole request, read and answered, within this time (a half-sent one is dropped; the next poll works).
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();

    private readonly ConcurrentQueue<JsonObject> _commands = new();
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private IReadOnlyList<GameLinkPlayer> _players = [];
    private DateTime _lastPoll = DateTime.MinValue;
    private string? _preview;
    private int _previewRevision, _sentRevision;
    private DateTime _sentAt;

    public int Port { get; private set; }

    public string? Error { get; private set; }

    public bool IsRunning => _listener is not null;

    public bool IsConnected
    {
        get
        {
            lock (_lock)
                return DateTime.UtcNow - _lastPoll < ConnectedFor;
        }
    }

    public IReadOnlyList<GameLinkPlayer> Players
    {
        get
        {
            lock (_lock)
                return IsConnectedUnlocked() ? _players : [];
        }
    }

    private bool IsConnectedUnlocked() => DateTime.UtcNow - _lastPoll < ConnectedFor;

    public bool Start(int port = DefaultPort)
    {
        if (_listener is not null)
            return true;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Error = null;
            _stop = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(listener, _stop.Token));
            return true;
        }
        catch (SocketException e)
        {
            Error = e.Message;
            return false;
        }
    }

    // Stops listening and drops every request in progress; Start can be called again.
    public void Dispose()
    {
        _stop?.Cancel();
        _listener?.Stop();
        _listener = null;
        foreach (var client in _clients.Keys)
            client.Dispose();
        _stop?.Dispose();
        _stop = null;
    }

    internal int ActiveClients => _clients.Count;

    internal int WaitingCommands => _commands.Count;

    private void Enqueue(JsonObject command)
    {
        _commands.Enqueue(command);
        // Nobody polls (server stopped): the oldest go rather than piling up.
        while (_commands.Count > MaxCommands && _commands.TryDequeue(out _))
        {
        }
    }

    // Puts the player (on foot or in their vehicle) on the ground under a point, facing a heading in degrees.
    public void Teleport(int player, Vector3 position, float heading) =>
        Enqueue(new JsonObject
        {
            ["type"] = "teleport",
            ["player"] = player,
            ["x"] = position.X,
            ["y"] = position.Y,
            ["z"] = position.Z,
            ["h"] = heading,
        });

    // Has the server reload a resource (after an export into it); its number finds what the server and the players said
    // about this reload (RestartOf), 0 for an invalid name.
    public int Restart(string resource)
    {
        if (!FiveMResource.IsValidName(resource))
            return 0;
        int id = Interlocked.Increment(ref _lastRestart);
        _restarts[id] = new RestartReport(resource);
        Enqueue(new JsonObject { ["type"] = "restart", ["resource"] = resource, ["id"] = id });
        return id;
    }

    public RestartReport? RestartOf(int id) => _restarts.TryGetValue(id, out var report) ? report : null;

    private int _lastRestart;
    private readonly ConcurrentDictionary<int, RestartReport> _restarts = new();

    // What the game must show instead of the server's objects (GameLinkPreview.Items); sent once per revision, and again
    // to a player who did not get it.
    public void SetPreview(int revision, JsonArray items)
    {
        string command = new JsonObject { ["type"] = "preview", ["player"] = -1, ["rev"] = revision, ["items"] = items }.ToJsonString();
        lock (_lock)
            (_preview, _previewRevision) = (command, revision);
    }

    // The game's heading (degrees, 0 = north, turning left) from an editor yaw (radians, 0 = east).
    public static float HeadingFromYaw(float yaw)
    {
        float degrees = yaw * 180f / MathF.PI - 90f;
        degrees %= 360f;
        return degrees < 0f ? degrees + 360f : degrees;
    }

    private async Task AcceptLoop(TcpListener listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            if (_clients.Count >= MaxClients || !_clients.TryAdd(client, 0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(() => Serve(client, stop), CancellationToken.None);
        }
    }

    private async Task Serve(TcpClient client, CancellationToken stop)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(RequestTimeout);
            var cancel = deadline.Token;
            var stream = client.GetStream();
            var (status, body) = await Answer(stream, cancel);
            byte[] content = Encoding.UTF8.GetBytes(body);
            string head = $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancel);
            await stream.WriteAsync(content, cancel);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException
            or OperationCanceledException)
        {
            // Too slow, or the link stopped: the resource polls again in a moment.
        }
        finally
        {
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private async Task<(string Status, string Body)> Answer(NetworkStream stream, CancellationToken cancel)
    {
        var request = await ReadRequest(stream, cancel);
        if (request is null)
            return ("400 Bad Request", "{}");
        var (line, headers, body) = request.Value;
        // Browsers always send Origin: a web page must never reach the link.
        if (headers.ContainsKey("origin"))
            return ("403 Forbidden", "{}");
        if (!line.StartsWith("POST " + Route + " ", StringComparison.Ordinal))
            return ("404 Not Found", "{}");

        var players = ReadPlayers(body);
        var commands = new JsonArray();
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            _players = players;
            _lastPoll = now;
            bool behind = players.Any(p => p.PreviewRevision != _previewRevision) && now - _sentAt > TimeSpan.FromSeconds(1);
            if (_preview is not null && (_sentRevision != _previewRevision || behind))
            {
                commands.Add(JsonNode.Parse(_preview));
                (_sentRevision, _sentAt) = (_previewRevision, now);
            }
        }
        ReadReports(body);
        while (commands.Count < 64 && _commands.TryDequeue(out var command))
        {
            commands.Add(command);
            if (command["type"]?.GetValue<string>() == "restart" && RestartOf((int?)command["id"] ?? 0) is { } restart)
                restart.Taken = true;
        }
        return ("200 OK", new JsonObject { ["v"] = GameLinkResource.Version, ["commands"] = commands }.ToJsonString());
    }

    private static async Task<(string Line, Dictionary<string, string> Headers, string Body)?> ReadRequest(NetworkStream stream, CancellationToken cancel)
    {
        var buffer = new byte[8192];
        var data = new MemoryStream();
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(buffer, cancel);
            if (read <= 0 || data.Length + read > MaxRequest)
                return null;
            data.Write(buffer, 0, read);
            headerEnd = IndexOfBlankLine(data.GetBuffer(), (int)data.Length);
        }
        string head = Encoding.ASCII.GetString(data.GetBuffer(), 0, headerEnd);
        string[] lines = head.Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string header in lines.Skip(1))
        {
            int colon = header.IndexOf(':');
            if (colon > 0)
                headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
        }
        int length = headers.TryGetValue("content-length", out string? text)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;
        if (length < 0 || length > MaxRequest)
            return null;
        int bodyStart = headerEnd + 4;
        while (data.Length - bodyStart < length)
        {
            int read = await stream.ReadAsync(buffer, cancel);
            if (read <= 0)
                return null;
            data.Write(buffer, 0, read);
        }
        string body = Encoding.UTF8.GetString(data.GetBuffer(), bodyStart, length);
        return (lines[0], headers, body);
    }

    private static int IndexOfBlankLine(byte[] data, int length)
    {
        for (int i = 0; i + 3 < length; i++)
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        return -1;
    }

    // {"players": [{"id", "name", "x", "y", "z", "h", "cx", "cy", "cz", "rx", "ry", "rz"}, ...]}; anything odd is skipped.
    public static IReadOnlyList<GameLinkPlayer> ReadPlayers(string body)
    {
        var players = new List<GameLinkPlayer>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("players", out var list) || list.ValueKind != JsonValueKind.Array)
                return players;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                players.Add(new GameLinkPlayer(
                    (int)Number(item, "id"),
                    item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "",
                    new Vector3(Number(item, "x"), Number(item, "y"), Number(item, "z")),
                    Number(item, "h"),
                    new Vector3(Number(item, "cx"), Number(item, "cy"), Number(item, "cz")),
                    new Vector3(Number(item, "rx"), Number(item, "ry"), Number(item, "rz")),
                    (int)Number(item, "pr")));
            }
        }
        catch (JsonException)
        {
        }
        return players;
    }

    // {"restarts": [{"id", "state"}], "loaded": [{"id", "player", "ok"}]}: the server's state of a reloaded resource
    // (FiveM's GetResourceState), and each player whose game started it again (ok) or not.
    internal void ReadReports(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            if (root.TryGetProperty("restarts", out var restarts) && restarts.ValueKind == JsonValueKind.Array)
                foreach (var item in restarts.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && RestartOf((int)Number(item, "id")) is { } report
                        && item.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String)
                    {
                        report.Taken = true;
                        report.ServerState = state.GetString();
                    }
            if (root.TryGetProperty("loaded", out var loaded) && loaded.ValueKind == JsonValueKind.Array)
                foreach (var item in loaded.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && RestartOf((int)Number(item, "id")) is { } report)
                    {
                        bool ok = item.TryGetProperty("ok", out var flag) && flag.ValueKind == JsonValueKind.True;
                        report.Player((int)Number(item, "player"), ok);
                    }
        }
        catch (JsonException)
        {
        }
    }

    private static float Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
            && double.IsFinite(number) ? (float)number : 0f;
}
