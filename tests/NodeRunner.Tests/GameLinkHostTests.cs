using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

[Collection(nameof(NetworkCollection))]
public class GameLinkHostTests
{
    private const string State = """
        {"v":2,"players":[{"id":3,"name":"Mapper","x":-75.5,"y":-818.25,"z":326.2,"h":90,
         "cx":-70,"cy":-820,"cz":328,"rx":-10,"ry":0,"rz":0}]}
        """;

    [Fact]
    public async Task Poll_brings_players_and_takes_commands()
    {
        using var host = new GameLinkHost();
        Assert.True(host.Start(0));
        Assert.False(host.IsConnected);
        host.Teleport(3, new Vector3(1f, 2f, 3f), 45f);

        using var http = new HttpClient();
        var reply = await http.PostAsync($"http://127.0.0.1:{host.Port}{GameLinkHost.Route}",
            new StringContent(State, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);

        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var command = Assert.Single(json.RootElement.GetProperty("commands").EnumerateArray());
        Assert.Equal("teleport", command.GetProperty("type").GetString());
        Assert.Equal(3, command.GetProperty("player").GetInt32());
        Assert.Equal(45f, command.GetProperty("h").GetSingle());

        Assert.True(host.IsConnected);
        var player = Assert.Single(host.Players);
        Assert.Equal("Mapper", player.Name);
        Assert.Equal(new Vector3(-75.5f, -818.25f, 326.2f), player.Position);

        // Sent once only.
        var again = await http.PostAsync($"http://127.0.0.1:{host.Port}{GameLinkHost.Route}", new StringContent("{}"));
        using var second = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
        Assert.Empty(second.RootElement.GetProperty("commands").EnumerateArray());
        Assert.Empty(host.Players);
    }

    [Fact]
    public async Task Web_pages_are_refused()
    {
        using var host = new GameLinkHost();
        Assert.True(host.Start(0));
        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{host.Port}{GameLinkHost.Route}")
        {
            Content = new StringContent(State),
        };
        request.Headers.Add("Origin", "https://example.com");
        var reply = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        Assert.False(host.IsConnected);
    }

    private static async Task<bool> ClosedWithin(System.Net.Sockets.TcpClient client, int ms)
    {
        var buffer = new byte[64];
        using var wait = new CancellationTokenSource(ms);
        try
        {
            return await client.GetStream().ReadAsync(buffer, wait.Token) == 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static async Task<HttpStatusCode> Poll(GameLinkHost host)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var reply = await http.PostAsync($"http://127.0.0.1:{host.Port}{GameLinkHost.Route}", new StringContent(State));
        return reply.StatusCode;
    }

    [Fact]
    public async Task A_half_sent_request_expires_then_a_normal_poll_works()
    {
        using var host = new GameLinkHost { RequestTimeout = TimeSpan.FromMilliseconds(300) };
        Assert.True(host.Start(0));
        using var slow = new System.Net.Sockets.TcpClient("127.0.0.1", host.Port);
        await slow.GetStream().WriteAsync(Encoding.ASCII.GetBytes("POST /link HTTP/1.1\r\nContent-Length: 50\r\n\r\n{\"pla"));

        Assert.True(await ClosedWithin(slow, 3000));
        // The usual delay for the poll that follows: on a loaded machine it can take more than 300 ms to arrive.
        host.RequestTimeout = TimeSpan.FromSeconds(5);
        Assert.Equal(HttpStatusCode.OK, await Poll(host));
        Assert.True(host.IsConnected);
    }

    [Fact]
    public async Task Too_many_open_requests_are_turned_away_and_stopping_drops_them_all()
    {
        using var host = new GameLinkHost { RequestTimeout = TimeSpan.FromSeconds(30) };
        Assert.True(host.Start(0));
        var idle = Enumerable.Range(0, GameLinkHost.MaxClients).Select(_ => new System.Net.Sockets.TcpClient("127.0.0.1", host.Port)).ToList();
        try
        {
            SpinWait.SpinUntil(() => host.ActiveClients == GameLinkHost.MaxClients, 3000);
            using var extra = new System.Net.Sockets.TcpClient("127.0.0.1", host.Port);
            Assert.True(await ClosedWithin(extra, 3000));
            Assert.False(await ClosedWithin(idle[0], 200));

            host.Dispose();
            foreach (var client in idle)
                Assert.True(await ClosedWithin(client, 3000));
            SpinWait.SpinUntil(() => host.ActiveClients == 0, 3000);
            Assert.Equal(0, host.ActiveClients);

            // Started again (the window reopened): polls work.
            Assert.True(host.Start(0));
            Assert.Equal(HttpStatusCode.OK, await Poll(host));
        }
        finally
        {
            idle.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task A_reload_is_confirmed_only_by_its_own_answers()
    {
        using var host = new GameLinkHost();
        Assert.True(host.Start(0));
        int first = host.Restart("my_map");
        int second = host.Restart("my_map");
        Assert.NotEqual(first, second);
        Assert.Equal(0, host.Restart("Not valid!"));

        using var http = new HttpClient();
        string url = $"http://127.0.0.1:{host.Port}{GameLinkHost.Route}";
        var reply = await http.PostAsync(url, new StringContent("""{"players":[]}"""));
        using (var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync()))
        {
            var commands = json.RootElement.GetProperty("commands").EnumerateArray().ToList();
            Assert.Equal([first, second], commands.Select(c => c.GetProperty("id").GetInt32()));
        }
        Assert.True(host.RestartOf(first)!.Taken);
        Assert.Null(host.RestartOf(first)!.ServerState);

        // The second reload answers first; the first one's answer comes late and stays its own.
        await http.PostAsync(url, new StringContent($$"""{"restarts":[{"id":{{second}},"state":"started"}],"loaded":[{"id":{{second}},"player":3,"ok":true}]}"""));
        Assert.True(host.RestartOf(second)!.StartedOnServer);
        Assert.Equal((1, 0), host.RestartOf(second)!.Players);
        Assert.Null(host.RestartOf(first)!.ServerState);

        await http.PostAsync(url, new StringContent($$"""{"restarts":[{"id":{{first}},"state":"stopped"}],"loaded":[]}"""));
        Assert.False(host.RestartOf(first)!.StartedOnServer);
        Assert.Equal("stopped", host.RestartOf(first)!.ServerState);
        Assert.Equal((0, 0), host.RestartOf(first)!.Players);
    }

    [Fact]
    public void Commands_nobody_takes_do_not_pile_up()
    {
        using var host = new GameLinkHost();
        for (int i = 0; i < GameLinkHost.MaxCommands + 50; i++)
            host.Teleport(1, new Vector3(i, 0f, 0f), 0f);
        Assert.Equal(GameLinkHost.MaxCommands, host.WaitingCommands);
    }

    [Fact]
    public void Game_and_editor_angles_match()
    {
        // Game camera looking north, level: editor yaw = 90° (east = 0).
        var north = new GameLinkPlayer(1, "", Vector3.Zero, 0f, Vector3.Zero, new Vector3(0f, 0f, 0f));
        Assert.Equal(MathF.PI / 2f, north.CameraYaw, 4);
        // Looking west (game yaw 90, turning left).
        var west = north with { CameraRotation = new Vector3(-20f, 0f, 90f) };
        Assert.Equal(MathF.PI, west.CameraYaw, 4);
        Assert.Equal(-20f * MathF.PI / 180f, west.CameraPitch, 4);
        // And back to a game heading.
        Assert.Equal(0f, GameLinkHost.HeadingFromYaw(MathF.PI / 2f), 3);
        Assert.Equal(90f, GameLinkHost.HeadingFromYaw(MathF.PI), 3);
        Assert.Equal(270f, GameLinkHost.HeadingFromYaw(0f), 3);
    }

    [Fact]
    public void Odd_bodies_give_no_players()
    {
        Assert.Empty(GameLinkHost.ReadPlayers("not json"));
        Assert.Empty(GameLinkHost.ReadPlayers("{\"players\":{}}"));
        Assert.Single(GameLinkHost.ReadPlayers("{\"players\":[{\"id\":1}]}"));
    }
}
