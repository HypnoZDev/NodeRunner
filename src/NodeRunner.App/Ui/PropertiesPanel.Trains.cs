using System.Globalization;
using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Trains;

namespace NodeRunner.App.Ui;

// A point of a game train track and its track, read-only.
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

    private void DrawTrainNode(TrainNodeSelection selection, TrainTrackNode node)
    {
        var track = selection.Track;
        int index = selection.Index;
        float heading = HeadingOf(track.DirectionAt(index));

        ImGui.PushFont(UiTheme.SemiboldFont);
        ImGui.TextUnformatted(L($"{Icons.TrainFront}  Voie {track.Number}, point {index}"));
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
        Widgets.Hint(L("Voies ferrées du jeu, en lecture seule."), wrap: true);

        if (Widgets.Section(L("Point"), "train_node") && Widgets.BeginProperties("##train_node"))
        {
            Widgets.PropertyText(L("Numéro"), L($"{index} sur {track.Nodes.Count}"));
            Widgets.PropertyText(L("Type"), TrainNodeKind(node.Kind), L($"Valeur dans le fichier : {node.Kind}"));
            var p = node.Position;
            Widgets.PropertyText(L("Position"), string.Create(CultureInfo.InvariantCulture, $"{p.X:0.00}, {p.Y:0.00}, {p.Z:0.00}"));
            Widgets.PropertyText(L("Sens des trains"), string.Create(CultureInfo.InvariantCulture, $"{heading:0.0}°"),
                L("Cap vers le point suivant, comme le 4e nombre d'un vector4."));
            Widgets.EndProperties();
        }

        if (Widgets.Section(L("Voie"), "train_track") && Widgets.BeginProperties("##train_track"))
        {
            string yes = L("oui"), no = L("non");
            Widgets.PropertyText(L("Fichier"), track.ShortName, track.FileName);
            Widgets.PropertyText(L("Trains"), track.ConfigName, L("Groupe de trains de trains.xml qui roulent sur cette voie."));
            Widgets.PropertyText(L("Vitesse"), string.Create(CultureInfo.InvariantCulture, $"{track.Speed:0.#} m/s ({track.Speed * 3.6f:0} km/h)"));
            Widgets.PropertyText(L("Distance de freinage"), string.Create(CultureInfo.InvariantCulture, $"{track.BrakingDistance:0.#} m"));
            Widgets.PropertyText(L("Arrêts en gare (solo)"), track.StopsAtStations ? yes : no);
            Widgets.PropertyText(L("Arrêts en gare (multijoueur)"), track.MultiplayerStopsAtStations ? yes : no);
            Widgets.PropertyText(L("Aller-retour"), track.IsPingPong ? yes : no,
                L("Oui : au bout de la voie, le train repart dans l'autre sens au lieu de boucler."));
            Widgets.PropertyText(L("Boucle"), track.IsLoop ? yes : no, L("Le dernier point rejoint le premier."));
            Widgets.PropertyText(L("Points"), Widgets.Count(track.Nodes.Count));
            Widgets.PropertyText(L("Arrêts"), Widgets.Count(track.Nodes.Count(n => n.IsStation)));
            Widgets.PropertyText(L("Longueur"), string.Create(CultureInfo.InvariantCulture, $"{track.Length / 1000f:0.0} km"));
            Widgets.EndProperties();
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
