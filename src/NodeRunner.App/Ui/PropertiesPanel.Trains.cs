using System.Globalization;
using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Trains;

namespace NodeRunner.App.Ui;

// The chosen points of a game train track and their track: values, then changes (GTA V), each one undo step.
internal sealed partial class PropertiesPanel
{
    internal static string TrainNodeKind(int kind) => kind switch
    {
        0 => L("Voie"),
        1 => L("Arrêt en gare"),
        2 => L("Arrêt en gare (type 2)"),
        4 => L("Tunnel"),
        5 => L("Arrêt en gare, en tunnel"),
        _ => L($"Type {kind}"),
    };

    // Heading of a direction as in a FiveM vector4: degrees from north, counter-clockwise.
    private static float HeadingOf(Vector3 direction)
    {
        float degrees = MathF.Atan2(-direction.X, direction.Y) * 180f / MathF.PI;
        return (degrees % 360f + 360f) % 360f;
    }

    private static readonly int[] TrainNodeKinds = [0, 1, 2, 4, 5];

    private TrainTrackState? _trainEditStart;

    private void DrawTrainNode(TrainNodeSelection selection, TrainTrackNode node)
    {
        bool editing = state.CanEditTrains;
        var selected = state.SelectedTrainNodes;
        var track = selection.Track;
        int index = selection.Index;
        float heading = HeadingOf(track.DirectionAt(index));

        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextUnformatted(selected.Count > 1
            ? L($"{Icons.TrainFront}  Voie {track.Number}, {selected.Count} points")
            : L($"{Icons.TrainFront}  Voie {track.Number}, point {index}"));
        ImGui.PopFont();
        Widgets.Hint($"{Icons.File}  {track.ShortName}");
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            ImGui.SetTooltip(track.FileName);

        if (Widgets.Button(L($"{Icons.Crosshair}  Aller au point")))
            state.FocusOn(node.Position, 10f);
        ImGui.SameLine();
        string copied = state.FormatPosition(node.Position, heading);
        if (Widgets.Button(L($"{Icons.Copy}  Copier la position"), copied))
            ImGui.SetClipboardText(copied);
        if (Widgets.Button(L("Point précédent"), L("Le point d'avant sur la voie.")) && index > 0)
            SelectTrainNode(track, index - 1);
        ImGui.SameLine();
        if (Widgets.Button(L("Point suivant"), L("Le point d'après, dans le sens des trains.")) && index + 1 < track.Nodes.Count)
            SelectTrainNode(track, index + 1);
        ImGui.SameLine();
        if (Widgets.Button(L("Gare suivante"), L("Le prochain arrêt en gare sur cette voie, dans le sens des trains."))
            && NextStation(track, index) is { } station)
            SelectTrainNode(track, station);
        if (editing)
        {
            if (Widgets.Button(L($"{Icons.Plus}  Ajouter un point après"), L("Un nouveau point entre celui-ci et le suivant (au bout de la voie : dans son prolongement).")))
                state.InsertTrainNode();
            ImGui.SameLine();
            if (Widgets.Button(selected.Count > 1 ? L($"{Icons.Trash}  Supprimer {selected.Count} points") : L($"{Icons.Trash}  Supprimer le point")))
                state.DeleteTrainNodes();
            Widgets.Hint(L("Ctrl+clic ajoute ou retire un point, glisser dans la vue choisit ceux d'un rectangle. Outil Déplacer : poignées pour déplacer les points choisis."), wrap: true);
        }
        else
        {
            Widgets.Hint(L("Voies ferrées du jeu, en lecture seule."), wrap: true);
        }

        if (Widgets.Section(L("Point"), "train_node") && Widgets.BeginProperties("##train_node"))
        {
            Widgets.PropertyText(L("Numéro"), L($"{index} sur {track.Nodes.Count}"));
            if (editing)
            {
                Widgets.Property(L("Type"), selected.Count > 1 ? L("Pour tous les points choisis.") : L($"Valeur dans le fichier : {node.Kind}"));
                ImGui.SetNextItemWidth(-float.Epsilon);
                if (ImGui.BeginCombo("##train_kind", TrainNodeKind(node.Kind)))
                {
                    foreach (int kind in TrainNodeKinds)
                        if (ImGui.Selectable(TrainNodeKind(kind), kind == node.Kind))
                            state.SetTrainNodeKind(kind);
                    ImGui.EndCombo();
                }
                Widgets.Property(L("Position"), L("Le point choisi en dernier. Ctrl+Z annule."));
                float width = Widgets.SplitWidth(3);
                var position = node.Position;
                for (int axis = 0; axis < 3; axis++)
                {
                    if (axis > 0)
                        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
                    float value = axis == 0 ? position.X : axis == 1 ? position.Y : position.Z;
                    var color = axis == 0 ? UiTheme.AxisX : axis == 1 ? UiTheme.AxisY : UiTheme.AxisZ;
                    if (Widgets.AxisField($"##train_pos{axis}", ref value, color, width, 0.05f, "%.2f"))
                    {
                        var moved = axis == 0 ? position with { X = value } : axis == 1 ? position with { Y = value } : position with { Z = value };
                        var start = _trainEditStart ?? track.State;
                        var at = start.Nodes[index].Position;
                        state.PreviewTrainTrack(track.Number, start with { Nodes = TrainTrackEditing.Move(start.Nodes, [index], moved - at) });
                    }
                    TrackTrainEdit(track, L($"voie {track.Number} : position du point {index}"));
                }
            }
            else
            {
                Widgets.PropertyText(L("Type"), TrainNodeKind(node.Kind), L($"Valeur dans le fichier : {node.Kind}"));
                var p = node.Position;
                Widgets.PropertyText(L("Position"), string.Create(CultureInfo.InvariantCulture, $"{p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}"));
            }
            Widgets.PropertyText(L("Sens des trains"), string.Create(CultureInfo.InvariantCulture, $"{heading:0.0}°"),
                L("Cap vers le point suivant, comme le 4e nombre d'un vector4."));
            Widgets.EndProperties();
        }

        if (Widgets.Section(L("Voie"), "train_track") && Widgets.BeginProperties("##train_track"))
        {
            string yes = L("oui"), no = L("non");
            Widgets.PropertyText(L("Fichier"), track.ShortName, track.FileName);
            Widgets.PropertyText(L("Trains"), track.ConfigName, L("Groupe de trains de trains.xml qui roulent sur cette voie."));
            if (editing)
            {
                var current = track.State;
                Widgets.Property(L("Vitesse"), string.Create(CultureInfo.InvariantCulture, $"{track.Speed * 3.6f:0} km/h"));
                ImGui.SetNextItemWidth(-float.Epsilon);
                float speed = track.Speed;
                if (ImGui.DragFloat("##train_speed", ref speed, 0.1f, 0f, 100f, "%.1f m/s", ImGuiSliderFlags.AlwaysClamp))
                    state.PreviewTrainTrack(track.Number, current with { Speed = MathF.Round(speed * 10f) / 10f });
                TrackTrainEdit(track, L($"voie {track.Number} : vitesse"));
                Widgets.Property(L("Distance de freinage"));
                ImGui.SetNextItemWidth(-float.Epsilon);
                float braking = track.BrakingDistance;
                if (ImGui.DragFloat("##train_braking", ref braking, 0.5f, 0f, 1000f, "%.1f m", ImGuiSliderFlags.AlwaysClamp))
                    state.PreviewTrainTrack(track.Number, current with { BrakingDistance = MathF.Round(braking * 10f) / 10f });
                TrackTrainEdit(track, L($"voie {track.Number} : distance de freinage"));
                TrainFlag(track, L("Arrêts en gare (solo)"), null, current.StopsAtStations, v => current with { StopsAtStations = v }, "##train_stops");
                TrainFlag(track, L("Arrêts en gare (multijoueur)"), null, current.MultiplayerStopsAtStations,
                    v => current with { MultiplayerStopsAtStations = v }, "##train_mpstops");
                TrainFlag(track, L("Aller-retour"), L("Oui : au bout de la voie, le train repart dans l'autre sens au lieu de boucler."), current.IsPingPong,
                    v => current with { IsPingPong = v }, "##train_pingpong");
            }
            else
            {
                Widgets.PropertyText(L("Vitesse"), string.Create(CultureInfo.InvariantCulture, $"{track.Speed:0.#} m/s ({track.Speed * 3.6f:0} km/h)"));
                Widgets.PropertyText(L("Distance de freinage"), string.Create(CultureInfo.InvariantCulture, $"{track.BrakingDistance:0.#} m"));
                Widgets.PropertyText(L("Arrêts en gare (solo)"), track.StopsAtStations ? yes : no);
                Widgets.PropertyText(L("Arrêts en gare (multijoueur)"), track.MultiplayerStopsAtStations ? yes : no);
                Widgets.PropertyText(L("Aller-retour"), track.IsPingPong ? yes : no,
                    L("Oui : au bout de la voie, le train repart dans l'autre sens au lieu de boucler."));
            }
            Widgets.PropertyText(L("Boucle"), track.IsLoop ? yes : no, L("Le dernier point rejoint le premier."));
            Widgets.PropertyText(L("Points"), Widgets.Count(track.Nodes.Count));
            Widgets.PropertyText(L("Arrêts"), Widgets.Count(track.Nodes.Count(n => n.IsStation)));
            Widgets.PropertyText(L("Longueur"), string.Create(CultureInfo.InvariantCulture, $"{track.Length / 1000f:0.0} km"));
            Widgets.EndProperties();
        }
        if (editing && state.IsTrainTrackChanged(track.Number))
        {
            if (Widgets.Button(L("Remettre la voie comme dans le jeu")))
                state.ResetTrainTrack(track.Number);
            Widgets.Hint(L("Les changements des voies sont gardés dans le projet (voies-ferrees.json) au Ctrl+S."), wrap: true);
        }
    }

    private void TrainFlag(TrainTrack track, string label, string? tooltip, bool value, Func<bool, TrainTrackState> with, string id)
    {
        Widgets.Property(label, tooltip);
        if (ImGui.Checkbox(id, ref value))
            state.ChangeTrainTrack(track.Number, track.State, with(value), L($"voie {track.Number} : {label}"));
    }

    // Called after a field: remembers the track when it is grabbed, records an undo step when it is released.
    private void TrackTrainEdit(TrainTrack track, string description)
    {
        if (ImGui.IsItemActivated())
            _trainEditStart = track.State;
        if (ImGui.IsItemDeactivated() && _trainEditStart is { } start)
        {
            _trainEditStart = null;
            if (state.SelectedTrainTrack is { } now && !now.State.Equals(start))
            {
                var after = now.State;
                // Already shown: put back the start, then the change as one step.
                state.PreviewTrainTrack(track.Number, start);
                state.ChangeTrainTrack(track.Number, start, after, description);
            }
        }
    }

    private void SelectTrainNode(TrainTrack track, int index)
    {
        state.SelectedTrainNode = new TrainNodeSelection(track, index);
        state.FocusOn(track.Nodes[index].Position, 10f);
    }

    // The next station stop after a point, going round a looped track.
    private static int? NextStation(TrainTrack track, int index)
    {
        int count = track.Nodes.Count;
        for (int step = 1; step < count; step++)
        {
            int i = index + step;
            if (i >= count)
            {
                if (!track.IsLoop)
                    return null;
                i -= count;
            }
            // Leaving a stop: its own following points are skipped.
            if (track.Nodes[i].IsStation && !(step == 1 && track.Nodes[index].IsStation))
                return i;
        }
        return null;
    }
}
