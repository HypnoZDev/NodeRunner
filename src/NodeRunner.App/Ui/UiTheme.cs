using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;

namespace NodeRunner.App.Ui;

// NodeRunner's look: graphite greys with a cool blue tint, soft text, accent colour, borderless fields a step lighter
// than the panels, generous rounding, sections separated by thin lines. What floats over the 3D view (menus, tooltips,
// the floating bar, the search) is glass: see-through, tinted, with a light edge. Docked panels stay opaque.
internal static unsafe class UiTheme
{
    public const float FontSize = 15f;
    public const float SmallFontSize = 13f;
    public const float TitleFontSize = 17f;

    // --- Palette ---

    public static readonly Vector4 Chrome = Rgb(0x0F1015);

    public static readonly Vector4 Panel = Rgb(0x181A20);

    public static readonly Vector4 Border = new(1f, 1f, 1f, 0.09f);

    public static readonly Vector4 Field = Rgb(0x23262E);
    public static readonly Vector4 FieldHovered = Rgb(0x2A2E37);
    public static readonly Vector4 FieldActive = Rgb(0x313641);

    public static readonly Vector4 Divider = new(1f, 1f, 1f, 0.06f);

    public static readonly Vector4 Text = Rgb(0xE6E8EE);
    public static readonly Vector4 TextMuted = Rgb(0xA0A4AF);
    // Readable on the panels (contrast above 4.5:1), still a step below TextMuted.
    public static readonly Vector4 TextFaint = Rgb(0x80848F);

    // Glass: what floats over the 3D view.
    public static readonly Vector4 Glass = new(0.075f, 0.085f, 0.11f, 0.78f);
    public static readonly Vector4 GlassStrong = new(0.08f, 0.09f, 0.115f, 0.90f); // Menus and tooltips: text first.
    public static readonly Vector4 GlassEdge = new(1f, 1f, 1f, 0.13f);
    // Tint over the blurred 3D view (frosted glass): lighter, the blur already keeps the text readable.
    public static readonly Vector4 Frost = new(0.07f, 0.08f, 0.11f, 0.42f);
    public static readonly Vector4 FrostStrong = new(0.07f, 0.08f, 0.11f, 0.62f);

    // Accent colour (setting): buttons, selection, links.
    public static Vector4 Accent { get; private set; } = Rgb(DefaultAccent);
    public static Vector4 AccentHovered { get; private set; } = Rgb(0x6AA1FF);
    public static Vector4 AccentText { get; private set; } = Rgb(0x8AB6FF);

    public const uint DefaultAccent = 0x4C8DFF;

    public static readonly (string Name, uint Rgb)[] Accents =
    [
        ("Bleu", DefaultAccent),
        ("Cyan", 0x2EB8D0),
        ("Vert", 0x3DBE7C),
        ("Violet", 0x9A7BFF),
        ("Rose", 0xEE5E9C),
        ("Orange", 0xF28A3C),
        ("Rouge", 0xE5534B),
        ("Or", 0xD9A93E),
    ];

    // Changes the accent colour; Apply then gives it to the interface (applyNextFrame: at the start of the next frame,
    // not in the middle of one, where pushed colours would bring the old ones back).
    public static void SetAccent(uint rgb, bool applyNextFrame = false)
    {
        _applyPending |= applyNextFrame;
        _accentTarget = rgb;
        _accentBlend = 1f;
        SetAccentColor(Rgb(rgb));
    }

    private static void SetAccentColor(Vector4 color)
    {
        var white = Vector4.One;
        Accent = color;
        AccentHovered = Vector4.Lerp(color, white, 0.18f) with { W = 1f };
        AccentText = Vector4.Lerp(color, white, 0.38f) with { W = 1f };
    }

    // GTA V keeps the accent of the settings; GTA IV and each of its episodes have their own.
    public static uint GameAccent(Configuration.GameKind game, Data.Native.Gta4.Gta4Episode episode, uint settingsAccent) =>
        game switch
        {
            Configuration.GameKind.Gta5 => settingsAccent,
            Configuration.GameKind.Gta3 => 0x9DB4C8,
            Configuration.GameKind.ViceCity => 0xF25CA8,
            Configuration.GameKind.SanAndreas => 0x6DBF45,
            Configuration.GameKind.RedDead => 0xD3262E,
            Configuration.GameKind.Manhunt2 => 0xFF3B2F,
            _ => Gta4Accent(episode),
        };

    private static uint Gta4Accent(Data.Native.Gta4.Gta4Episode episode) => episode switch
        {
            Data.Native.Gta4.Gta4Episode.LostAndDamned => 0xF42015,
            Data.Native.Gta4.Gta4Episode.BalladOfGayTony => 0xFF79AE,
            _ => 0xBCA764,
        };

    private const float AccentTransition = 0.6f; // Seconds.
    private static uint _accentTarget = DefaultAccent;
    private static Vector4 _accentFrom;
    private static float _accentBlend = 1f;

    // Called once per frame, before the frame starts: glides the accent towards rgb when it changes.
    public static void FollowAccent(uint rgb, float deltaTime)
    {
        if (rgb != _accentTarget)
        {
            _accentTarget = rgb;
            _accentFrom = Accent;
            _accentBlend = 0f;
        }
        if (_accentBlend >= 1f)
            return;
        _accentBlend = Math.Min(1f, _accentBlend + Math.Clamp(deltaTime, 0f, 0.05f) / AccentTransition);
        float k = _accentBlend * _accentBlend * (3f - 2f * _accentBlend);
        SetAccentColor(Vector4.Lerp(_accentFrom, Rgb(rgb), k));
        Apply();
    }
    public static readonly Vector4 Success = Rgb(0x5BD08A);
    public static readonly Vector4 Warning = Rgb(0xF2B657);
    public static readonly Vector4 Error = Rgb(0xF27474);

    public static readonly Vector4 AxisX = Rgb(0xE5534B);
    public static readonly Vector4 AxisY = Rgb(0x6CC36C);
    public static readonly Vector4 AxisZ = Rgb(0x4C8DFF);
    public static readonly Vector4 AxisNeutral = Rgb(0x8A8C94);

    public const float FrameRounding = 5f;

    // Windows display scale (1.5 at 150 %). The interface is laid out in points; one point is Scale pixels.
    public static float Scale { get; private set; } = 1f;

    public static ImFontPtr SemiboldFont { get; private set; }

    public static ImFontPtr TitleFont { get; private set; }

    public static ImFontPtr BrandFont { get; private set; }

    public static ImFontPtr SmallFont { get; private set; }

    // Characters drawn by the interface: Latin-1 and Latin Extended-A (é, œ...), general punctuation
    // (’ « » … – and the narrow no-break space), arrows. Zero-terminated pairs, kept alive for the font atlas.
    private static readonly ushort* GlyphRanges = CreateGlyphRanges(
        0x0020, 0x00FF, 0x0100, 0x017F, 0x2000, 0x206F, 0x20AC, 0x20AC, 0x2190, 0x21FF);

    // Fonts are rasterised at the real pixel size, then drawn at their size in points: sharp text at any scale.
    public static void LoadFonts(ImGuiIOPtr io, float scale)
    {
        Scale = scale;
        io.Fonts.Clear();
        io.FontGlobalScale = 1f / scale;
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string regular = Path.Combine(fonts, "segoeui.ttf");
        string semibold = Path.Combine(fonts, "seguisb.ttf");
        if (!File.Exists(semibold))
            semibold = Path.Combine(fonts, "segoeuib.ttf");

        var main = File.Exists(regular)
            ? io.Fonts.AddFontFromFileTTF(regular, FontSize * Scale, null, (IntPtr)GlyphRanges)
            : io.Fonts.AddFontDefault();
        MergeIcons(io, IconSize, IconOffsetY);
        SemiboldFont = AddFont(io, semibold, FontSize, main);
        MergeIcons(io, IconSize, IconOffsetY);
        TitleFont = AddFont(io, semibold, TitleFontSize, main);
        SmallFont = AddFont(io, regular, SmallFontSize, main);
        MergeIcons(io, SmallIconSize, SmallIconOffsetY);
        BrandFont = AddFont(io, Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "unbounded-bold.ttf"), BrandFontSize, SemiboldFont);
    }

    private const float BrandFontSize = 17f;

    private static ImFontPtr AddFont(ImGuiIOPtr io, string path, float size, ImFontPtr fallback) =>
        File.Exists(path) ? io.Fonts.AddFontFromFileTTF(path, size * Scale, null, (IntPtr)GlyphRanges) : fallback;

    private static void MergeIcons(ImGuiIOPtr io, float size, float offsetY)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "lucide.ttf");
        if (!File.Exists(path))
            return; // Icons then show as "?": the interface still works.

        var config = new ImFontConfigPtr(ImGuiNative.ImFontConfig_ImFontConfig());
        config.MergeMode = true;
        config.PixelSnapH = true;
        config.GlyphMinAdvanceX = size * Scale; // Same width for every icon, so they line up.
        config.GlyphOffset = new Vector2(0, offsetY * Scale);
        io.Fonts.AddFontFromFileTTF(path, size * Scale, config, (IntPtr)IconRanges);
        config.Destroy(); // The atlas keeps its own copy.
    }

    private static readonly ushort* IconRanges =
        CreateGlyphRanges(Icons.All().Distinct().Order().SelectMany(c => new[] { (ushort)c, (ushort)c }).ToArray());

    private const float IconSize = 16f;
    private const float IconOffsetY = 2f;
    private const float SmallIconSize = 14f;
    private const float SmallIconOffsetY = 2f;

    private static bool _applyPending;

    public static void ApplyPending()
    {
        if (!_applyPending)
            return;
        _applyPending = false;
        Apply();
    }

    public static void Apply()
    {
        ImGui.StyleColorsDark();
        var style = ImGui.GetStyle();

        style.WindowPadding = new Vector2(10, 10);
        style.FramePadding = new Vector2(7, 4);
        style.CellPadding = new Vector2(6, 2);
        style.ItemSpacing = new Vector2(8, 5);
        style.ItemInnerSpacing = new Vector2(5, 4);
        style.IndentSpacing = 16;
        style.ScrollbarSize = 8;
        style.GrabMinSize = 10;

        style.WindowBorderSize = 1;
        style.ChildBorderSize = 0;
        style.PopupBorderSize = 1;
        style.FrameBorderSize = 0;
        style.TabBorderSize = 0;
        style.TabBarBorderSize = 1;
        style.SeparatorTextBorderSize = 1;
        style.DockingSeparatorSize = 2;

        style.WindowRounding = 10;
        style.ChildRounding = 6;
        style.FrameRounding = FrameRounding;
        style.PopupRounding = 10;
        style.ScrollbarRounding = 6;
        style.GrabRounding = 4;
        style.TabRounding = 6;

        style.WindowTitleAlign = new Vector2(0f, 0.5f);
        style.WindowMenuButtonPosition = ImGuiDir.None;
        style.SelectableTextAlign = new Vector2(0f, 0.5f);

        var colors = style.Colors;
        void Set(ImGuiCol col, Vector4 color, float alpha = 1f) => colors[(int)col] = color with { W = color.W * alpha };
        var white = new Vector4(1f, 1f, 1f, 1f);
        var black = new Vector4(0f, 0f, 0f, 1f);

        Set(ImGuiCol.Text, Text);
        Set(ImGuiCol.TextDisabled, TextFaint);
        Set(ImGuiCol.WindowBg, Panel);
        Set(ImGuiCol.ChildBg, black, 0f);
        Set(ImGuiCol.PopupBg, GlassStrong);
        Set(ImGuiCol.Border, Border);
        Set(ImGuiCol.BorderShadow, black, 0f);

        Set(ImGuiCol.FrameBg, Field);
        Set(ImGuiCol.FrameBgHovered, FieldHovered);
        Set(ImGuiCol.FrameBgActive, FieldActive);

        Set(ImGuiCol.TitleBg, Chrome);
        Set(ImGuiCol.TitleBgActive, Chrome);
        Set(ImGuiCol.TitleBgCollapsed, Chrome);
        Set(ImGuiCol.MenuBarBg, Chrome);

        Set(ImGuiCol.ScrollbarBg, black, 0f);
        Set(ImGuiCol.ScrollbarGrab, white, 0.10f);
        Set(ImGuiCol.ScrollbarGrabHovered, white, 0.18f);
        Set(ImGuiCol.ScrollbarGrabActive, white, 0.24f);

        Set(ImGuiCol.CheckMark, Accent);
        // Grey slider handle (a blue one hides the value written under it), blue while dragged.
        Set(ImGuiCol.SliderGrab, Rgb(0x5C5F69));
        Set(ImGuiCol.SliderGrabActive, Accent);

        Set(ImGuiCol.Button, Field);
        Set(ImGuiCol.ButtonHovered, FieldHovered);
        Set(ImGuiCol.ButtonActive, FieldActive);

        // Selected rows: soft blue; hovered rows and menu items: faint white.
        Set(ImGuiCol.Header, Accent, 0.24f);
        Set(ImGuiCol.HeaderHovered, white, 0.06f);
        Set(ImGuiCol.HeaderActive, Accent, 0.32f);

        // Separators are also the gaps between the docked panels: as dark as the bars.
        Set(ImGuiCol.Separator, Chrome);
        Set(ImGuiCol.SeparatorHovered, Accent, 0.70f);
        Set(ImGuiCol.SeparatorActive, Accent);

        Set(ImGuiCol.ResizeGrip, black, 0f);
        Set(ImGuiCol.ResizeGripHovered, Accent, 0.50f);
        Set(ImGuiCol.ResizeGripActive, Accent, 0.90f);

        // Title tabs of the docked panels: the panel's own colour, a blue line on top of the focused one.
        Set(ImGuiCol.Tab, Chrome);
        Set(ImGuiCol.TabHovered, FieldHovered);
        Set(ImGuiCol.TabSelected, Panel);
        Set(ImGuiCol.TabSelectedOverline, Accent);
        Set(ImGuiCol.TabDimmed, Chrome);
        Set(ImGuiCol.TabDimmedSelected, Panel);
        Set(ImGuiCol.TabDimmedSelectedOverline, black, 0f);

        Set(ImGuiCol.DockingPreview, Accent, 0.40f);
        Set(ImGuiCol.DockingEmptyBg, Chrome);

        Set(ImGuiCol.TableHeaderBg, black, 0f);
        Set(ImGuiCol.TableBorderStrong, Divider);
        Set(ImGuiCol.TableBorderLight, Divider);
        Set(ImGuiCol.TableRowBg, black, 0f);
        Set(ImGuiCol.TableRowBgAlt, white, 0.015f);

        Set(ImGuiCol.TextSelectedBg, Accent, 0.40f);
        Set(ImGuiCol.TextLink, AccentText);
        Set(ImGuiCol.DragDropTarget, Accent);
        Set(ImGuiCol.NavCursor, Accent);
        Set(ImGuiCol.ModalWindowDimBg, black, 0.45f);
    }

    public static Vector4 Rgb(uint rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    // The same colour as a Windows COLORREF (0x00BBGGRR), e.g. for the title bar.
    public static int ColorRef(Vector4 color) =>
        (int)(color.X * 255f + 0.5f) | (int)(color.Y * 255f + 0.5f) << 8 | (int)(color.Z * 255f + 0.5f) << 16;

    private static ushort* CreateGlyphRanges(params ushort[] ranges)
    {
        var memory = (ushort*)NativeMemory.Alloc((nuint)(ranges.Length + 1), sizeof(ushort));
        for (int i = 0; i < ranges.Length; i++)
            memory[i] = ranges[i];
        memory[ranges.Length] = 0;
        return memory;
    }
}
