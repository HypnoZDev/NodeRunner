using System.Globalization;
using System.Numerics;
using ImGuiNET;
using NodeRunner.Data.Textures;
using NodeRunner.Render;

namespace NodeRunner.App.Ui;

// The textures of a texture file opened from the archive explorer: the list on the left, the picked one on the right.
// The file is read on a worker thread; its textures go to the graphics card at the next frame (Upload).
internal sealed class TextureFileWindow
{
    public const string Title = $"{Icons.Layers}  Textures###ArchiveTextures";

    private string? _path;
    private Task<(List<TextureData> Textures, List<string> Errors)>? _reading;
    private List<TextureData> _textures = [];
    private List<string> _errors = [];
    private readonly List<(GpuTexture? Texture, IntPtr Id)> _shown = [];
    private bool _uploaded = true;
    private int _selected = -1;
    private string _search = "";
    private bool _open;
    private bool _focus;

    public void Open(string path, Func<List<string>, List<TextureData>> read)
    {
        _path = path;
        _selected = -1;
        _search = "";
        _open = _focus = true;
        _reading = Task.Run(() =>
        {
            var errors = new List<string>();
            return (read(errors), errors);
        });
    }

    // On the render thread: the textures of the file just read are sent to the graphics card, those of the previous one
    // are released.
    public void Upload(ImGuiRenderer imgui, GraphicsDevice graphics)
    {
        if (_reading is { IsCompleted: true } done)
        {
            _reading = null;
            Release(imgui);
            if (done.IsCompletedSuccessfully)
            {
                (_textures, _errors) = done.Result;
                _selected = _textures.Count > 0 ? 0 : -1;
            }
            else
            {
                _textures = [];
                _errors = [done.Exception?.InnerException?.Message ?? L("Lecture impossible")];
            }
            _uploaded = false;
        }
        if (!_open && _shown.Count > 0)
        {
            Release(imgui);
            _textures = [];
        }
        if (_uploaded || !_open)
            return;
        _uploaded = true;
        foreach (var texture in _textures)
        {
            var gpu = GpuTexture.Create(graphics.Device, texture);
            _shown.Add((gpu, gpu is null ? IntPtr.Zero : imgui.RegisterTexture(gpu)));
        }
    }

    private void Release(ImGuiRenderer imgui)
    {
        foreach (var (texture, id) in _shown)
        {
            if (id != IntPtr.Zero)
                imgui.UnregisterTexture(id);
            texture?.Dispose();
        }
        _shown.Clear();
    }

    public void Draw()
    {
        if (!_open)
            return;
        if (_focus)
        {
            ImGui.SetNextWindowFocus();
            _focus = false;
        }
        ImGui.SetNextWindowSize(new Vector2(860f, 560f), ImGuiCond.FirstUseEver);
        if (ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.NoDocking))
            DrawContent();
        ImGui.End();
    }

    private void DrawContent()
    {
        Widgets.Hint(_path ?? "");
        if (_reading is not null || !_uploaded)
        {
            ImGui.TextDisabled(L("Lecture..."));
            return;
        }
        ImGui.TextUnformatted(L($"{Widgets.Count(_textures.Count)} textures"));
        foreach (string error in _errors)
            ImGui.TextColored(UiTheme.Warning, error);

        float listWidth = Math.Min(360f * UiTheme.Scale, ImGui.GetContentRegionAvail().X * 0.45f);
        if (ImGui.BeginChild("##texture_list", new Vector2(listWidth, 0)))
        {
            ImGui.SetNextItemWidth(-1);
            Widgets.SearchField("##texture_search", L("Chercher une texture"), ref _search);
            string search = _search.Trim();
            float thumb = 32f * UiTheme.Scale;
            for (int i = 0; i < _textures.Count; i++)
            {
                var texture = _textures[i];
                if (search.Length > 0 && !texture.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                    continue;
                ImGui.PushID(i);
                var start = ImGui.GetCursorScreenPos();
                if (ImGui.Selectable("##row", _selected == i, ImGuiSelectableFlags.None, new Vector2(0, thumb)))
                    _selected = i;
                if (ImGui.BeginPopupContextItem("##texture_menu"))
                {
                    if (ImGui.MenuItem(L($"{Icons.Copy}  Copier le nom")))
                        ImGui.SetClipboardText(texture.Name);
                    ImGui.EndPopup();
                }
                var drawList = ImGui.GetWindowDrawList();
                if (ImGui.IsRectVisible(start, start + new Vector2(thumb)) && _shown[i].Id != IntPtr.Zero)
                    drawList.AddImage(_shown[i].Id, start, start + new Vector2(thumb));
                drawList.AddText(start + new Vector2(thumb + 8f, 0f), Widgets.Col(UiTheme.Text), texture.Name);
                drawList.AddText(start + new Vector2(thumb + 8f, ImGui.GetTextLineHeight()), Widgets.Col(UiTheme.TextMuted),
                    $"{texture.Width} x {texture.Height} · {FormatName(texture.Format)}");
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##texture_preview", Vector2.Zero) && _selected >= 0 && _selected < _textures.Count)
            DrawPreview(_textures[_selected], _shown[_selected].Id);
        ImGui.EndChild();
    }

    private static void DrawPreview(TextureData texture, IntPtr id)
    {
        ImGui.TextUnformatted(texture.Name);
        var space = ImGui.GetContentRegionAvail() - new Vector2(0f, 110f * UiTheme.Scale);
        // Shown at its size, smaller when it does not fit.
        float scale = Math.Min(1f, Math.Min(space.X / texture.Width, Math.Max(32f, space.Y) / texture.Height));
        var size = new Vector2(texture.Width, texture.Height) * Math.Max(scale, 0.01f);
        var start = ImGui.GetCursorScreenPos();
        ViewerPanel.DrawChecker(ImGui.GetWindowDrawList(), start, size);
        if (id != IntPtr.Zero)
            ImGui.Image(id, size);
        else
            ImGui.Dummy(size);
        if (Widgets.BeginProperties("texture_file_details"))
        {
            Widgets.PropertyText(L("Taille"), $"{texture.Width} x {texture.Height}");
            Widgets.PropertyText(L("Format"), FormatName(texture.Format));
            Widgets.PropertyText(L("Niveaux de détail"), texture.MipLevels.ToString(CultureInfo.InvariantCulture), L("Versions réduites gardées dans le fichier (mipmaps)"));
            Widgets.EndProperties();
        }
        if (Widgets.Button(L($"{Icons.Copy}  Copier le nom")))
            ImGui.SetClipboardText(texture.Name);
    }

    private static string FormatName(TextureFormat format) => format switch
    {
        TextureFormat.Bc1 => "DXT1",
        TextureFormat.Bc2 => "DXT3",
        TextureFormat.Bc3 => "DXT5",
        var other => other.ToString(),
    };
}
