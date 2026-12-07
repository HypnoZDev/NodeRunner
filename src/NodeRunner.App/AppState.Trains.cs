using System.Numerics;
using NodeRunner.App.World;
using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Trains;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    // Hand changes to the game's train tracks.
    public TrainEdits TrainEdits { get; private set; } = new();

    public bool TrainsPending => TrainEdits.Revision != _savedTrainRevision;

    public bool CanEditTrains => Features.Editing && !IsOtherGame;

    private int _savedTrainRevision;
    private (TrainTrackSet? Game, int Revision, TrainTrackSet? Shown) _shownTrains;

    // The game's tracks with the project's changes; null until they are read.
    public TrainTrackSet? TrainTracks
    {
        get
        {
            if (World.TrainTracks is not { } game)
                return null;
            if (_shownTrains.Game != game || _shownTrains.Revision != TrainEdits.Revision)
                _shownTrains = (game, TrainEdits.Revision, game.With(TrainEdits));
            return _shownTrains.Shown;
        }
    }

    // ---- Selection: points of one track, the last one chosen first ----

    private int _trainTrack;
    private List<int> _trainIndices = [];
    private TrainTrackSet? _trainSelectionGame;

    // The point chosen last. Forgotten when the tracks are read again.
    public TrainNodeSelection? SelectedTrainNode
    {
        get => _trainTrack > 0 && SelectedTrainTrack is { } track && _trainIndices.Count > 0 && _trainIndices[^1] < track.Nodes.Count
            ? new TrainNodeSelection(track, _trainIndices[^1])
            : null;
        set
        {
            _trainIndices = value is null ? [] : [TrainTrackEditing.Canonical(value.Track.Nodes, value.Index)];
            _trainTrack = value?.Track.Number ?? 0;
            _trainSelectionGame = value is null ? null : World.TrainTracks;
        }
    }

    public TrainTrack? SelectedTrainTrack =>
        _trainTrack > 0 && _trainSelectionGame is { } game && game == World.TrainTracks ? TrainTracks?.Track(_trainTrack) : null;

    // The selected points of the selected track that still exist.
    public IReadOnlyList<int> SelectedTrainNodes =>
        SelectedTrainTrack is { } track ? _trainIndices.Where(i => i < track.Nodes.Count).ToList() : [];

    // Ctrl / Shift + click: adds or takes away a point of the same track (another track starts again).
    public void ToggleTrainNode(TrainNodeSelection node)
    {
        int index = TrainTrackEditing.Canonical(node.Track.Nodes, node.Index);
        if (SelectedTrainTrack?.Number != node.Track.Number)
        {
            Select(null);
            SelectedTrainNode = node;
            return;
        }
        if (!_trainIndices.Remove(index))
            _trainIndices.Add(index);
        else if (_trainIndices.Count == 0)
            SelectedTrainNode = null;
    }

    public void SelectTrainNodes(TrainTrack track, IEnumerable<int> indices, bool add)
    {
        if (!add || SelectedTrainTrack?.Number != track.Number)
        {
            Select(null);
            SelectedTrainNode = new TrainNodeSelection(track, 0);
            _trainIndices.Clear();
        }
        foreach (int i in indices.Select(i => TrainTrackEditing.Canonical(track.Nodes, i)))
            if (!_trainIndices.Contains(i))
                _trainIndices.Add(i);
        if (_trainIndices.Count == 0)
            SelectedTrainNode = null;
    }

    private void SetTrainIndices(IEnumerable<int> indices) => _trainIndices = [.. indices];

    // ---- Changes ----

    private void LoadTrainEdits()
    {
        TrainEdits = new TrainEdits();
        if (Project is { } project && Path.Combine(project.Folder, TrainEdits.FileName) is var file && File.Exists(file))
        {
            try
            {
                TrainEdits = TrainEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{TrainEdits.FileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedTrainRevision = TrainEdits.Revision;
    }

    private void SaveTrainEdits(MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        PlanTrainEdits(batch);
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{TrainEdits.FileName} : {ex.Message}");
        }
    }

    // voies-ferrees.json goes into the project (the track files themselves go into the resource at the FiveM export).
    private void PlanTrainEdits(FileBatch batch)
    {
        if (Project is not { } project)
            return;
        string file = Path.Combine(project.Folder, TrainEdits.FileName);
        if (TrainEdits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, TrainEdits.ToJson(n => World.TrainTracks?.Track(n)?.ShortName ?? ""));
    }

    public bool IsTrainTrackChanged(int track) => TrainEdits.TryGet(track, out _);

    // The changed tracks as they will be exported, by number; null when none (or the tracks are not read).
    public IReadOnlyList<TrainTrack>? TrainTracksToExport =>
        TrainEdits.IsEmpty || TrainTracks is not { } shown ? null
        : shown.Tracks.Where(t => TrainEdits.TryGet(t.Number, out _)).OrderBy(t => t.Number).ToList() is { Count: > 0 } changed ? changed : null;

    // New settings and points for a track, as one undo step.
    public void ChangeTrainTrack(int number, TrainTrackState before, TrainTrackState after, string description)
    {
        if (!CanEditTrains || World.TrainTracks?.Track(number) is not { } game || before.Equals(after))
            return;
        var original = game.State;
        TrainTrackState? Stored(TrainTrackState state) => state.Equals(original) ? null : state;
        var edit = new TrainTrackEdit(TrainEdits, number, Stored(before), Stored(after), description);
        edit.Redo();
        History.Add(edit);
    }

    // Live change while the points are dragged (no undo step: ChangeTrainTrack is called on release).
    public void PreviewTrainTrack(int number, TrainTrackState state)
    {
        if (World.TrainTracks?.Track(number) is { } game)
            TrainEdits.Set(number, state.Equals(game.State) ? null : state);
    }

    public void ResetTrainTrack(int number)
    {
        if (World.TrainTracks?.Track(number) is { } game && TrainTracks?.Track(number) is { } current)
        {
            ChangeTrainTrack(number, current.State, game.State, L($"voie {number} : remise comme dans le jeu"));
            SetTrainIndices(SelectedTrainNodes.Where(i => i < game.Nodes.Count));
        }
    }

    public void MoveTrainNodes(Vector3 delta, string description)
    {
        if (SelectedTrainTrack is not { } track || SelectedTrainNodes is not { Count: > 0 } indices || delta == Vector3.Zero)
            return;
        var before = track.State;
        ChangeTrainTrack(track.Number, before, before with { Nodes = TrainTrackEditing.Move(before.Nodes, indices, delta) }, description);
    }

    public void SetTrainNodePosition(Vector3 position)
    {
        if (SelectedTrainNode is { Node: { } node })
            MoveTrainNodes(position - node.Position, L("voie ferrée : position d'un point"));
    }

    public void SetTrainNodeKind(int kind)
    {
        if (SelectedTrainTrack is not { } track || SelectedTrainNodes is not { Count: > 0 } indices)
            return;
        var before = track.State;
        ChangeTrainTrack(track.Number, before, before with { Nodes = TrainTrackEditing.SetKind(before.Nodes, indices, kind) },
            indices.Count == 1 ? L($"voie {track.Number} : type du point {indices[0]}") : L($"voie {track.Number} : type de {indices.Count} points"));
    }

    // A new point after the one chosen last, selected.
    public void InsertTrainNode()
    {
        if (SelectedTrainNode is not { } selection)
            return;
        var before = selection.Track.State;
        int index = selection.Index;
        // A loop's first point is also its last: the new point goes after it at the start.
        ChangeTrainTrack(selection.Track.Number, before, before with { Nodes = TrainTrackEditing.InsertAfter(before.Nodes, index) },
            L($"voie {selection.Track.Number} : ajouter un point"));
        SetTrainIndices([index + 1]);
    }

    public void DeleteTrainNodes()
    {
        if (SelectedTrainTrack is not { } track || SelectedTrainNodes is not { Count: > 0 } indices)
            return;
        var before = track.State;
        if (TrainTrackEditing.Delete(before.Nodes, indices) is not { } left)
        {
            Notify(L("Une voie doit garder au moins 2 points (3 pour une boucle)."), warning: true);
            return;
        }
        int first = indices.Min();
        ChangeTrainTrack(track.Number, before, before with { Nodes = left },
            indices.Count == 1 ? L($"voie {track.Number} : supprimer le point {indices[0]}") : L($"voie {track.Number} : supprimer {indices.Count} points"));
        SetTrainIndices([Math.Clamp(first - 1, 0, left.Length - 1)]);
        NotifyUndoable(indices.Count == 1 ? L("Point de la voie supprimé. Ctrl+Z pour annuler.") : L($"{indices.Count} points de la voie supprimés. Ctrl+Z pour annuler."));
    }

    public void ChangeTrainSettings(TrainTrackState after, string description)
    {
        if (SelectedTrainTrack is { } track)
            ChangeTrainTrack(track.Number, track.State, after, description);
    }
}
