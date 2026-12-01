using System.Numerics;
using ImGuiNET;

namespace NodeRunner.App.Ui;

internal readonly record struct PieSlice(string Icon, string Label, Action Run, bool Enabled = true);

// Up to 8 actions around the mouse. Hold the key, point at an action and let go; or tap the key and click one.
// Escape, right click or a click in the middle closes it.
internal sealed class PieMenu
{
    private const float DeadZone = 28f;
    private const float Radius = 118f;
    private const float InnerRadius = 34f;

    private PieSlice[] _slices = [];
    private Vector2 _center;
    private bool _open;
    private bool _held; // The key is still down since the menu opened.
    private Func<bool>? _keyDown;

    public bool IsOpen => _open;

    // slices go clockwise from the top. keyDown: whether the key that opened the menu is still held.
    public void Open(Vector2 center, PieSlice[] slices, Func<bool> keyDown)
    {
        if (slices.Length == 0)
            return;
        (_center, _slices, _keyDown, _open, _held) = (center, slices, keyDown, true, true);
    }

    public void Close() => _open = false;

    public void Draw()
    {
        if (!_open)
            return;
        var io = ImGui.GetIO();
        var viewport = ImGui.GetMainViewport();

        // A window over everything catches the mouse, so the 3D view does not get the clicks.
        ImGui.SetNextWindowViewport(viewport.ID);
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.SetNextWindowFocus();
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoDocking
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoNav;
        ImGui.Begin("##pie_menu", flags);
        ImGui.InvisibleButton("##pie_catch", viewport.Size);

        int hovered = Hovered(io.MousePos);
        var drawList = ImGui.GetForegroundDrawList(viewport);
        DrawSlices(drawList, hovered);
        ImGui.End();

        bool keyDown = _keyDown?.Invoke() ?? false;
        if (_held && !keyDown)
        {
            _held = false;
            // Held then let go over an action: run it. Let go in the middle: the menu stays for a click.
            if (hovered >= 0)
            {
                Run(hovered);
                return;
            }
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            _open = false;
            return;
        }
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (hovered >= 0)
                Run(hovered);
            else
                _open = false;
        }
    }

    private void Run(int index)
    {
        var slice = _slices[index];
        if (!slice.Enabled)
            return;
        _open = false;
        slice.Run();
    }

    // The slice under the mouse, -1 in the middle.
    private int Hovered(Vector2 mouse)
    {
        var d = mouse - _center;
        if (d.Length() < DeadZone)
            return -1;
        int count = _slices.Length;
        // Angle from the top, clockwise.
        float angle = MathF.Atan2(d.X, -d.Y);
        if (angle < 0f)
            angle += MathF.Tau;
        float step = MathF.Tau / count;
        return (int)((angle + step * 0.5f) / step) % count;
    }

    private static Vector2 Direction(int index, int count)
    {
        float angle = MathF.Tau * index / count;
        return new Vector2(MathF.Sin(angle), -MathF.Cos(angle));
    }

    private void DrawSlices(ImDrawListPtr drawList, int hovered)
    {
        int count = _slices.Length;
        uint ring = Widgets.Col(UiTheme.Chrome with { W = 0.55f });
        drawList.AddCircleFilled(_center, InnerRadius, ring, 48);
        drawList.AddCircle(_center, InnerRadius, Widgets.Col(UiTheme.Accent with { W = 0.6f }), 48, 1.5f);
        // Pointer towards the mouse.
        var toMouse = ImGui.GetIO().MousePos - _center;
        if (toMouse.Length() > 4f)
        {
            var dir = Vector2.Normalize(toMouse);
            drawList.AddCircleFilled(_center + dir * (InnerRadius - 7f), 4f, Widgets.Col(UiTheme.Accent), 12);
        }

        float padX = 12f, padY = 7f;
        for (int i = 0; i < count; i++)
        {
            var slice = _slices[i];
            string text = $"{slice.Icon}  {slice.Label}";
            var size = ImGui.CalcTextSize(text);
            var dir = Direction(i, count);
            // Labels on the left end at their point, on the right start at it, at the top / bottom are centred.
            var anchor = _center + dir * Radius;
            float alignX = MathF.Abs(dir.X) < 0.2f ? 0.5f : dir.X < 0f ? 1f : 0f;
            var min = anchor - new Vector2((size.X + padX * 2f) * alignX, size.Y * 0.5f + padY);
            var max = min + size + new Vector2(padX * 2f, padY * 2f);
            bool on = i == hovered;
            var fill = on && slice.Enabled ? UiTheme.Accent : UiTheme.Chrome with { W = 0.92f };
            drawList.AddRectFilled(min, max, Widgets.Col(fill), (max.Y - min.Y) * 0.5f);
            drawList.AddRect(min, max, Widgets.Col(on ? UiTheme.Accent : UiTheme.Rgb(0x3A3D44)), (max.Y - min.Y) * 0.5f, ImDrawFlags.None, 1f);
            var color = !slice.Enabled ? ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]
                : on ? new Vector4(1f, 1f, 1f, 1f) : ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
            drawList.AddText(min + new Vector2(padX, padY), Widgets.Col(color), text);
        }
    }
}
