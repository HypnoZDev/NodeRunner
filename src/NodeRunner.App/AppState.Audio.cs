using NodeRunner.App.World;
using NodeRunner.Data.Audio;
using NodeRunner.Data.FileSystem;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class AppState
{
    // Hand changes to the game's ambient zones and static emitters.
    public AudioEdits AudioEdits { get; private set; } = new();

    public bool AudioPending => AudioEdits.Revision != _savedAudioRevision;

    public bool CanEditAudio => Features.Editing && !IsOtherGame && World.AudioGameData is not null;

    private int _savedAudioRevision;
    private (AudioGameData? Game, AudioEdits? Edits, int Revision, List<AmbientZone> Zones, List<StaticEmitter> Emitters) _shownAudio =
        (null, null, -1, [], []);

    // The game's zones and emitters with the project's changes; empty until the audio data is read.
    public (IReadOnlyList<AmbientZone> Zones, IReadOnlyList<StaticEmitter> Emitters) ShownAudio
    {
        get
        {
            if (World.AudioGameData is not { } game)
                return ([], []);
            if (_shownAudio.Game != game || _shownAudio.Edits != AudioEdits || _shownAudio.Revision != AudioEdits.Revision)
                _shownAudio = (game, AudioEdits, AudioEdits.Revision, AudioEdits.Apply(game.AmbientZones), AudioEdits.Apply(game.StaticEmitters));
            return (_shownAudio.Zones, _shownAudio.Emitters);
        }
    }

    // Identity of the shown zones and emitters: changes when an item is changed, added or deleted.
    public (AudioGameData? Game, AudioEdits Edits, int Revision) AudioShownStamp => (World.AudioGameData, AudioEdits, AudioEdits.Revision);

    // The item with the project's changes; null if it does not exist (any more).
    public AudioSelection? CurrentAudio(AudioSelection selection)
    {
        if (World.AudioGameData is not { } game)
            return null;
        if (selection.Zone is { } zone)
        {
            var item = new AudioItemRef(AudioItemKind.Zone, zone.NameHash);
            if (AudioEdits.IsDeleted(item))
                return null;
            return (AudioEdits.Zones.GetValueOrDefault(zone.NameHash) ?? game.Zone(zone.NameHash)) is { } current
                ? new AudioSelection(current, null) : null;
        }
        var emitter = selection.Emitter!;
        var emitterItem = new AudioItemRef(AudioItemKind.Emitter, emitter.NameHash);
        if (AudioEdits.IsDeleted(emitterItem))
            return null;
        return (AudioEdits.Emitters.GetValueOrDefault(emitter.NameHash) ?? game.Emitter(emitter.NameHash)) is { } now
            ? new AudioSelection(null, now) : null;
    }

    public static AudioItemRef RefOf(AudioSelection selection) => selection.Zone is { } zone
        ? new AudioItemRef(AudioItemKind.Zone, zone.NameHash)
        : new AudioItemRef(AudioItemKind.Emitter, selection.Emitter!.NameHash);

    public bool IsAudioChanged(AudioSelection selection) => AudioEdits.IsChanged(RefOf(selection));

    private void LoadAudioEdits()
    {
        AudioEdits = new AudioEdits();
        if (Project is { } project && Path.Combine(project.Folder, AudioEdits.FileName) is var file && File.Exists(file))
        {
            try
            {
                AudioEdits = AudioEdits.FromJson(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                Diagnostics.ErrorLog.Add(L("Projet"), L($"{AudioEdits.FileName} illisible : {ex.Message}"), ex);
            }
        }
        _savedAudioRevision = AudioEdits.Revision;
        LearnAddedAudioNames();
    }

    private void SaveAudioEdits(MapFileSaver.Report report)
    {
        var batch = new FileBatch();
        PlanAudioEdits(batch);
        try
        {
            batch.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Errors.Add($"{AudioEdits.FileName} : {ex.Message}");
        }
    }

    // zones-audio.json goes into the project (the game data file itself goes into the resource at the FiveM export).
    private void PlanAudioEdits(FileBatch batch)
    {
        if (Project is not { } project)
            return;
        string file = Path.Combine(project.Folder, AudioEdits.FileName);
        if (AudioEdits.IsEmpty)
            batch.Delete(file);
        else
            batch.WriteText(file, AudioEdits.ToJson());
    }

    // How the project would hold an item with these values: nothing stored when they are the game's.
    private AudioState StoredAudio(AudioSelection values)
    {
        var game = World.AudioGameData;
        if (values.Zone is { } zone)
            return AudioEdits.Same(game?.Zone(zone.NameHash), zone) ? AudioState.Unchanged : new AudioState(zone, null, false);
        var emitter = values.Emitter!;
        return AudioEdits.Same(game?.Emitter(emitter.NameHash), emitter) ? AudioState.Unchanged : new AudioState(null, emitter, false);
    }

    // New values for a zone or an emitter (the same one before and after), as one undo step.
    public void ChangeAudio(AudioSelection before, AudioSelection after, string description)
    {
        if (!CanEditAudio || RefOf(before) != RefOf(after) || CurrentAudio(before) is null)
            return;
        var from = StoredAudio(before);
        var to = StoredAudio(after);
        if (from.Equals(to))
            return;
        var edit = new AudioItemEdit(AudioEdits, RefOf(after), from, to, description);
        edit.Redo();
        History.Add(edit);
    }

    // Live change while a field or a handle is dragged (no undo step: ChangeAudio is called on release).
    public void PreviewAudio(AudioSelection values)
    {
        if (CanEditAudio && CurrentAudio(values) is not null)
            AudioEdits.Set(RefOf(values), StoredAudio(values));
    }

    // Puts the item back as the game has it.
    public void ResetAudio(AudioSelection selection)
    {
        if (World.AudioGameData is not { } game || CurrentAudio(selection) is not { } current)
            return;
        AudioSelection? original = selection.Zone is { } zone
            ? game.Zone(zone.NameHash) is { } z ? new AudioSelection(z, null) : null
            : game.Emitter(selection.Emitter!.NameHash) is { } e ? new AudioSelection(null, e) : null;
        if (original is not null)
            ChangeAudio(current, original, selection.Zone is not null ? L("zone audio : remise comme dans le jeu") : L("source sonore : remise comme dans le jeu"));
    }

    // ---- Adding and deleting ----

    private const int MaxAddedAudioNames = 999;

    // An item the game does not have (added by the project).
    public bool IsAudioAdded(AudioSelection selection) => World.AudioGameData is { } game
        && (selection.Zone is { } zone ? game.Zone(zone.NameHash) is null : game.Emitter(selection.Emitter!.NameHash) is null);

    private string AddedAudioName(AudioItemKind kind, int number) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Project?.ResourceName ?? "noderunner"}_{(kind == AudioItemKind.Zone ? "zone" : "source")}_{number:00}");

    // The names given to added items are made from the project: taught to the names so that they read in the panels.
    private void LearnAddedAudioNames()
    {
        if (World.Names is not { } names || Project is null)
            return;
        int last = Math.Min(MaxAddedAudioNames, AudioEdits.Count + 50);
        for (int i = 1; i <= last; i++)
        {
            names.Add(AddedAudioName(AudioItemKind.Zone, i));
            names.Add(AddedAudioName(AudioItemKind.Emitter, i));
        }
    }

    // The first free name: neither the game's nor one of the project's.
    private uint? FreeAudioName(AudioItemKind kind)
    {
        if (World.AudioGameData is not { } game)
            return null;
        for (int i = 1; i <= MaxAddedAudioNames; i++)
        {
            string name = AddedAudioName(kind, i);
            uint hash = Data.Hashing.Joaat.Hash(name);
            bool taken = kind == AudioItemKind.Zone
                ? game.Zone(hash) is not null || AudioEdits.Zones.ContainsKey(hash)
                : game.Emitter(hash) is not null || AudioEdits.Emitters.ContainsKey(hash);
            if (!taken && !AudioEdits.IsDeleted(new AudioItemRef(kind, hash)))
            {
                World.Names?.Add(name);
                return hash;
            }
        }
        return null;
    }

    // Ground in front of the camera.
    private System.Numerics.Vector3 AudioSpotAhead(float distance)
    {
        var forward = Camera.Forward with { Z = 0 };
        forward = forward.LengthSquared() > 1e-6f ? System.Numerics.Vector3.Normalize(forward) : System.Numerics.Vector3.UnitY;
        var point = Camera.Position + forward * distance;
        return point with { Z = GroundHeightAt(point) ?? Camera.Position.Z - 5f };
    }

    private bool ReadyToAddAudio()
    {
        Notice = null;
        if (!CanEditAudio)
        {
            Notify(L("Les données audio du jeu ne sont pas encore lues."), warning: true);
            return false;
        }
        if (Project is null)
        {
            Notify(L("Ouvre ou crée d'abord un projet : les zones audio ajoutées sont gardées dans le projet."), warning: true);
            return false;
        }
        return true;
    }

    // A box zone in front of the camera, with the sounds (rules) of the nearest zone of the world.
    public void AddAudioZone()
    {
        if (!ReadyToAddAudio())
            return;
        var spot = AudioSpotAhead(20f);
        var model = ShownAudio.Zones.Where(z => z.Rules.Count > 0)
            .MinBy(z => System.Numerics.Vector3.DistanceSquared(z.Positioning.Centre, spot));
        if (model is null || FreeAudioName(AudioItemKind.Zone) is not { } name)
            return;
        var box = new AudioZoneVolume(spot with { Z = spot.Z + 5f }, new System.Numerics.Vector3(20f, 20f, 10f), 0f);
        AddAudio(new AudioSelection(model with { NameHash = name, Shape = AudioZoneShape.Box, Activation = box, Positioning = box, File = "" }, null),
            L("zone audio : ajouter"));
        SetLayerVisible(AudioZoneLayer.ZonesLayerName, true);
    }

    // A sound source in front of the camera, a copy of the nearest one of the world (same sound).
    public void AddAudioEmitter()
    {
        if (!ReadyToAddAudio())
            return;
        var spot = AudioSpotAhead(10f);
        var model = ShownAudio.Emitters.Where(e => e.Interior == 0)
            .MinBy(e => System.Numerics.Vector3.DistanceSquared(e.Position, spot));
        if (model is null || FreeAudioName(AudioItemKind.Emitter) is not { } name)
            return;
        AddAudio(new AudioSelection(null, model with { NameHash = name, Position = spot with { Z = spot.Z + 1.5f }, File = "" }),
            L("source sonore : ajouter"));
        SetLayerVisible(AudioZoneLayer.EmittersLayerName, true);
    }

    // A copy of the selected item next to it.
    public void DuplicateSelectedAudio()
    {
        if (SelectedAudio is not { } selected || !ReadyToAddAudio())
            return;
        if (selected.Zone is { } zone)
        {
            if (FreeAudioName(AudioItemKind.Zone) is not { } name)
                return;
            var (_, size) = AudioZoneLayer.Extent(selected);
            var offset = new System.Numerics.Vector3(Math.Max(5f, size), 0f, 0f);
            var moved = AudioZoneEditing.Moved(zone, offset) with { NameHash = name, File = "" };
            AddAudio(new AudioSelection(moved, null), L("zone audio : dupliquer"));
        }
        else if (selected.Emitter is { } emitter && FreeAudioName(AudioItemKind.Emitter) is { } name)
            AddAudio(new AudioSelection(null, emitter with { NameHash = name, Position = emitter.Position + new System.Numerics.Vector3(3f, 0f, 0f), File = "" }),
                L("source sonore : dupliquer"));
    }

    private void AddAudio(AudioSelection item, string description)
    {
        var edit = new AudioItemEdit(AudioEdits, RefOf(item), AudioState.Unchanged, StoredAudio(item), description);
        edit.Redo();
        History.Add(edit);
        Select(null);
        SelectedAudio = item;
    }

    // An added item is taken out of the project; one of the game is marked deleted.
    public void DeleteSelectedAudio()
    {
        if (!CanEditAudio || SelectedAudio is not { } selected)
            return;
        var item = RefOf(selected);
        var after = IsAudioAdded(selected) ? AudioState.Unchanged : new AudioState(null, null, true);
        var edit = new AudioItemEdit(AudioEdits, item, AudioEdits.StateOf(item), after,
            selected.Zone is not null ? L("zone audio : supprimer") : L("source sonore : supprimer"));
        edit.Redo();
        History.Add(edit);
        SelectedAudio = null;
    }

    // Chooses a zone or a source and brings the camera to it (the layer shown).
    public void ShowAudio(AudioItemRef item)
    {
        var (zones, emitters) = ShownAudio;
        AudioSelection? found = item.Kind == AudioItemKind.Zone
            ? zones.FirstOrDefault(z => z.NameHash == item.Name) is { } zone ? new AudioSelection(zone, null) : null
            : emitters.FirstOrDefault(e => e.NameHash == item.Name) is { } emitter ? new AudioSelection(null, emitter) : null;
        if (found is null)
            return;
        SetLayerVisible(item.Kind == AudioItemKind.Zone ? AudioZoneLayer.ZonesLayerName : AudioZoneLayer.EmittersLayerName, true);
        Select(null);
        SelectedAudio = found;
        var (centre, size) = AudioZoneLayer.Extent(found);
        FocusOn(centre, MathF.Min(MathF.Max(size, 5f), 400f));
    }
}
