using System.Globalization;
using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Audio;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Native.Audio;

namespace NodeRunner.App.Ui;

// An ambient zone or a static emitter of the game's audio data: its values (editable in GTA V), its sounds to listen to.
internal sealed partial class PropertiesPanel
{
    private const int MaxWavesListed = 60;

    private SoundPlayer? _zonePlayer;
    private AudioSelection? _audioFor;
    private readonly Dictionary<uint, (IReadOnlyList<WaveRef> Waves, bool More)> _soundWaves = new();
    private Task<(string Path, SoundBank Bank)>? _bankLoading;
    private WaveRef _bankLoadingWave;
    private (string Path, SoundBank Bank)? _lastBank;
    private string? _waveError;

    private SoundPlayer ZonePlayer => _zonePlayer ??= new SoundPlayer(state.Sound);

    // The sound of a zone stops when it is no longer selected.
    private void StopZoneSoundIfDeselected()
    {
        if (_audioFor is not null && (state.SelectedAudio is not { } now || AppState.RefOf(now) != AppState.RefOf(_audioFor)))
        {
            StopZoneSound();
            _audioFor = null;
        }
    }

    private void StopZoneSound()
    {
        if (_zonePlayer is { } player && (player.OwnsOutput || player.IsBusy))
            player.Unload();
        _soundWaves.Clear();
        _bankLoading = null;
        _waveError = null;
    }

    // Groups of waves (an ambient rule, the sound of an emitter): a node per group, a play button per wave, and the
    // player above them once a wave is chosen.
    private void DrawSoundList(IReadOnlyList<(string Label, uint Sound)> groups, string id, Func<uint, string> name)
    {
        if (state.World.SoundTree is not { } tree)
        {
            Widgets.Hint(state.World.SoundTreeError is { } error ? L($"Lecture impossible : {error}") : L("Lecture des sons du jeu..."));
            return;
        }
        UpdateBankLoading();
        if (_bankLoading is not null)
            Widgets.Hint(L("Lecture du son..."));
        else if (_waveError is { } waveError)
            WarningText(waveError);
        else if (_zonePlayer is { } player && (player.OwnsOutput || player.IsBusy))
            player.Draw();

        for (int i = 0; i < groups.Count; i++)
        {
            var (label, sound) = groups[i];
            if (!_soundWaves.TryGetValue(sound, out var listed))
                _soundWaves[sound] = listed = sound == 0 ? ([], false) : tree.Waves(sound, MaxWavesListed);
            var (waves, more) = listed;
            if (waves.Count == 0)
            {
                ImGui.Bullet();
                ImGui.TextColored(UiTheme.TextMuted, L($"{label} (aucun son à écouter)"));
                continue;
            }
            string count = more ? L($"{waves.Count}+ sons") : waves.Count == 1 ? L("1 son") : L($"{waves.Count} sons");
            if (!ImGui.TreeNode($"{label}  ({count})###{id}{i}"))
                continue;
            for (int j = 0; j < waves.Count; j++)
            {
                var wave = waves[j];
                bool playing = _zonePlayer?.IsPlaying(wave) == true;
                if (Widgets.IconButton(playing ? Icons.Pause : Icons.Play, $"{id}_{i}_{j}", playing ? L("Pause") : L("Écouter")))
                {
                    if (playing)
                        state.Sound.Pause();
                    else if (Equals(_zonePlayer?.Key, wave) && _zonePlayer!.OwnsOutput)
                        state.Sound.Resume();
                    else
                        PlayWave(tree, wave);
                }
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                string bank = tree.BankPath(wave.Bank) is { } path ? BankLabel(path) : name(wave.Bank);
                ImGui.TextUnformatted($"{bank}  ·  {tree.WaveName(wave) ?? name(wave.Wave)}");
            }
            if (more)
                ImGui.TextDisabled(L($"Seuls les {MaxWavesListed} premiers sons sont listés."));
            ImGui.TreePop();
        }
    }

    // "resident/doors" for x64\audio\sfx\RESIDENT.rpf\doors.awc.
    private static string BankLabel(string path)
    {
        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        string folder = Path.GetFileName(Path.GetDirectoryName(normalized) ?? "");
        if (folder.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            folder = folder[..^4];
        return $"{folder.ToLowerInvariant()}/{Path.GetFileNameWithoutExtension(normalized)}";
    }

    private void PlayWave(SoundTree tree, WaveRef wave)
    {
        if (state.World.Files is not { } files || tree.BankPath(wave.Bank) is not { } path)
            return;
        _waveError = null;
        _bankLoadingWave = wave;
        var cached = _lastBank;
        var reader = new SoundBankReader(files.AudioKey);
        _bankLoading = Task.Run(() =>
        {
            if (cached is { } last && last.Path == path)
                return last;
            var data = files.ReadFile(path) ?? throw new InvalidDataException(L("Fichier introuvable."));
            return (path, reader.Read(data));
        });
    }

    private void UpdateBankLoading()
    {
        if (_bankLoading is not { IsCompleted: true } done)
            return;
        _bankLoading = null;
        if (!done.IsCompletedSuccessfully)
        {
            _waveError = L($"Son illisible : {done.Exception?.GetBaseException().Message}");
            return;
        }
        _lastBank = done.Result;
        var wave = _bankLoadingWave;
        if (done.Result.Bank.Tracks.FirstOrDefault(t => t.Id == wave.TrackId) is { } track)
            ZonePlayer.Load(wave, [track]);
        else
            _waveError = L("Ce son n'est pas dans son fichier .awc.");
    }
    private void DrawAudioPlacement(AudioSelection selection, HashNames names)
    {
        string Name(uint hash) => hash == 0 ? L("aucun")
            : state.World.AudioGameData is { } data ? AudioName(hash, data, names) : names.Describe(hash);
        static string V(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"{v.X:0.00}, {v.Y:0.00}, {v.Z:0.00}");

        if (_audioFor is null || AppState.RefOf(selection) != AppState.RefOf(_audioFor))
        {
            StopZoneSound();
            _audioFor = selection;
        }
        string name = Name(selection.NameHash);
        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextUnformatted(selection.Zone is not null ? L($"{Icons.AudioLines}  Zone d'ambiance {name}") : L($"{Icons.Volume}  Source sonore {name}"));
        ImGui.PopFont();
        Widgets.Hint($"{Icons.File}  {Path.GetFileName(selection.File)}");
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            ImGui.SetTooltip(selection.File);

        var (centre, size) = AudioZoneLayer.Extent(selection);
        if (Widgets.Button(L($"{Icons.Crosshair}  Aller")))
            state.FocusOn(centre, size);
        ImGui.SameLine();
        string copied = state.FormatPosition(centre, null);
        if (Widgets.Button(L($"{Icons.Copy}  Copier la position"), copied))
            ImGui.SetClipboardText(copied);
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.Copy}  Copier le nom"), name))
            ImGui.SetClipboardText(name);
        bool editable = state.CanEditAudio;
        if (editable)
        {
            Widgets.Hint(L("Outil Déplacer : poignées dans la vue 3D (flèches, anneau pour tourner, points pour la taille). ")
                + L("Les changements sont gardés dans le projet (zones-audio.json) au Ctrl+S."), wrap: true);
            bool zoneItem = selection.Zone is not null;
            if (state.IsAudioAdded(selection))
                ImGui.TextColored(UiTheme.Warning, zoneItem ? L("Zone ajoutée par le projet.") : L("Source ajoutée par le projet."));
            else if (state.IsAudioChanged(selection))
            {
                ImGui.TextColored(UiTheme.Warning, L("Modifiée par le projet."));
                ImGui.SameLine();
                if (Widgets.Button(L("Remettre comme dans le jeu")))
                    state.ResetAudio(selection);
            }
            if (Widgets.Button(L($"{Icons.Copy}  Dupliquer")))
                state.DuplicateSelectedAudio();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                ImGui.SetTooltip(L("Ajoute une copie à côté, sous un nouveau nom."));
            ImGui.SameLine();
            if (Widgets.Button(L($"{Icons.Trash}  Supprimer")))
                state.DeleteSelectedAudio();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                ImGui.SetTooltip(zoneItem ? L("Retire la zone : le jeu n'y jouera plus ses sons d'ambiance.")
                    : L("Retire la source : le jeu n'y jouera plus son son."));
        }
        else
            Widgets.Hint(L("Données audio du jeu, en lecture seule."), wrap: true);

        if (selection.Zone is { } zone)
            DrawAmbientZone(zone, Name, V, editable);
        else if (selection.Emitter is { } emitter)
            DrawStaticEmitter(emitter, Name, V, editable);
    }

    // ---- Editable fields: one undo step when a field is released ----

    private AudioSelection? _audioEditStart;

    private void TrackAudio(AudioSelection current, string description)
    {
        if (ImGui.IsItemActivated())
            _audioEditStart = current;
        if (ImGui.IsItemDeactivatedAfterEdit() && _audioEditStart is { } start && state.SelectedAudio is { } now)
        {
            state.PreviewAudio(start);
            state.ChangeAudio(start, now, description);
            _audioEditStart = null;
        }
    }

    // Three coloured fields X / Y / Z; with: the item with the new vector.
    private void Vector3Fields(string label, string? tooltip, string id, Vector3 value, AudioSelection current,
        Func<Vector3, AudioSelection> with, string description, float speed = 0.1f)
    {
        Widgets.Property(label, tooltip);
        float width = Widgets.SplitWidth(3);
        Vector4[] colors = [UiTheme.AxisX, UiTheme.AxisY, UiTheme.AxisZ];
        for (int i = 0; i < 3; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
            float v = value[i];
            if (Widgets.AxisField($"{id}{i}", ref v, colors[i], width, speed, "%.2f"))
            {
                var changed = value;
                changed[i] = MathF.Round(v * 100f) / 100f;
                state.PreviewAudio(with(changed));
            }
            TrackAudio(current, description);
        }
    }

    private void FloatField(string label, string? tooltip, string id, float value, float speed, float min, float max, string format,
        AudioSelection current, Func<float, AudioSelection> with, string description)
    {
        Widgets.Property(label, tooltip);
        ImGui.SetNextItemWidth(-float.Epsilon);
        if (ImGui.DragFloat(id, ref value, speed, min, max, format, ImGuiSliderFlags.AlwaysClamp))
            state.PreviewAudio(with(MathF.Round(value * 100f) / 100f));
        TrackAudio(current, description);
    }

    private void DrawAmbientZone(AmbientZone zone, Func<uint, string> name, Func<Vector3, string> v, bool editable)
    {
        if (Widgets.Section(L("Zone"), "audio_zone_shape") && Widgets.BeginProperties("##audio_zone_shape"))
        {
            var p = zone.Positioning;
            string shape = zone.Shape switch
            {
                AudioZoneShape.Sphere => L("Sphère"),
                AudioZoneShape.Line => L("Ligne"),
                _ => L("Boîte"),
            };
            Widgets.PropertyText(L("Forme"), shape);
            if (editable)
                DrawZoneFields(zone);
            else if (zone.Shape == AudioZoneShape.Line)
            {
                Widgets.PropertyText(L("Début"), v(p.Centre));
                Widgets.PropertyText(L("Fin"), v(p.Size));
            }
            else
            {
                Widgets.PropertyText(L("Centre"), v(p.Centre), L("Là où le jeu place les sons de la zone (zone jaune)."));
                Widgets.PropertyText(zone.Shape == AudioZoneShape.Sphere ? L("Rayon") : L("Taille"),
                    zone.Shape == AudioZoneShape.Sphere ? $"{p.Size.X:0.##} m" : v(p.Size));
                if (zone.Shape == AudioZoneShape.Box)
                    Widgets.PropertyText(L("Rotation"), $"{p.RotationDegrees:0}°");
            }
            if (!editable)
                Widgets.PropertyText(L("Zone d'activation"), $"{v(zone.Activation.Size)} ; {zone.Activation.RotationDegrees:0}°",
                    L("Boîte plus large (contour pâle) où la zone commence à jouer quand le joueur y entre."));
            Widgets.PropertyText(L("Drapeaux"), $"0x{zone.Flags:X8}");
            Widgets.EndProperties();
        }

        if (Widgets.Section(L($"Règles d'ambiance ({zone.Rules.Count})"), "audio_zone_rules"))
        {
            Widgets.Hint(L($"Chaque règle choisit des sons (oiseaux, voitures au loin...) et quand les jouer. Au plus {zone.RulesToPlay} à la fois. Ouvrez une règle pour écouter ses sons."), wrap: true);
            var data = state.World.AudioGameData;
            var groups = new List<(string Label, uint Sound)>();
            foreach (uint hash in zone.Rules)
            {
                if (data?.AmbientRule(hash) is not { } rule)
                {
                    groups.Add((name(hash), 0));
                    continue;
                }
                bool always = rule.StartMinutes == rule.EndMinutes || rule.StartMinutes == 0 && rule.EndMinutes >= 1440;
                groups.Add((always ? name(hash) : L($"{name(hash)}, de {Clock(rule.StartMinutes)} à {Clock(rule.EndMinutes)}"), rule.ChildSound));
            }
            DrawSoundList(groups, "audio_rule", name);
            if (zone.DirectionalAmbiences.Count > 0)
            {
                ImGui.Dummy(new Vector2(0, 2));
                ImGui.TextColored(UiTheme.TextMuted, L("Ambiances directionnelles"));
                foreach (var ambience in zone.DirectionalAmbiences)
                    ImGui.BulletText(L($"{name(ambience.Sound)} (volume {ambience.Volume:0.##})"));
            }
        }

        if (Widgets.Section(L("Réglages"), "audio_zone_settings", defaultOpen: false) && Widgets.BeginProperties("##audio_zone_settings"))
        {
            if (editable)
            {
                var current = new AudioSelection(zone, null);
                FloatField(L("Ville (0 à 1)"), L("Part de ville dans la zone : change l'écho des bruits (tirs, moteurs)."), "##audio_builtup",
                    zone.BuiltUpFactor, 0.01f, 0f, 1f, "%.2f", current, f => new AudioSelection(zone with { BuiltUpFactor = f }, null), L("zone audio : ville"));
                FloatField(L("Piétons min."), L("Densité de piétons à partir de laquelle le bruit de foule commence."), "##audio_minped",
                    zone.MinPedDensity, 0.01f, 0f, 1f, "%.2f", current, f => new AudioSelection(zone with { MinPedDensity = f }, null), L("zone audio : piétons"));
                FloatField(L("Piétons max."), L("Densité de piétons où le bruit de foule est le plus fort."), "##audio_maxped",
                    zone.MaxPedDensity, 0.01f, 0f, 1f, "%.2f", current, f => new AudioSelection(zone with { MaxPedDensity = f }, null), L("zone audio : piétons"));
                Widgets.Property(L("Règles à la fois"), L("Nombre de règles d'ambiance que la zone joue en même temps, au plus."));
                ImGui.SetNextItemWidth(-float.Epsilon);
                int rules = zone.RulesToPlay;
                if (ImGui.DragInt("##audio_rulestoplay", ref rules, 0.1f, 0, 255, "%d", ImGuiSliderFlags.AlwaysClamp))
                    state.PreviewAudio(new AudioSelection(zone with { RulesToPlay = rules }, null));
                TrackAudio(current, L("zone audio : règles à la fois"));
            }
            else
            {
                Widgets.PropertyText(L("Ville (0 à 1)"), $"{zone.BuiltUpFactor:0.##}", L("Part de ville dans la zone : change l'écho des bruits (tirs, moteurs)."));
                Widgets.PropertyText(L("Densité de piétons"), $"{zone.MinPedDensity:0.##} - {zone.MaxPedDensity:0.##}");
            }
            Widgets.PropertyText(L("Bruit de foule"), name(zone.PedWalla));
            Widgets.PropertyText(L("Vent"), name(zone.WindSounds));
            Widgets.PropertyText(L("Règle d'environnement"), name(zone.EnvironmentRule));
            Widgets.PropertyText(L("Scène audio"), name(zone.AudioScene));
            Widgets.EndProperties();
        }
    }

    private static string Clock(int minutes) => $"{minutes / 60 % 24:00}:{minutes % 60:00}";

    private void DrawZoneFields(AmbientZone zone)
    {
        var current = new AudioSelection(zone, null);
        var p = zone.Positioning;
        AudioSelection With(AmbientZone z) => new(z, null);
        if (zone.Shape == AudioZoneShape.Line)
        {
            Vector3Fields(L("Début"), null, "##audio_line_a", p.Centre, current,
                c => With(zone with { Positioning = p with { Centre = c } }), L("zone audio : déplacer un bout"));
            Vector3Fields(L("Fin"), null, "##audio_line_b", p.Size, current,
                c => With(zone with { Positioning = p with { Size = c } }), L("zone audio : déplacer un bout"));
        }
        else
        {
            Vector3Fields(L("Centre"), L("Là où le jeu place les sons de la zone (zone jaune). La zone d'activation suit."), "##audio_centre",
                p.Centre, current, c => With(Editor.AudioZoneEditing.Moved(zone, c - p.Centre)), L("zone audio : déplacer"));
            if (zone.Shape == AudioZoneShape.Sphere)
                FloatField(L("Rayon"), null, "##audio_radius", p.Size.X, 0.1f, Editor.AudioZoneEditing.MinSize, 100000f, "%.2f m", current,
                    r => With(Editor.AudioZoneEditing.Resized(zone, 0, 1, r - p.Size.X)), L("zone audio : changer la taille"));
            else
                Vector3Fields(L("Taille"), L("Largeur, profondeur et hauteur de la boîte, en mètres."), "##audio_size", p.Size, current,
                    size => With(Sized(zone, size)), L("zone audio : changer la taille"));
        }
        if (zone.Shape != AudioZoneShape.Sphere)
        {
            float rotation = zone.Shape == AudioZoneShape.Box ? p.RotationDegrees : zone.Activation.RotationDegrees;
            FloatField(L("Rotation (°)"), L("Tour autour de la verticale, en degrés entiers (le jeu n'en garde pas plus)."), "##audio_rotation",
                rotation, 1f, -360f, 720f, "%.0f°", current, r => With(Editor.AudioZoneEditing.Turned(zone, MathF.Round(r) - rotation)),
                L("zone audio : tourner"));
        }

        bool shared = Editor.AudioZoneEditing.SharesActivation(zone);
        if (shared)
        {
            Widgets.PropertyText(L("Zone d'activation"), L("la même"), L("Où le joueur doit être pour que la zone joue : ici, la zone elle-même."));
            return;
        }
        var a = zone.Activation;
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextColored(UiTheme.TextMuted, L("Zone d'activation"));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            ImGui.SetTooltip(L("Boîte plus large (contour pâle) où la zone commence à jouer quand le joueur y entre."));
        Vector3Fields(L("Centre"), null, "##audio_act_centre", a.Centre, current,
            c => With(zone with { Activation = a with { Centre = c } }), L("zone audio : zone d'activation"));
        if (zone.Shape == AudioZoneShape.Sphere)
            FloatField(L("Rayon"), null, "##audio_act_radius", a.Size.X, 0.1f, Editor.AudioZoneEditing.MinSize, 100000f, "%.2f m", current,
                r => With(zone with { Activation = a with { Size = a.Size with { X = r } } }), L("zone audio : zone d'activation"));
        else
            Vector3Fields(L("Taille"), null, "##audio_act_size", a.Size, current,
                size => With(zone with { Activation = a with { Size = Vector3.Max(size, new Vector3(Editor.AudioZoneEditing.MinSize)) } }),
                L("zone audio : zone d'activation"));
    }

    // The box with a new size around the same centre (the activation box too when it is the same box).
    private static AmbientZone Sized(AmbientZone zone, Vector3 size)
    {
        var positioning = zone.Positioning with { Size = Vector3.Max(size, new Vector3(Editor.AudioZoneEditing.MinSize)) };
        return zone with { Positioning = positioning, Activation = Editor.AudioZoneEditing.SharesActivation(zone) ? positioning : zone.Activation };
    }

    private void DrawStaticEmitter(StaticEmitter emitter, Func<uint, string> name, Func<Vector3, string> v, bool editable)
    {
        if (Widgets.Section(L("Écouter"), "audio_emitter_sounds"))
        {
            if (emitter.RadioStation != 0)
                Widgets.Hint(L("Cette source joue une radio : elle ne peut pas être écoutée ici."), wrap: true);
            if (emitter.ChildSound != 0)
                DrawSoundList([(name(emitter.ChildSound), emitter.ChildSound)], "audio_emitter", name);
        }

        if (Widgets.Section(L("Source"), "audio_emitter") && Widgets.BeginProperties("##audio_emitter"))
        {
            if (editable)
            {
                DrawEmitterFields(emitter);
                Widgets.EndProperties();
                return;
            }
            Widgets.PropertyText(L("Position"), v(emitter.Position));
            if (emitter.RadioStation != 0)
                Widgets.PropertyText(L("Radio"), name(emitter.RadioStation), L("Station de radio jouée par cette source."));
            Widgets.PropertyText(L("Son"), name(emitter.ChildSound));
            Widgets.PropertyText(L("Distance"), L($"{emitter.MinDistance:0.#} à {emitter.MaxDistance:0.#} m"),
                L("Entendu à plein volume jusqu'à la première distance (cercle jaune), plus du tout au-delà de la seconde (cercle pâle)."));
            Widgets.PropertyText(L("Volume"), string.Create(CultureInfo.InvariantCulture, $"{emitter.Volume / 100f:+0.#;-0.#;0} dB"));
            bool always = emitter.StartMinutes == emitter.EndMinutes || emitter.StartMinutes == 0 && emitter.EndMinutes >= 1440;
            Widgets.PropertyText(L("Heures"), always ? L("toujours") : L($"de {Clock(emitter.StartMinutes)} à {Clock(emitter.EndMinutes)}"));
            if (emitter.Interior != 0)
                Widgets.PropertyText(L("Intérieur"), name(emitter.Interior));
            if (emitter.Room != 0)
                Widgets.PropertyText(L("Salle"), name(emitter.Room));
            Widgets.PropertyText(L("Drapeaux"), $"0x{emitter.Flags:X8}");
            Widgets.EndProperties();
        }
    }

    private void DrawEmitterFields(StaticEmitter emitter)
    {
        var current = new AudioSelection(null, emitter);
        AudioSelection With(StaticEmitter e) => new(null, e);
        Vector3Fields(L("Position"), null, "##audio_em_pos", emitter.Position, current, p => With(emitter with { Position = p }),
            L("source sonore : déplacer"));
        FloatField(L("Plein volume jusqu'à"), L("Entendu à plein volume jusqu'à cette distance (cercle jaune)."), "##audio_em_min",
            emitter.MinDistance, 0.1f, 0f, MathF.Max(emitter.MaxDistance, 0f), "%.1f m", current, d => With(emitter with { MinDistance = d }),
            L("source sonore : distance"));
        FloatField(L("Entendu jusqu'à"), L("Plus du tout entendu au-delà de cette distance (cercle pâle)."), "##audio_em_max",
            emitter.MaxDistance, 0.1f, emitter.MinDistance, 10000f, "%.1f m", current, d => With(emitter with { MaxDistance = d }),
            L("source sonore : distance"));
        FloatField(L("Volume (dB)"), L("Plus ou moins fort que le son d'origine, en décibels."), "##audio_em_volume",
            emitter.Volume / 100f, 0.1f, -100f, 24f, "%.1f dB", current, db => With(emitter with { Volume = (int)MathF.Round(db * 100f) }),
            L("source sonore : volume"));
        FloatField(L("De (heure)"), L("Heure où la source commence à jouer (0 et 0 : toujours)."), "##audio_em_start",
            emitter.StartMinutes / 60f, 0.05f, 0f, 24f, "%.2f h", current, h => With(emitter with { StartMinutes = (int)MathF.Round(h * 60f) }),
            L("source sonore : heures"));
        FloatField(L("À (heure)"), L("Heure où la source s'arrête."), "##audio_em_end",
            emitter.EndMinutes / 60f, 0.05f, 0f, 24f, "%.2f h", current, h => With(emitter with { EndMinutes = (int)MathF.Round(h * 60f) }),
            L("source sonore : heures"));
        Widgets.PropertyText(L("Drapeaux"), $"0x{emitter.Flags:X8}");
    }
}
