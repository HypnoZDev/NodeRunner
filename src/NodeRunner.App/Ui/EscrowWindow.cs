using System.Numerics;
using ImGuiNET;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// "Prepare for Asset Escrow" assistant: pick a resource, see what will be protected, write the ZIP for the Cfx portal,
// then the next steps. The folder and save dialogs are shown by MainForm (BrowseRequested / SaveRequested).
internal sealed class EscrowWindow
{
    public const string Title = $"{Icons.Package}  Préparer pour Asset Escrow###AssetEscrow";
    private const string PortalUrl = "https://portal.cfx.re/assets/created-assets";
    private const float Width = 460f;

    private bool _open;
    private string? _folder;
    private string _name = "";
    private EscrowPackage.Plan? _plan;
    private long _bytes;
    private int _locked;
    private string? _problem;

    private Task? _writing;
    private CancellationTokenSource? _cancel;
    private volatile int _written;
    private string? _zip;
    private string? _error;
    private bool _done;

    public bool BrowseRequested { get; set; }

    public bool SaveRequested { get; set; }

    public string SuggestedName => $"{_name}-escrow.zip";

    public bool IsOpen => _open;

    // folder: the resource, empty to choose it in the window.
    public void Open(string folder)
    {
        if (_writing is not null)
        {
            _open = true;
            return;
        }
        Reset();
        _open = true;
        if (folder.Length > 0)
            Load(folder);
    }

    public void Load(string folder)
    {
        Reset();
        _folder = Path.GetFullPath(folder).TrimEnd('\\', '/');
        _name = Path.GetFileName(_folder);
        string manifest = Path.Combine(_folder, FiveMResource.ManifestFileName);
        if (!File.Exists(manifest) && File.Exists(Path.Combine(_folder, "__resource.lua")))
            manifest = Path.Combine(_folder, "__resource.lua");
        if (!File.Exists(manifest))
        {
            _problem = L("Pas de fxmanifest.lua dans ce dossier : choisis le dossier de la ressource elle-même.");
            return;
        }
        List<(string Path, long Bytes, byte[] Head)> files;
        string lua;
        try
        {
            lua = File.ReadAllText(manifest);
            files = [.. Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Select(f =>
            {
                using var stream = File.OpenRead(f);
                var head = new byte[4];
                return (Path.GetRelativePath(_folder, f).Replace('\\', '/'), stream.Length, head[..stream.Read(head)]);
            })];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _problem = L($"Impossible de lire la ressource (fichier verrouillé ?) :\n{ex.Message}");
            return;
        }
        if (files.Any(f => EscrowCheck.IsEncrypted(f.Head)))
        {
            _problem = L("Cette ressource est déjà protégée par Asset Escrow : il faut partir de la version d'origine, non chiffrée.");
            return;
        }
        var plan = EscrowPackage.Prepare(_name, [.. files.Select(f => f.Path)], lua);
        _bytes = files.Where(f => plan.Entries.Any(e => e.Source == f.Path)).Sum(f => f.Bytes);
        if (_bytes > EscrowCheck.MaxUploadBytes)
        {
            _problem = L($"La ressource fait {_bytes / (1024.0 * 1024 * 1024):0.00} Go : le portail Cfx refuse plus de 1 Go. Réduis la taille des textures ou partage le mapping en plusieurs ressources.");
            return;
        }
        _locked = plan.Entries.Count(e => e.Target.StartsWith($"{_name}/{EscrowPackage.LockedFolder}/", StringComparison.Ordinal))
                  + plan.Entries.Count(e => e.Source.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) && !plan.OpenScripts.Contains(e.Source));
        _plan = plan;
    }

    // Writes the ZIP in the background; the window follows it.
    public void Start(string zip)
    {
        if (_plan is not { } plan || _folder is not { } folder || _writing is not null)
            return;
        _zip = zip;
        _error = null;
        _written = 0;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _writing = Task.Run(() =>
        {
            try
            {
                EscrowPackage.Write(folder, plan, zip, n => _written = n, token);
            }
            catch
            {
                try { File.Delete(zip + ".tmp"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }, token);
    }

    public void Draw()
    {
        FinishWriting();
        if (!_open)
            return;
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSizeConstraints(new Vector2(Width, 0f), new Vector2(Width, float.MaxValue));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16, 14));
        bool visible = ImGui.Begin(L(Title), ref _open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar();
        if (visible)
        {
            if (_done)
                DrawDone();
            else
                DrawSteps();
            if (_writing is null && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsKeyPressed(ImGuiKey.Escape))
                _open = false;
        }
        ImGui.End();
        if (!_open)
            _cancel?.Cancel();
    }

    private void DrawSteps()
    {
        Widgets.Hint(L("Pour vendre ton mapping sur Tebex : NodeRunner range les fichiers comme Asset Escrow l'attend et fait un ZIP à envoyer sur portal.cfx.re. Ta ressource n'est pas modifiée."), wrap: true);
        ImGui.Spacing();

        if (Widgets.Section(L("1. Ressource"), "escrow_resource"))
        {
            if (_folder is null)
            {
                if (Widgets.Button(L($"{Icons.FolderOpen}  Choisir le dossier de la ressource..."), L("Le dossier qui contient fxmanifest.lua"), -1, _writing is null))
                    BrowseRequested = true;
            }
            else
            {
                if (Widgets.BeginProperties("##escrow_folder", 0.42f))
                {
                    Widgets.PropertyText(L("Ressource"), _name, _folder);
                    if (_plan is { } plan)
                    {
                        Widgets.PropertyText(L("Fichiers dans le ZIP"), Widgets.Count(plan.Entries.Count));
                        Widgets.PropertyText(L("Protégés"), Widgets.Count(_locked), L("Modèles (.ydr / .ydd / .yft) et scripts Lua : chiffrés par Asset Escrow."), UiTheme.Success);
                        Widgets.PropertyText(L("Lisibles"), Widgets.Count(plan.Entries.Count - _locked), L("Textures, collisions, cartes et configuration : Asset Escrow ne les chiffre jamais."));
                        if (plan.OpenScripts.Count > 0)
                            Widgets.PropertyText(L("Configuration"), string.Join(", ", plan.OpenScripts), L("Scripts laissés lisibles pour que l'acheteur puisse les régler."));
                        if (plan.LeftOut.Count > 0)
                            Widgets.PropertyText(L("Retirés"), Widgets.Count(plan.LeftOut.Count), L("Fichiers de NodeRunner ou de Windows :") + "\n" + string.Join("\n", plan.LeftOut));
                        Widgets.PropertyText(L("Taille"), L($"{_bytes / (1024.0 * 1024):0.0} Mo (1 Go au plus)"));
                    }
                    Widgets.EndProperties();
                }
                if (_problem is { } problem)
                    Message(problem, UiTheme.Warning);
                if (Widgets.Button(L("Changer de ressource..."), enabled: _writing is null))
                    BrowseRequested = true;
            }
        }

        if (Widgets.Section(L("2. Créer le ZIP"), "escrow_zip"))
        {
            if (_writing is not null && _plan is { } plan)
            {
                float done = plan.Entries.Count == 0 ? 1f : _written / (float)plan.Entries.Count;
                ImGui.ProgressBar(done, new Vector2(-1f, 0f), L($"Écriture du ZIP : {_written} / {plan.Entries.Count}"));
                if (Widgets.Button(L("Annuler"), width: -1))
                    _cancel?.Cancel();
            }
            else
            {
                Widgets.Hint(_plan is null
                    ? L("Choisis d'abord une ressource sans problème.")
                    : L("Choisis où enregistrer le ZIP. Les modèles vont dans stream/locked, le reste dans stream/unlocked, et le fxmanifest.lua reçoit escrow_ignore."), wrap: true);
                if (_error is { } error)
                    Message(error, UiTheme.Warning);
                ImGui.BeginDisabled(_plan is null);
                if (Widgets.PrimaryButton(L($"{Icons.Package}  Créer le ZIP..."), -1))
                    SaveRequested = true;
                ImGui.EndDisabled();
            }
        }
    }

    private void DrawDone()
    {
        ImGui.PushFont(UiTheme.TitleFont);
        ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.Success);
        ImGui.TextUnformatted(L($"{Icons.Check}  ZIP prêt"));
        ImGui.PopStyleColor();
        ImGui.PopFont();
        if (_plan is { } plan && Widgets.BeginProperties("##escrow_done", 0.42f))
        {
            Widgets.PropertyText(L("Ressource"), _name, _folder);
            Widgets.PropertyText(L("Protégés"), Widgets.Count(_locked), L("Modèles et scripts Lua : chiffrés par Asset Escrow."), UiTheme.Success);
            Widgets.PropertyText(L("Lisibles"), Widgets.Count(plan.Entries.Count - _locked), L("Textures, collisions, cartes et configuration."));
            Widgets.PropertyText(L("Fichier"), Path.GetFileName(_zip) ?? "", _zip);
            Widgets.EndProperties();
        }
        if (Widgets.Button(L($"{Icons.FolderOpen}  Ouvrir le dossier du ZIP"), width: -1) && _zip is not null && File.Exists(_zip))
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_zip}\"");

        if (Widgets.Section(L("Étapes suivantes"), "escrow_next"))
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Width - 40f);
            ImGui.TextUnformatted(L("1. Sur portal.cfx.re, « Create an asset » : envoie ce ZIP."));
            ImGui.TextUnformatted(L("2. Sur Tebex, crée un paquet de type « FiveM Asset » et choisis-y cet asset."));
            ImGui.PopTextWrapPos();
            Widgets.Hint(L("Textures (.ytd), collisions (.ybn) et cartes (.ymap / .ytyp) ne sont jamais chiffrées par Asset Escrow : seuls les modèles et les scripts le sont."), wrap: true);
            if (Widgets.Button(L($"{Icons.Globe}  Ouvrir portal.cfx.re"), width: -1))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PortalUrl) { UseShellExecute = true });
        }

        ImGui.Spacing();
        float half = Widgets.SplitWidth(2);
        if (Widgets.Button(L("Préparer une autre ressource"), width: half))
        {
            Reset();
            BrowseRequested = true;
        }
        ImGui.SameLine();
        if (Widgets.PrimaryButton(L("Terminer"), half))
            _open = false;
    }

    private void FinishWriting()
    {
        if (_writing is not { IsCompleted: true } task)
            return;
        _writing = null;
        _cancel?.Dispose();
        _cancel = null;
        if (task.IsCanceled || task.Exception?.InnerException is OperationCanceledException)
            return;
        if (task.Exception?.InnerException is { } ex)
        {
            _error = L($"Le ZIP n'a pas pu être écrit :\n{ex.Message}");
            return;
        }
        _done = true;
    }

    private void Reset()
    {
        _folder = null;
        _name = "";
        _plan = null;
        _bytes = 0;
        _locked = 0;
        _problem = null;
        _zip = null;
        _error = null;
        _done = false;
    }

    private static void Message(string text, Vector4 color)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Width - 40f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
        ImGui.Spacing();
    }
}
