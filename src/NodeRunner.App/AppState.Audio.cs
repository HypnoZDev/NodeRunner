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
}
