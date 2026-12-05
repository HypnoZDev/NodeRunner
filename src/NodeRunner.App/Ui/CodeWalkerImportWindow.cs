using System.Numerics;
using ImGuiNET;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// Importing a CodeWalker project (.cwproj): what each listed file becomes (edited in NodeRunner, copied as is, not
// found, left out), then the import into a new project.
internal sealed class CodeWalkerImportWindow
{
    public const string Title = $"{Icons.ArrowDownToLine}  Importer un projet CodeWalker###CodeWalkerImport";
    private const string DefaultCodeWalkerName = "New CodeWalker Project";
    private const float Width = 640f;

    private bool _open;
    private CodeWalkerProject? _project;
    private string? _problem;
    private string _name = "";

    public bool BrowseRequested { get; set; }

    // Set when "Import" is pressed: the files to copy and the project name; MainForm imports them.
    public (CodeWalkerProject Project, string Name)? ImportRequested { get; set; }

    public void Open(string file)
    {
        _open = true;
        _problem = null;
        _project = null;
        try
        {
            _project = CodeWalkerProject.Read(file);
            // CodeWalker's default name says nothing: the folder of the project says more.
            _name = _project.Name == DefaultCodeWalkerName
                ? Path.GetFileName(Path.GetDirectoryName(_project.ProjectFile)) ?? _project.Name
                : _project.Name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _problem = ex.Message;
        }
    }

    public void OpenEmpty()
    {
        _open = true;
        _problem = null;
        _project = null;
    }

    public void Close() => _open = false;

    public static string StateText(CodeWalkerFileState state) => state switch
    {
        CodeWalkerFileState.Editable => L("modifiable"),
        CodeWalkerFileState.CopiedAsIs => L("copié tel quel"),
        CodeWalkerFileState.Missing => L("introuvable"),
        CodeWalkerFileState.SameName => L("même nom qu'un autre"),
        _ => L("non repris"),
    };

    private static Vector4 StateColor(CodeWalkerFileState state) => state switch
    {
        CodeWalkerFileState.Editable => new Vector4(0.40f, 0.80f, 0.45f, 1f),
        CodeWalkerFileState.CopiedAsIs => ImGui.GetStyle().Colors[(int)ImGuiCol.Text],
        CodeWalkerFileState.Missing => UiTheme.Error,
        _ => new Vector4(0.95f, 0.65f, 0.25f, 1f),
    };

    public void Draw()
    {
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
            DrawContent();
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsKeyPressed(ImGuiKey.Escape))
                _open = false;
        }
        ImGui.End();
    }

    private void DrawContent()
    {
        if (Widgets.Button(L($"{Icons.FolderOpen}  Choisir un fichier .cwproj...")))
            BrowseRequested = true;
        ImGui.Spacing();
        if (_problem is { } problem)
        {
            ImGui.PushTextWrapPos(Width - 32f);
            ImGui.TextColored(UiTheme.Error, problem);
            ImGui.PopTextWrapPos();
            return;
        }
        if (_project is not { } project)
        {
            Widgets.Hint(L("Choisis le fichier .cwproj enregistré par la fenêtre Projet de CodeWalker : ses fichiers sont copiés dans un nouveau projet NodeRunner, le dossier d'origine n'est pas modifié."), wrap: true);
            return;
        }

        ImGui.TextDisabled(project.ProjectFile);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(L("Nom du projet"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputText("##cw_name", ref _name, 80);
        ImGui.Spacing();

        int Count(CodeWalkerFileState state) => project.Files.Count(f => f.State == state);
        Summary(Count(CodeWalkerFileState.Editable), CodeWalkerFileState.Editable, L("modifiable(s) dans NodeRunner (objets, types, collisions, routes)"));
        Summary(Count(CodeWalkerFileState.CopiedAsIs), CodeWalkerFileState.CopiedAsIs, L("copié(s) tel(s) quel(s) : modèles, textures, navmesh, scénarios, remis à l'export"));
        Summary(Count(CodeWalkerFileState.Missing), CodeWalkerFileState.Missing, L("introuvable(s) à l'endroit indiqué par le projet"));
        Summary(Count(CodeWalkerFileState.SameName), CodeWalkerFileState.SameName, L("en double : même nom qu'un autre fichier, le premier listé est gardé (FiveM charge par nom)"));
        Summary(Count(CodeWalkerFileState.OutOfScope), CodeWalkerFileState.OutOfScope, L("non repris (trains, audio) : à ajouter à la ressource à la main"));
        ImGui.Spacing();

        if (project.Files.Count == 0)
            Widgets.Hint(L("Ce projet ne liste aucun fichier."));
        else if (ImGui.BeginTable("##cw_files", 4, ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable,
                     new Vector2(0f, Math.Min(320f, (project.Files.Count + 1) * ImGui.GetFrameHeightWithSpacing() + 4f))))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(L("Fichier"), ImGuiTableColumnFlags.WidthStretch, 0.35f);
            ImGui.TableSetupColumn(L("Famille"), ImGuiTableColumnFlags.WidthFixed, 70f);
            ImGui.TableSetupColumn(L("Devenu"), ImGuiTableColumnFlags.WidthFixed, 140f);
            ImGui.TableSetupColumn(L("Dossier d'origine"), ImGuiTableColumnFlags.WidthStretch, 0.65f);
            ImGui.TableHeadersRow();
            foreach (var file in project.Files)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(file.FileName);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(L(file.Family));
                ImGui.TableNextColumn();
                ImGui.TextColored(StateColor(file.State), StateText(file.State));
                if (ImGui.IsItemHovered() && Explain(file) is { } why)
                    ImGui.SetTooltip(why);
                ImGui.TableNextColumn();
                ImGui.TextDisabled(Path.GetDirectoryName(file.FullPath) ?? "");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(file.FullPath);
            }
            ImGui.EndTable();
        }
        ImGui.Spacing();

        int taken = project.Taken.Count();
        if (Widgets.PrimaryButton(L($"{Icons.ArrowDownToLine}  Importer ({taken} fichier(s))##cw_import")) && taken > 0 && _name.Trim().Length > 0)
        {
            ImportRequested = (project, _name.Trim());
            _open = false;
        }
        ImGui.SameLine();
        if (Widgets.Button(L("Annuler##cw_cancel")))
            _open = false;
        if (taken == 0)
            Widgets.Hint(L("Aucun fichier à importer : les fichiers listés sont introuvables ou hors du mapping de carte."), wrap: true);
        else
            Widgets.Hint(L("Les fichiers manquants pourront être ajoutés ensuite (Projet > Ajouter des fichiers). Un rapport « import-codewalker.md » est gardé dans le dossier du projet."), wrap: true);
    }

    private static void Summary(int count, CodeWalkerFileState state, string text)
    {
        if (count == 0)
            return;
        ImGui.TextColored(StateColor(state), $"{count}");
        ImGui.SameLine();
        ImGui.TextUnformatted(text);
    }

    private static string? Explain(CodeWalkerFile file) => file.State switch
    {
        CodeWalkerFileState.Missing => L($"Le projet indique : {file.Listed}\nRemets le fichier à cet endroit puis rouvre le .cwproj, ou ajoute-le au projet plus tard."),
        CodeWalkerFileState.SameName => L($"Gardé à la place : {file.KeptInstead}"),
        CodeWalkerFileState.OutOfScope => L("NodeRunner ne reprend pas encore ces fichiers : copie-les dans la ressource exportée et déclare-les dans son fxmanifest.lua."),
        _ => null,
    };
}
