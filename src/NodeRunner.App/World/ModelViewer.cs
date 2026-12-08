using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using NodeRunner.Data.Models;
using NodeRunner.Data.Textures;
using NodeRunner.Render;

namespace NodeRunner.App.World;

internal enum ViewerShading { Textured, Clay, Wireframe }

// The model viewer: one model (vehicle or object) read on a background thread with its textures, drawn alone into its
// own image by a camera turning around it, with display options (shading, edges, ground, box), the vehicle's paint,
// parts hidden or highlighted, and image captures.
internal sealed class ModelViewer : IDisposable
{
    public static readonly (string Name, Vector4 Color)[] Backgrounds =
    [
        ("Sombre", new(0.16f, 0.17f, 0.19f, 1f)),
        ("Gris", new(0.38f, 0.39f, 0.41f, 1f)),
        ("Clair", new(0.82f, 0.83f, 0.85f, 1f)),
        ("Noir", new(0.02f, 0.02f, 0.02f, 1f)),
        ("Vert (incrustation)", new(0f, 0.69f, 0.25f, 1f)),
    ];

    // Front three-quarter view, slightly from above (a vehicle faces +Y).
    private const float DefaultYaw = -0.93f;
    private const float DefaultPitch = -0.32f;

    private readonly Camera _camera = new() { FieldOfView = MathF.PI / 4f };
    private readonly PreviewModel _model = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private RenderTarget? _target;
    private RenderTarget? _capture;
    private IntPtr _imageId;
    private Vector3 _center;
    private float _radius = 1f;
    private double _lastTime;
    private (string Path, int Scale, bool Transparent)? _captureRequest;

    // Thumbnails of the model's textures, for the interface (ImGui ids).
    private readonly Dictionary<GpuTexture, IntPtr> _thumbnails = new();
    private int _thumbnailsVersion = -1;

    public ViewerItem? Item => _model.Item;
    public bool IsLoading => _model.IsLoading;
    public string? Error => _model.Error;
    public PreviewModel Model => _model;

    public int TriangleCount => ShowsLod ? _model.LodTriangleCount : _model.TriangleCount;

    // Shows the lighter version made for afar (LOD) instead of the model.
    public bool ShowLod { get; set; }
    public bool ShowsLod => ShowLod && _model.Lod is not null;
    public int FullTriangleCount => _model.TriangleCount;
    public int MeshCount => _model.MeshCount;
    public int TextureCount => _model.TextureCount;
    public int MissingTextureCount => MissingTextures.Count;
    public IReadOnlyList<string> MissingTextures => _model.MissingTextures;
    public Vector3 Size => _model.BoundsMax - _model.BoundsMin;

    public float Yaw { get; set; } = DefaultYaw;
    public float Pitch { get => _camera.Pitch; set => _camera.Pitch = value; }
    public float Distance { get; set; } = 10f;
    public float FieldOfViewDegrees { get; set; } = 45f;

    // Where the camera looks, from the middle of the model (moved by panning).
    public Vector3 Pan { get; set; }

    public ViewerShading Shading { get; set; }
    public bool Edges { get; set; }

    // How long the fur of an animal is drawn (1 = as in the game, 0 = bare skin).
    public float FurScale { get; set; } = 1f;

    public bool HasFur => _model.Model?.HasFur == true;
    public bool ShowBounds { get; set; }
    public bool ShowGround { get; set; } = true;
    public bool AutoRotate { get; set; }

    // Vehicles with their clear coat, chrome and glass mirroring a photo studio.
    public bool VehicleFinish { get; set; } = true;
    public int Background { get; set; }

    // Light: turns with the camera (always lights the side seen), or fixed at LightAngle around the model.
    public bool LightFollowsCamera { get; set; } = true;
    public float LightAngle { get; set; } = 0.6f;
    public float LightHeight { get; set; } = 0.8f;

    // Colours by VehiclePaintSlot (null: parts keep their texture colour).
    public Vector3[]? PaintColors { get; set; }

    public HashSet<int> HiddenMeshes { get; } = new();

    // Matrices of the bones of a skinned model playing an animation (null: its default pose).
    public Matrix4x4[]? BonePose { get; set; }

    // Lines drawn over the model, in its own space (the piece chosen in the model workshop).
    public List<(Vector3 From, Vector3 To)> OverlayEdges { get; } = [];

    // The last image's camera and the model's placement in it, to find what is under the mouse.
    public Matrix4x4 LastViewProjection { get; private set; }
    public Vector3 ModelOffset { get; private set; }
    public int HighlightedMesh { get; set; } = -1;

    // Objects of the map drawn in grey around the model, placed in the model's own space (null: none).
    public IReadOnlyList<(GpuModel Model, Matrix4x4 Transform)>? Surroundings { get; set; }

    private static readonly Vector3 SurroundingsTint = new(0.55f);

    public Vector2 RequestedSize { get; set; }
    public IntPtr ImageId => _imageId;

    // Result of the last capture (path of the image, or the error), for a message.
    public (string Text, bool Error)? CaptureResult { get; set; }

    public void Open(ViewerItem item, IModelReader? reader, TextureCatalog? textures, ITextureReader? textureReader,
        IReadOnlyDictionary<uint, string>? pool = null)
    {
        if (item != _model.Item)
        {
            HiddenMeshes.Clear();
            HighlightedMesh = -1;
        }
        _model.Open(item, reader, textures, textureReader, pool);
    }

    private static readonly Vector4 OverlayColor = new(1f, 0.3f, 0.25f, 0.95f);

    // Shows the model read again (changed in the workshop), keeping the view and the hidden parts.
    public void Reload(ViewerItem item, IModelReader? reader, TextureCatalog? textures, ITextureReader? textureReader)
    {
        _keepView = true;
        _model.Reload(item, reader, textures, textureReader);
    }

    private bool _keepView;

    // Where ResetView looks from (yaw 0 looks along +Y).
    public (float Yaw, float Pitch) Home { get; set; } = (DefaultYaw, DefaultPitch);

    public void ResetView()
    {
        (Yaw, Pitch) = Home;
        Pan = Vector3.Zero;
        Distance = FitDistance();
    }

    public void SetView(float yaw, float pitch)
    {
        Yaw = yaw;
        Pitch = pitch;
        Pan = Vector3.Zero;
        Distance = FitDistance();
    }

    public float MinDistance => _radius * 0.1f;
    public float MaxDistance => _radius * 12f;
    public float Radius => _radius;

    private float FitDistance() => _radius / MathF.Sin(_camera.FieldOfView * 0.5f) * 0.85f;

    // Pan by a mouse move (pixels of the image).
    public void PanBy(Vector2 delta, float imageHeight)
    {
        float perPixel = 2f * Distance * MathF.Tan(_camera.FieldOfView * 0.5f) / Math.Max(1f, imageHeight);
        _camera.Yaw = Yaw;
        Pan += (-_camera.Right * delta.X + Vector3.Cross(_camera.Right, _camera.Forward) * delta.Y) * perPixel;
    }

    // Free flight, as on the map: the camera moves (world axes, metres) or turns on itself; the orbit's target follows.
    public Vector3 Forward
    {
        get
        {
            _camera.Yaw = Yaw;
            return _camera.Forward;
        }
    }

    public Vector3 Right
    {
        get
        {
            _camera.Yaw = Yaw;
            return _camera.Right;
        }
    }

    public void Fly(Vector3 move) => Pan += move;

    public void Look(float yaw, float pitch)
    {
        var before = Forward;
        Yaw += yaw;
        Pitch += pitch;
        Pan += (Forward - before) * Distance;
    }

    // The whole model in view, seen from the current direction.
    // First trilogy models: ambient light added to their pre-lit colours (see SceneLighting.ClassicAmbient).
    public Vector3 ClassicAmbient { get; set; }

    public void Frame()
    {
        Pan = Vector3.Zero;
        Distance = FitDistance();
    }

    public void RequestCapture(string path, int scale, bool transparent) => _captureRequest = (path, scale, transparent);

    public IntPtr Thumbnail(GpuTexture texture) => _thumbnails.GetValueOrDefault(texture);

    // Takes the model once read, and draws the image if the interface shows it.
    public void Render(ModelRenderer renderer, ImGuiRenderer imgui, GraphicsDevice graphics, ColorRenderer? lines)
    {
        double now = _clock.Elapsed.TotalSeconds;
        float delta = (float)Math.Min(0.1, now - _lastTime);
        _lastTime = now;
        if (_model.Update(renderer))
        {
            _center = (_model.BoundsMin + _model.BoundsMax) * 0.5f;
            _radius = Math.Max(0.05f, Size.Length() * 0.5f);
            if (!_keepView)
            {
                ResetView();
                if (_model.Data?.HiddenAtFirst is { } hidden)
                    HiddenMeshes.UnionWith(hidden);
            }
            _keepView = false;
        }
        UpdateThumbnails(imgui);

        int width = (int)RequestedSize.X, height = (int)RequestedSize.Y;
        if (width < 2 || height < 2)
            return;
        if (AutoRotate)
            Yaw += delta * 0.45f;
        _target ??= new RenderTarget(graphics.Device, graphics.Context);
        var background = Backgrounds[Math.Clamp(Background, 0, Backgrounds.Length - 1)].Color;
        if (_target.Begin(width, height, background) || _imageId == IntPtr.Zero)
        {
            if (_imageId != IntPtr.Zero)
                imgui.UnregisterTexture(_imageId);
            _imageId = imgui.RegisterTexture(_target.View!);
        }
        if (ShowLod)
            _model.RequestLod();
        if ((ShowsLod ? _model.Lod : _model.Model) is not { } model)
            return;
        DrawScene(renderer, lines, model, (float)width / height);

        if (_captureRequest is { } request)
        {
            _captureRequest = null;
            Capture(renderer, graphics, lines, model, width, height, background, request);
        }
    }

    private void DrawScene(ModelRenderer renderer, ColorRenderer? lines, GpuModel model, float aspect, bool capture = false)
    {
        _camera.FieldOfView = Math.Clamp(FieldOfViewDegrees, 10f, 100f) * MathF.PI / 180f;
        _camera.Yaw = Yaw;
        _camera.NearPlane = Math.Max(0.01f, Distance * 0.02f);
        _camera.Position = -_camera.Forward * Distance;
        var viewProjection = _camera.ViewProjection(aspect);
        var offset = -_center - Pan;
        var world = Matrix4x4.CreateTranslation(offset);
        if (!capture)
        {
            LastViewProjection = viewProjection;
            ModelOffset = offset;
        }

        var light = LightFollowsCamera
            ? -_camera.Forward + _camera.Right * -0.4f + Vector3.UnitZ * LightHeight
            : new Vector3(MathF.Cos(LightAngle), MathF.Sin(LightAngle), LightHeight);
        var sceneLighting = renderer.Lighting;
        var sceneShadows = renderer.Shadows;
        renderer.Shadows = null;
        renderer.Lighting = SceneLighting.Studio(light, _camera.Forward, _camera.Right) with { ClassicAmbient = ClassicAmbient };
        renderer.CameraPosition = _camera.Position;
        renderer.VehiclePaint = PaintColors;
        renderer.VehicleFinishes = VehicleFinish;
        renderer.StudioSurroundings = true;
        renderer.HiddenMeshes = HiddenMeshes.Count > 0 && !ShowsLod ? HiddenMeshes : null;
        renderer.HighlightedMesh = HighlightedMesh;
        renderer.BonePose = BonePose;
        renderer.FurScale = FurScale;
        try
        {
            renderer.Wireframe = Shading == ViewerShading.Wireframe;
            renderer.Untextured = Shading == ViewerShading.Clay;
            renderer.Begin(ModelPass.Solid);
            renderer.Draw(model, world, viewProjection, Vector3.One);
            if (Surroundings is { Count: > 0 } around && !capture)
            {
                // Grey and without textures: the map is there to place the model, not to be looked at.
                bool untextured = renderer.Untextured;
                renderer.Untextured = true;
                renderer.BonePose = null;
                foreach (var (other, transform) in around)
                    renderer.Draw(other, transform * world, viewProjection, SurroundingsTint);
                renderer.Untextured = untextured;
                renderer.BonePose = BonePose;
            }
            renderer.Begin(ModelPass.Translucent);
            renderer.Draw(model, world, viewProjection, Vector3.One);
            if (Edges && Shading != ViewerShading.Wireframe)
            {
                // Edges over the model: dark lines, slightly in front.
                renderer.Wireframe = true;
                renderer.Untextured = true;
                renderer.VehiclePaint = null;
                renderer.Begin(ModelPass.Solid);
                renderer.Draw(model, world, viewProjection, new Vector3(0.06f));
            }
        }
        finally
        {
            renderer.Wireframe = false;
            renderer.Untextured = false;
            renderer.VehiclePaint = null;
            renderer.VehicleFinishes = false;
            renderer.StudioSurroundings = false;
            renderer.HiddenMeshes = null;
            renderer.HighlightedMesh = -1;
            renderer.BonePose = null;
            renderer.FurScale = 0f;
            renderer.Lighting = sceneLighting;
            renderer.Shadows = sceneShadows;
        }

        if (lines is null)
            return;
        var min = _model.BoundsMin + offset;
        var max = _model.BoundsMax + offset;
        if (ShowGround)
            AddGround(lines, _model.BoundsMin, _model.BoundsMax, offset);
        if (ShowBounds)
            lines.AddBox(min, max, Matrix4x4.Identity, new Vector4(1f, 0.75f, 0.2f, 0.9f));
        lines.Flush(viewProjection, _camera.Position);
        if (OverlayEdges.Count > 0 && !capture)
        {
            foreach (var (from, to) in OverlayEdges)
                lines.AddLine(from + offset, to + offset, OverlayColor);
            lines.Flush(viewProjection, _camera.Position, onTop: true);
        }
    }

    // Grid under the model: 1 m squares (5 m for big models), one line in two brighter.
    // Snapped in model space, then moved with the model: snapping after the pan would make the grid slide under it.
    private void AddGround(ColorRenderer lines, Vector3 min, Vector3 max, Vector3 offset)
    {
        float step = _radius > 12f ? 5f : _radius > 4f ? 1f : 0.25f;
        float extent = MathF.Ceiling(_radius * 1.6f / step) * step;
        var middle = (min + max) * 0.5f;
        float cx = MathF.Round(middle.X / step) * step + offset.X, cy = MathF.Round(middle.Y / step) * step + offset.Y;
        float z = min.Z + offset.Z;
        int count = (int)(extent / step);
        for (int i = -count; i <= count; i++)
        {
            float alpha = i == 0 ? 0.35f : i % 5 == 0 ? 0.2f : 0.09f;
            var color = new Vector4(1f, 1f, 1f, alpha);
            lines.AddLine(new Vector3(cx + i * step, cy - extent, z), new Vector3(cx + i * step, cy + extent, z), color);
            lines.AddLine(new Vector3(cx - extent, cy + i * step, z), new Vector3(cx + extent, cy + i * step, z), color);
        }
    }

    private void Capture(ModelRenderer renderer, GraphicsDevice graphics, ColorRenderer? lines, GpuModel model, int width, int height,
        Vector4 background, (string Path, int Scale, bool Transparent) request)
    {
        try
        {
            int scale = Math.Clamp(request.Scale, 1, 4);
            int w = Math.Min(width * scale, 8192), h = Math.Min(height * scale, 8192);
            _capture ??= new RenderTarget(graphics.Device, graphics.Context);
            _capture.Begin(w, h, request.Transparent ? background with { W = 0f } : background);
            bool ground = ShowGround;
            if (request.Transparent)
                ShowGround = false;
            DrawScene(renderer, lines, model, (float)w / h, capture: true);
            ShowGround = ground;
            var pixels = _capture.ReadPixels();
            string path = request.Path;
            Task.Run(() =>
            {
                try
                {
                    SavePng(pixels, w, h, path);
                    CaptureResult = (path, false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException)
                {
                    CaptureResult = (ex.Message, true);
                }
            });
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or OutOfMemoryException)
        {
            CaptureResult = (ex.Message, true);
        }
    }

    private static void SavePng(byte[] pixels, int width, int height, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(pixels, y * width * 4, data.Scan0 + y * data.Stride, width * 4);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private void UpdateThumbnails(ImGuiRenderer imgui)
    {
        if (_thumbnailsVersion == _model.Version)
            return;
        _thumbnailsVersion = _model.Version;
        foreach (var id in _thumbnails.Values)
            imgui.UnregisterTexture(id);
        _thumbnails.Clear();
        foreach (var texture in _model.Textures)
            _thumbnails[texture.Texture] = imgui.RegisterTexture(texture.Texture);
    }

    public void Dispose()
    {
        _model.Dispose();
        _target?.Dispose();
        _target = null;
        _capture?.Dispose();
        _capture = null;
    }
}
