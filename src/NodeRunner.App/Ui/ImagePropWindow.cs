using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// "Prop from an image" window: a plaque with the image on it (a badge, a logo), seen in 3D as its options change, then
// added to the prop library.
internal sealed class ImagePropWindow(AppState state)
{
    public const string Title = $"{Icons.Star}  Prop depuis une image###PropImage";

    private const string ImageFilter = "*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff";

    // Name of the preview's model while the chosen name is not a valid one.
    private const string PreviewName = "nrs_image_prop";

    // How long the options stay unchanged before the preview is made again (a value being dragged).
    private const double Settle = 0.3;

    private const float PreviewSize = 380f;

    private bool _open;
    private string? _image;
    private string _name = "";
    private float _diameter = 1f;
    private float _thicknessCm = 3f;
    private bool _backImage = true;
    private float _reliefCm = 1f;
    private bool _raiseDark;
    private bool _round = true;
    private float _aspect = 1f;

    // What the options ask for, since when; the model being made, the last one made (shown).
    private (string Image, ImageProp.Options Options)? _wanted;
    private double _wantedSince;
    private ImagePropJob? _job;
    private (string Image, ImageProp.Options Options, byte[] Model)? _made;
    private float _shown;
    private string? _error;
    private (string Image, ImageProp.Options Options)? _failed;

    // Add was clicked while the model of the current options was still being made.
    private bool _addWhenMade;

    private ModelViewer Viewer => state.ImagePropViewer;

    public void Open()
    {
        _open = true;
        if (_image is null)
            ChooseImage();
    }

    private void ChooseImage()
    {
        state.DialogRequest = owner =>
        {
            using var dialog = new OpenFileDialog
            {
                Title = L("Image du prop"),
                Filter = L($"Images|{ImageFilter}|Tous les fichiers (*.*)|*.*"),
            };
            if (dialog.ShowDialog(owner) != DialogResult.OK)
                return;
            _image = dialog.FileName;
            _error = null;
            _name = ImageProp.SuggestName(dialog.FileName);
            try
            {
                (_round, _aspect) = ImagePropMaker.Shape(dialog.FileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // Unreadable: said when the preview is made.
                (_round, _aspect) = (true, 1f);
            }
        };
    }

    public void Draw()
    {
        Viewer.RequestedSize = Vector2.Zero;
        if (!_open)
            return;
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16, 14));
        bool visible = ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar();
        if (visible)
            DrawContent();
        ImGui.End();
        if (!_open)
            Close();
    }

    // The options as a plaque to make, null without an image.
    private (string Image, ImageProp.Options Options)? Wanted()
    {
        if (_image is null)
            return null;
        string name = _name.Trim();
        if (!InteriorCreation.IsValidName(name))
            name = PreviewName;
        return (_image, new ImageProp.Options(name, _diameter, _thicknessCm / 100f, _backImage, _reliefCm / 100f, _raiseDark, _round, _aspect));
    }

    // Makes the model again once the options have settled, shows it when made, and hands it to the main window when
    // asked to.
    private void Update()
    {
        double now = ImGui.GetTime();
        var wanted = Wanted();
        if (wanted != _wanted)
        {
            _wanted = wanted;
            _wantedSince = now;
        }
        if (_job is { } job)
        {
            _shown += (job.Done - _shown) * Math.Min(1f, ImGui.GetIO().DeltaTime * 10f);
            if (job.IsFinished)
            {
                _job = null;
                if (job.Model is { } model)
                {
                    _error = null;
                    Show(job.Image, job.Options, model);
                }
                else if (job.Error is { } error)
                {
                    _error = error;
                    _failed = (job.Image, job.Options);
                    _addWhenMade = false;
                }
            }
            else if ((job.Image, job.Options) != _wanted)
            {
                job.Cancel();
                _job = null;
            }
        }
        if (_job is null && _wanted is { } next && next != Made() && next != _failed && (now - _wantedSince >= Settle || _addWhenMade))
        {
            _shown = 0f;
            _job = new ImagePropJob(next.Image, next.Options, ImagePropMaker.Material(state.World.Collisions?.Materials, "METAL_SOLID_MEDIUM"));
        }
        if (_addWhenMade && _made is { } made && (made.Image, made.Options) == _wanted)
            Add();
    }

    private (string, ImageProp.Options)? Made() => _made is { } made ? (made.Image, made.Options) : null;

    private void Show(string image, ImageProp.Options options, byte[] model)
    {
        bool sameImage = _made?.Image == image;
        _made = (image, options, model);
        string path = options.Name + ".ydr";
        var item = new ViewerItem(options.Name, ViewerKind.Object, new ModelLocation(path, Joaat.Hash(options.Name)));
        var reader = new MemoryModelReader(path, model);
        // Another image: the view is framed again; other options: it stays.
        if (!sameImage || Viewer.Item is null)
        {
            Viewer.Model.Close();
            Viewer.Open(item, reader, state.World.Textures, state.World.TextureReader);
        }
        else
            Viewer.Reload(item, reader, state.World.Textures, state.World.TextureReader);
    }

    private void Add()
    {
        _addWhenMade = false;
        if (_made is not { } made || made.Options.Name != _name.Trim())
            return;
        state.ImagePropRequest = (made.Options, made.Model);
        _open = false;
        Close();
    }

    private static string StepText(float done) => done < 0.12f ? L("Lecture de l'image...")
        : done < 0.4f ? L("Texture...")
        : done < 0.6f ? L("Relief et forme...")
        : L("Assemblage du modèle...");

    private void DrawContent()
    {
        Update();
        Widgets.Hint(L("Une plaque avec l'image sur sa face (un insigne, un logo), son bord de la couleur du tour de l'image, ")
            + L("et sa collision. Il est ajouté à la bibliothèque de props : à placer ensuite comme les autres, puis à exporter pour FiveM. ")
            + L("La forme suit l'image : ronde si ses coins sont transparents (un insigne rond), sinon un rectangle à ses proportions."), wrap: true);
        ImGui.Dummy(new Vector2(0, 4));

        string name = _name.Trim();
        bool valid = InteriorCreation.IsValidName(name);
        bool free = valid && state.IsFreePropName(name);
        ImGui.BeginDisabled(_addWhenMade);
        if (ImGui.BeginChild("##image_prop_options", new Vector2(440f, PreviewSize), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar)
            && Widgets.BeginProperties("##image_prop", 0.3f))
        {
            Widgets.Property(L("Image"), L("Image .png, .jpg... (la transparence prend la couleur du tour de l'image)"));
            float browse = 90f;
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(_image is null ? UiTheme.TextMuted : UiTheme.Text,
                Widgets.Fit(_image is null ? L("aucune image") : Path.GetFileName(_image), ImGui.GetContentRegionAvail().X - browse - 8f));
            ImGui.SameLine();
            if (Widgets.Button(L("Choisir...##image_prop"), width: browse))
                ChooseImage();

            Widgets.Property(L("Nom"), L("Nom du prop (archétype) et de ses fichiers .ydr et .ytyp"));
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##image_prop_name", L("ex. badge_secret_service"), ref _name, 48);

            Widgets.Property(L("Forme"));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(UiTheme.TextMuted, Widgets.Fit(_round ? L("ronde (coins de l'image transparents)")
                : L($"rectangle de {_diameter:0.00} x {_diameter * _aspect:0.00} m (proportions de l'image)"), ImGui.GetContentRegionAvail().X));

            if (_round)
                Widgets.Property(L("Diamètre"), L("Largeur du médaillon dans le jeu"));
            else
                Widgets.Property(L("Largeur"), L("Largeur de la plaque dans le jeu (la hauteur suit les proportions de l'image)"));
            ImGui.SetNextItemWidth(-1);
            if (ImGui.DragFloat("##image_prop_diameter", ref _diameter, 0.01f, ImageProp.MinWidth, ImageProp.MaxWidth, "%.2f m"))
                _diameter = Math.Clamp(_diameter, ImageProp.MinWidth, ImageProp.MaxWidth);

            Widgets.Property(L("Épaisseur"));
            ImGui.SetNextItemWidth(-1);
            if (ImGui.DragFloat("##image_prop_thickness", ref _thicknessCm, 0.1f, ImageProp.MinThickness * 100f, ImageProp.MaxThickness * 100f, "%.1f cm"))
                _thicknessCm = Math.Clamp(_thicknessCm, ImageProp.MinThickness * 100f, ImageProp.MaxThickness * 100f);

            Widgets.Property(L("Relief"), L("Hauteur des parties en relief (0 : face plate). Les parties claires de l'image ressortent, ou les foncées."));
            ImGui.SetNextItemWidth(-1);
            if (ImGui.DragFloat("##image_prop_relief", ref _reliefCm, 0.05f, 0f, ImageProp.MaxRelief * 100f, _reliefCm <= 0f ? L("plat") : "%.2f cm"))
                _reliefCm = Math.Clamp(_reliefCm, 0f, ImageProp.MaxRelief * 100f);
            if (_reliefCm > 0f)
            {
                Widgets.Property("");
                ImGui.Checkbox(L("Faire ressortir les parties foncées##image_prop_dark"), ref _raiseDark);
            }

            Widgets.Property(L("Dos"));
            ImGui.Checkbox(L("Image aussi au dos##image_prop_back"), ref _backImage);

            var (text, color) = !valid ? (L("lettres minuscules, chiffres et _ seulement, en commençant par une lettre"), UiTheme.Error)
                : !free ? (L("ce nom est déjà celui d'un objet du jeu ou d'un projet"), UiTheme.Error)
                : (L($"bibliothèque : {name}/{name}.ydr, {name}.ytyp"), UiTheme.TextMuted);
            Widgets.Property(L("Fichiers"));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(color, Widgets.Fit(text, ImGui.GetContentRegionAvail().X));
            Widgets.EndProperties();
        }
        ImGui.EndChild();
        ImGui.EndDisabled();
        ImGui.SameLine(0, 14f);
        DrawPreview();

        ImGui.Dummy(new Vector2(0, 4));
        bool ready = free && _image is not null && !_addWhenMade;
        ImGui.BeginDisabled(!ready);
        if (Widgets.PrimaryButton(L($"{Icons.Check}  Ajouter à la bibliothèque"), 220f) && ready)
        {
            _addWhenMade = true;
            Update();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (Widgets.Button(L("Annuler"), width: 90f))
            Close();
    }

    // The plaque in 3D, turned with the mouse, with the progress of the model being made over it.
    private void DrawPreview()
    {
        var size = new Vector2(PreviewSize);
        Viewer.RequestedSize = size * UiTheme.Scale;
        ImGui.InvisibleButton("##image_prop_preview", size,
            ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        bool shown = Viewer.ImageId != IntPtr.Zero && _made is not null && Viewer.Item is not null;
        if (shown)
            drawList.AddImageRounded(Viewer.ImageId, min, max, Vector2.Zero, Vector2.One, 0xFFFFFFFF, 8f);
        else
            drawList.AddRectFilled(min, max, Widgets.Col(UiTheme.Field), 8f);
        drawList.AddRect(min, max, Widgets.Col(UiTheme.GlassEdge), 8f);
        HandleMouse(size);

        var muted = UiTheme.TextMuted;
        var pad = new Vector2(12, 10);
        if (_error is not null)
        {
            drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), min + pad, Widgets.Col(UiTheme.Error),
                L($"{Icons.TriangleAlert}  Le prop n'a pas pu être créé : {_error}"), size.X - pad.X * 2);
        }
        else if (_image is null)
            drawList.AddText(min + pad, Widgets.Col(muted), L("Choisis une image pour voir le prop."));
        else if (shown && Viewer.Model.Model is not null)
        {
            var dims = ImageProp.Box(_made!.Value.Options);
            drawList.AddText(min + pad, Widgets.Col(muted), L($"{Viewer.TriangleCount:N0} triangles · {dims.Max.X - dims.Min.X:0.00} x {dims.Max.Z - dims.Min.Z:0.00} m"));
        }
        if (shown && _job is null)
            drawList.AddText(new Vector2(min.X + pad.X, max.Y - ImGui.GetTextLineHeight() - 8), Widgets.Col(UiTheme.TextFaint),
                L("Clic gauche : tourner · molette : zoom · double-clic : vue de face"));

        if (_job is not null)
        {
            var cursor = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(new Vector2(min.X + 16, max.Y - 28 - 16));
            OverlayStyle.ProgressBar(_shown, L($"{StepText(_shown)}  {_shown * 100f:0} %"), size.X - 32);
            ImGui.SetCursorScreenPos(cursor);
        }
    }

    private void HandleMouse(Vector2 size)
    {
        var io = ImGui.GetIO();
        if (ImGui.IsItemActive())
        {
            if (ImGui.IsMouseDragging(ImGuiMouseButton.Left, 0f))
            {
                Viewer.Yaw -= io.MouseDelta.X * 0.008f;
                Viewer.Pitch -= io.MouseDelta.Y * 0.008f;
            }
            else if (ImGui.IsMouseDragging(ImGuiMouseButton.Right, 0f) || ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 0f))
                Viewer.PanBy(io.MouseDelta, size.Y);
        }
        if (!ImGui.IsItemHovered())
            return;
        if (io.MouseWheel != 0)
            Viewer.Distance = Math.Clamp(Viewer.Distance * MathF.Pow(0.88f, io.MouseWheel), Viewer.MinDistance, Viewer.MaxDistance);
        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            Viewer.ResetView();
    }

    // Closed with the cross, Cancel or once added: the model being made is dropped, the preview forgotten.
    private void Close()
    {
        _job?.Cancel();
        _job = null;
        _made = null;
        _wanted = null;
        _error = null;
        _failed = null;
        _addWhenMade = false;
        _open = false;
        Viewer.Model.Close();
    }
}
