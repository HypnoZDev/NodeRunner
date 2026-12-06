using System.Diagnostics;
using System.Numerics;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

// Timed network tests run on their own: busy CPU tests next to them make them miss their deadlines.
[CollectionDefinition(nameof(NetworkCollection), DisableParallelization = true)]
public sealed class NetworkCollection;

// Sessions between "computers" in this process, over the loopback network.
[Collection(nameof(NetworkCollection))]
public class OnlineSessionTests
{
    internal sealed class Doc : IOnlineDocument
    {
        private OnlineEditTests.World _world;

        public Doc() => _world = OnlineEditTests.Build(History);

        public OnlineEditTests.World World => _world;
        public EditCodecs Codecs { get; } = EditCodecs.ForEditor();
        public EditHistory History { get; } = new();
        public EditContext? Context => _world.Context;
        public bool IsReady => true;
        public string Fingerprint { get; set; } = "carte";
        public List<string> Notes { get; } = [];
        public int Opened { get; private set; }
        public SessionSnapshot? Received { get; private set; }

        // The project's files are the starting map: a fresh one.
        public void OpenSnapshot(SessionSnapshot snapshot)
        {
            History.Clear();
            _world = OnlineEditTests.Build(History);
            Opened++;
            Received = snapshot;
        }

        public void Applied(IEdit edit, string author, SessionAction action) => Notes.Add($"{author}: {action} {edit.Description}");
        public void Notify(string text, bool warning = false) => Notes.Add(text);

        public void Move(int index, Vector3 position, string description)
        {
            var entity = _world.Map.Entities[index];
            var before = Placement.Of(entity);
            var after = before with { Position = position };
            after.ApplyTo(entity);
            History.Add(new PlacementEdit(entity, before, after, description));
        }
    }

    private static readonly SessionSnapshot Start = new("projet", [1, 2, 3], "carte");

    private static void Pump(Func<bool> until, params OnlineSession[] sessions) => Pump(until, 10_000, sessions);

    private static void Pump(Func<bool> until, int withinMs, params OnlineSession[] sessions)
    {
        var clock = Stopwatch.StartNew();
        while (!until())
        {
            if (clock.ElapsedMilliseconds > withinMs)
                throw new TimeoutException(string.Join(" | ", sessions.Select(s => $"{s.Role} {s.Status} {s.EndReason}")));
            foreach (var s in sessions)
                s.Update();
            Thread.Sleep(2);
        }
    }

    private static (OnlineSession Session, Doc Doc) Guest(OnlineSession host, Doc hostDoc, string name, string version = "1.0")
    {
        var doc = new Doc();
        var guest = OnlineSession.Join(doc, name, version, $"127.0.0.1:{host.Port}");
        Pump(() => host.JoinRequests.Any(j => j.Name.StartsWith(name, StringComparison.Ordinal)) || guest.IsOver, host, guest);
        if (!guest.IsOver)
        {
            host.Accept(host.JoinRequests.First(j => j.Name.StartsWith(name, StringComparison.Ordinal)));
            Pump(() => guest.Status == "Connecté", host, guest);
        }
        return (guest, doc);
    }

    [Fact]
    public void Host_and_guests_see_the_same_map_whoever_edits_or_undoes()
    {
        var hostDoc = new Doc();
        using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start, port: 47900);
        hostDoc.Move(3, new Vector3(1, 2, 3), "Déplacer avant l'arrivée");

        var (marc, marcDoc) = Guest(host, hostDoc, "Marc");
        var (lea, leaDoc) = Guest(host, hostDoc, "Léa");
        var all = new[] { host, marc, lea };
        Assert.Equal(["Hugo", "Marc", "Léa"], host.Participants);
        Pump(() => marc.Participants.Count == 3 && lea.Participants.Count == 3, all);
        bool Same() => OnlineEditTests.Snapshot(hostDoc.World) == OnlineEditTests.Snapshot(marcDoc.World)
            && OnlineEditTests.Snapshot(hostDoc.World) == OnlineEditTests.Snapshot(leaDoc.World);
        Assert.True(Same());

        hostDoc.Move(0, new Vector3(5, 5, 5), "Hôte");
        Pump(() => marc.ChangeCount == 2 && lea.ChangeCount == 2, all);
        Assert.True(Same());

        marcDoc.Move(1, new Vector3(7, 7, 7), "Marc");
        Pump(() => host.ChangeCount == 3 && lea.ChangeCount == 3 && marc.ChangeCount == 3, all);
        Assert.True(Same());
        Assert.Contains("Marc: Edit Marc", leaDoc.Notes);

        // Léa undoes the last change of the session (Marc's), then redoes it.
        Assert.True(lea.RequestUndo());
        Pump(() => marc.ChangeCount == 4 && lea.ChangeCount == 4, all);
        Assert.True(Same());
        Assert.Equal(new Vector3(10, 0, 0), hostDoc.World.Map.Entities[1].Position);
        Assert.True(lea.RequestUndo(undo: false));
        Pump(() => marc.ChangeCount == 5 && lea.ChangeCount == 5, all);
        Assert.True(Same());

        // The host undoes on its side: everyone follows.
        hostDoc.History.Undo();
        Pump(() => marc.ChangeCount == 6 && lea.ChangeCount == 6, all);
        Assert.True(Same());

        marc.End("Au revoir.");
        Pump(() => host.Participants.Count == 2, host, lea);
        host.End("fin");
        Pump(() => lea.IsOver, lea);
        Assert.Equal("L'hôte a terminé la session.", lea.EndReason);
    }

    [Fact]
    public void Everyone_sees_what_the_others_have_selected()
    {
        var hostDoc = new Doc();
        using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start, port: 47930);
        var (marc, marcDoc) = Guest(host, hostDoc, "Marc");
        var (lea, leaDoc) = Guest(host, hostDoc, "Léa");
        var all = new[] { host, marc, lea };

        List<MapEntity> SeenBy(OnlineSession session, Doc doc, string who) =>
            session.Presence.TryGetValue(who, out var data) ? SelectionCodec.Decode(data, doc.Context!) : [];

        // Marc selects two objects: the host and Léa find the same ones on their map.
        marc.ShareSelection(SelectionCodec.Encode(marcDoc.World.Library, [marcDoc.World.Map.Entities[2], marcDoc.World.Map.Entities[0]]));
        Pump(() => SeenBy(lea, leaDoc, "Marc").Count == 2 && SeenBy(host, hostDoc, "Marc").Count == 2, all);
        Assert.Same(leaDoc.World.Map.Entities[0], SeenBy(lea, leaDoc, "Marc")[1]);

        // The host's own selection reaches the guests too.
        host.ShareSelection(SelectionCodec.Encode(hostDoc.World.Library, [hostDoc.World.Map.Entities[1]]));
        Pump(() => SeenBy(marc, marcDoc, "Hugo").Count == 1, all);
        Assert.Same(marcDoc.World.Map.Entities[1], SeenBy(marc, marcDoc, "Hugo")[0]);

        // Another element (a road node...) instead of objects: its bytes reach the others as they are.
        host.ShareSelection(SelectionCodec.Encode(hostDoc.World.Library, [], [7, 1, 2]));
        Pump(() => marc.Presence.TryGetValue("Hugo", out var d) && SelectionCodec.DecodeItem(d) is [7, 1, 2], all);
        Assert.Empty(SeenBy(marc, marcDoc, "Hugo"));
        Assert.Null(SelectionCodec.DecodeItem(marc.Presence["Marc"]));

        // Nothing selected, or gone: removed from the list.
        marc.ShareSelection(SelectionCodec.Encode(marcDoc.World.Library, []));
        Pump(() => !lea.Presence.ContainsKey("Marc"), all);
        host.ShareSelection(SelectionCodec.Encode(hostDoc.World.Library, [hostDoc.World.Map.Entities[1]]));
        lea.ShareSelection(SelectionCodec.Encode(leaDoc.World.Library, [leaDoc.World.Map.Entities[3]]));
        Pump(() => marc.Presence.ContainsKey("Léa"), all);

        // Cameras: Léa's reaches Marc through the host, the host's reaches both; a newcomer gets those already known.
        lea.ShareCamera([1, 2, 3]);
        host.ShareCamera([9]);
        Pump(() => marc.Cameras.ContainsKey("Léa") && marc.Cameras.ContainsKey("Hugo") && lea.Cameras.ContainsKey("Hugo"), all);
        Assert.Equal([1, 2, 3], marc.Cameras["Léa"]);
        Assert.False(lea.Cameras.ContainsKey("Léa"));
        var (zoe, _) = Guest(host, hostDoc, "Zoé");
        Pump(() => zoe.Cameras.ContainsKey("Léa"), host, marc, lea, zoe);

        lea.End("Au revoir.");
        Pump(() => !marc.Presence.ContainsKey("Léa") && !marc.Cameras.ContainsKey("Léa") && marc.Presence.ContainsKey("Hugo"), host, marc, zoe);
    }

    [Fact]
    public void Files_added_during_the_session_reach_the_guests_with_the_changes_so_far()
    {
        byte[] Zip(params string[] entries)
        {
            using var buffer = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in entries)
                    zip.CreateEntry(entry);
            }
            return buffer.ToArray();
        }
        string prop = Path.GetTempFileName();
        File.WriteAllBytes(prop, [1, 2, 3, 4]);
        try
        {
            var hostDoc = new Doc();
            using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start with { ProjectZip = Zip("projet.json") }, port: 47960);
            var (marc, marcDoc) = Guest(host, hostDoc, "Marc");
            hostDoc.Move(2, new Vector3(4, 4, 4), "Hôte");
            Pump(() => marc.ChangeCount == 1, host, marc);

            host.AddToProject([("stream/prop.ydr", prop)], "nouveaux props");
            Pump(() => marcDoc.Opened == 2 && marc.Status == "Connecté", host, marc);
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(marcDoc.Received!.ProjectZip));
            Assert.NotNull(zip.GetEntry("stream/prop.ydr"));
            Assert.NotNull(zip.GetEntry("projet.json"));
            Assert.Equal(new Vector3(4, 4, 4), marcDoc.World.Map.Entities[2].Position);
        }
        finally
        {
            File.Delete(prop);
        }
    }

    [Fact]
    public void A_change_that_crosses_another_is_refused_and_the_guest_resynced()
    {
        var hostDoc = new Doc();
        using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start, port: 47920);
        var (marc, marcDoc) = Guest(host, hostDoc, "Marc");
        Assert.Equal(1, marcDoc.Opened);

        // Both change the same object before hearing of the other's change: the host's goes first.
        hostDoc.Move(3, new Vector3(1, 1, 1), "Hôte");
        marcDoc.Move(3, new Vector3(9, 9, 9), "Marc");
        Pump(() => marcDoc.Opened == 2 && marc.Status == "Connecté", host, marc);
        Assert.Equal(OnlineEditTests.Snapshot(hostDoc.World), OnlineEditTests.Snapshot(marcDoc.World));
        Assert.Equal(new Vector3(1, 1, 1), marcDoc.World.Map.Entities[3].Position);

        // And it goes on normally.
        marcDoc.Move(2, new Vector3(4, 4, 4), "Marc encore");
        Pump(() => host.ChangeCount == 2 && marc.ChangeCount == 2, host, marc);
        Assert.Equal(OnlineEditTests.Snapshot(hostDoc.World), OnlineEditTests.Snapshot(marcDoc.World));
    }

    [Fact]
    public void Another_version_or_other_game_files_are_refused()
    {
        var hostDoc = new Doc();
        using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start, port: 47940);

        var oldDoc = new Doc();
        using var old = OnlineSession.Join(oldDoc, "Marc", "0.9", $"localhost:{host.Port}");
        Pump(() => old.IsOver, host, old);
        Assert.Contains("Versions différentes", old.EndReason);
        Assert.Empty(host.JoinRequests);

        var otherDoc = new Doc { Fingerprint = "autre" };
        using var other = OnlineSession.Join(otherDoc, "Léa", "1.0", $"[::1]:{host.Port}");
        Pump(() => host.JoinRequests.Count == 1, host, other);
        host.Accept(host.JoinRequests[0]);
        Pump(() => other.IsOver, host, other);
        Assert.Contains("fichiers du jeu", other.EndReason);


        var refusedDoc = new Doc();
        using var refused = OnlineSession.Join(refusedDoc, "Zoé", "1.0", $"127.0.0.1:{host.Port}");
        Pump(() => host.JoinRequests.Count == 1, host, refused);
        host.Refuse(host.JoinRequests[0]);
        Pump(() => refused.IsOver, host, refused);
        Assert.Equal("L'hôte a refusé votre demande.", refused.EndReason);

        using var nobody = OnlineSession.Join(new Doc(), "Max", "1.0", "127.0.0.1:47999");
        // Some machines drop the connection instead of refusing it: the join then gives up after its own 10 s.
        Pump(() => nobody.IsOver, 20_000, nobody);
        Assert.StartsWith("Impossible de rejoindre", nobody.EndReason);
    }

    // True once the host closed the link of a stranger (one that never said a valid hello).
    private static bool ClosedByHost(System.Net.Sockets.TcpClient stranger, OnlineSession host, int withinMs = 5_000)
    {
        var read = stranger.GetStream().ReadAsync(new byte[16]).AsTask();
        var clock = Stopwatch.StartNew();
        while (!read.IsCompleted && clock.ElapsedMilliseconds < withinMs)
        {
            host.Update();
            Thread.Sleep(2);
        }
        return read.IsCompleted && (read.IsFaulted || read.Result == 0);
    }

    [Fact]
    public void A_stranger_announcing_a_huge_message_is_cut_off()
    {
        using var host = OnlineSession.Host(new Doc(), "Hugo", "1.0", Start, port: 47960);
        using var stranger = new System.Net.Sockets.TcpClient("127.0.0.1", host.Port);
        stranger.GetStream().Write(BitConverter.GetBytes(1 << 30));

        Assert.True(ClosedByHost(stranger, host));
        Assert.Empty(host.JoinRequests);
    }

    [Fact]
    public void A_stranger_that_never_says_hello_is_cut_off()
    {
        using var host = OnlineSession.Host(new Doc(), "Hugo", "1.0", Start, port: 47970);
        host.HelloWithin = TimeSpan.FromMilliseconds(200);
        using var stranger = new System.Net.Sockets.TcpClient("127.0.0.1", host.Port);

        Assert.True(ClosedByHost(stranger, host));
    }

    [Fact]
    public void Too_many_waiting_links_are_turned_away()
    {
        using var host = OnlineSession.Host(new Doc(), "Hugo", "1.0", Start, port: 47980);
        var waiting = Enumerable.Range(0, 8).Select(_ => new System.Net.Sockets.TcpClient("127.0.0.1", host.Port)).ToList();
        try
        {
            using var extra = new System.Net.Sockets.TcpClient("127.0.0.1", host.Port);
            Assert.True(ClosedByHost(extra, host));
            Assert.False(ClosedByHost(waiting[0], host, withinMs: 200));
        }
        finally
        {
            waiting.ForEach(w => w.Dispose());
        }
    }

    [Fact]
    public void A_large_project_reaches_the_guest_whole()
    {
        var zip = new byte[5_000_000];
        new Random(1).NextBytes(zip);
        var hostDoc = new Doc();
        using var host = OnlineSession.Host(hostDoc, "Hugo", "1.0", Start with { ProjectZip = zip }, port: 47990);
        var (guest, guestDoc) = Guest(host, hostDoc, "Marc");
        using var _ = guest;

        Assert.Equal(zip, guestDoc.Received?.ProjectZip);
    }

    [Fact]
    public void Addresses_are_read_with_or_without_port()
    {
        Assert.Equal(("192.168.1.20", OnlineSession.DefaultPort), OnlineSession.ParseAddress("192.168.1.20"));
        Assert.Equal(("192.168.1.20", 5000), OnlineSession.ParseAddress(" 192.168.1.20:5000 "));
        Assert.Equal(("pc-de-marc", 5000), OnlineSession.ParseAddress("pc-de-marc:5000"));
        Assert.Equal(("pc-de-marc", OnlineSession.DefaultPort), OnlineSession.ParseAddress("pc-de-marc"));
        Assert.Equal(("::1", 5000), OnlineSession.ParseAddress("[::1]:5000"));
    }
}
