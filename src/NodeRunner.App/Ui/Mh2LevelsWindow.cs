using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Native.Manhunt2;

namespace NodeRunner.App.Ui;

// Manhunt 2's levels, each a world of its own: the list in the order of the game, the one shown marked; a click opens
// another (its camera starts where the player does).
internal sealed class Mh2LevelsWindow(AppState state)
{
    public const string Title = $"{Icons.MapPinned}  Niveaux###Mh2Levels";

    private bool _open;
    private bool _focus;
    private bool _offered;
    // The level asked for: kept in the settings once it is shown, not before (it may fail).
    private string? _asked;

    public void Open() => _open = _focus = true;

    public void Toggle()
    {
        _open = !_open;
        _focus = _open;
    }

    // "01 · Escape Asylum" for the level shown, "" before the first one is read.
    public static string Shown(AppState state) =>
        state.Manhunt2.Level is { } level ? Label(level.Name) : "";

    private static string Label(string folder) => Mh2Level.Describe(folder) is var (number, title) && number.Length > 0
        ? $"{number} · {title}" : title;

    public void Draw()
    {
        FollowOpening();
        // Offered once by itself, the first time the game is opened (no level chosen yet).
        if (!_offered && state.IsManhunt2 && state.Manhunt2.Level is not null)
        {
            _offered = true;
            if (state.Settings.Manhunt2Level is null)
                Open();
        }
        if (!_open || !state.IsManhunt2)
            return;
        if (_focus)
        {
            ImGui.SetNextWindowFocus();
            _focus = false;
        }
        ImGui.SetNextWindowSize(new Vector2(440f, 600f) * UiTheme.Scale, ImGuiCond.FirstUseEver);
        if (ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.NoDocking))
            DrawContent();
        ImGui.End();
    }

    private void DrawContent()
    {
        var world = state.Manhunt2;
        var levels = world.Files.Levels;
        Widgets.Hint(L("Chaque niveau est un lieu à part : en ouvrir un autre remplace celui affiché."), wrap: true);
        ImGui.Spacing();
        if (levels.Count == 0)
        {
            ImGui.TextDisabled(world.IsBusy ? L("Lecture...") : L("Aucun niveau trouvé dans le dossier de Manhunt 2."));
            return;
        }
        string? shown = world.Level?.Name;
        string? opening = world.Opening;
        bool busy = world.IsBusy;
        float row = ImGui.GetTextLineHeight() * 2.6f;
        var drawList = ImGui.GetWindowDrawList();
        for (int i = 0; i < levels.Count; i++)
        {
            string level = levels[i];
            var (number, title) = Mh2Level.Describe(level);
            bool current = string.Equals(level, shown, StringComparison.OrdinalIgnoreCase);
            ImGui.PushID(i);
            var start = ImGui.GetCursorScreenPos();
            ImGui.BeginDisabled(busy);
            if (ImGui.Selectable("##level", current, ImGuiSelectableFlags.None, new Vector2(0f, row)) && !current)
                OpenLevel(level);
            ImGui.EndDisabled();
            float width = ImGui.GetItemRectSize().X;
            float pad = 10f * UiTheme.Scale;
            // The number large, in the game's colour; the name beside it, the folder below.
            ImGui.PushFont(UiTheme.TitleFont);
            var numberSize = ImGui.CalcTextSize("00");
            drawList.AddText(start + new Vector2(pad, (row - numberSize.Y) * 0.5f), Widgets.Col(current ? UiTheme.Accent : UiTheme.TextMuted), number);
            ImGui.PopFont();
            float left = pad * 2f + numberSize.X;
            float line = ImGui.GetTextLineHeight();
            ImGui.PushFont(UiTheme.SemiboldFont);
            drawList.AddText(start + new Vector2(left, row * 0.5f - line), Widgets.Col(UiTheme.Text), title);
            ImGui.PopFont();
            drawList.AddText(start + new Vector2(left, row * 0.5f), Widgets.Col(UiTheme.TextMuted), level);
            bool reading = string.Equals(level, opening, StringComparison.OrdinalIgnoreCase);
            if (current || reading)
            {
                string tag = reading ? L("Lecture...") : L("Ouvert");
                var size = ImGui.CalcTextSize(tag);
                drawList.AddText(start + new Vector2(width - size.X - pad, (row - size.Y) * 0.5f), Widgets.Col(UiTheme.Accent), tag);
                drawList.AddRectFilled(start, start + new Vector2(3f * UiTheme.Scale, row), Widgets.Col(UiTheme.Accent));
            }
            ImGui.PopID();
        }
        if (world.Level is { } open && !busy)
        {
            ImGui.Spacing();
            ImGui.Separator();
            Widgets.Hint(L($"{Label(open.Name)} : {open.SectorCount} morceaux de décor, {open.ObjectCount} objets."), wrap: true);
        }
    }

    private void OpenLevel(string level)
    {
        if (state.Manhunt2.IsBusy)
            return;
        state.Gta4Selection = null;
        state.Manhunt2.OpenLevel(level);
        _asked = level;
        _open = false;
    }

    private void FollowOpening()
    {
        if (_asked is not { } asked || state.Manhunt2.IsBusy)
            return;
        _asked = null;
        if (state.Manhunt2.TakeLevelError() is { } error)
        {
            state.Notify(error, warning: true);
            return;
        }
        if (string.Equals(state.Manhunt2.Level?.Name, asked, StringComparison.OrdinalIgnoreCase))
        {
            state.Gta4Selection = null; // Picked in the previous level while this one was read.
            state.Settings.Manhunt2Level = asked;
            state.SaveSettings();
        }
    }
}
