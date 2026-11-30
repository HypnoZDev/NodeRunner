using ImGuiNET;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using static NodeRunner.Editor.EntityDependencies;

namespace NodeRunner.App.Ui;

internal sealed partial class PropertiesPanel
{
    // Opens the "add files to the project" dialog.
    public Action? AddFiles { get; set; }

    private (MapEntity Entity, uint Archetype, MapLibrary Library, int Version)? _dependenciesOf;
    private List<Link> _dependencies = [];

    // Section title: the number of missing links shows even while the section is closed.
    private string DependenciesTitle(MapEntity entity, MapLibrary library)
    {
        var key = (entity, entity.ArchetypeHash, library, state.History.Version);
        if (_dependenciesOf != key)
        {
            _dependenciesOf = key;
            _dependencies = BuildDependencies(entity, library);
        }
        int errors = _dependencies.Count(l => l.Status == Status.Error);
        int warnings = _dependencies.Count(l => l.Status == Status.Warning);
        return errors > 0 ? L($"Dépendances  {Icons.X} {errors}")
            : warnings > 0 ? L($"Dépendances  {Icons.TriangleAlert} {warnings}")
            : L("Dépendances");
    }

    // The files the object needs in game, one line each; a sentence and an action only on the missing ones.
    private void DrawDependencies(MapEntity entity, MapLibrary library, HashNames names)
    {
        var archetype = library.GetArchetype(entity.ArchetypeHash);

        if (ImGui.BeginTable("##dependencies", 3, ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("state", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("file", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("role", ImGuiTableColumnFlags.WidthFixed);
            foreach (var link in _dependencies)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var (icon, color) = link.Status switch
                {
                    Status.Ok => (Icons.Check, UiTheme.Success),
                    Status.Error => (Icons.X, UiTheme.Error),
                    Status.Warning => (Icons.TriangleAlert, UiTheme.Warning),
                    Status.Info => (Icons.Info, UiTheme.TextMuted),
                    _ => ("-", UiTheme.TextMuted),
                };
                ImGui.TextColored(color, icon);
                ImGui.TableNextColumn();
                string file = FileLabel(link, entity, archetype, names);
                ImGui.TextColored(link.Status == Status.Skipped ? UiTheme.TextMuted : UiTheme.Text, Widgets.Fit(file, ImGui.GetContentRegionAvail().X));
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                    ImGui.SetTooltip(link.File is { } path ? $"{path}\n{RoleTip(link.Role)}" : RoleTip(link.Role));
                ImGui.TableNextColumn();
                ImGui.TextColored(UiTheme.TextMuted, Detail(link));
            }
            ImGui.EndTable();
        }

        // Only what is wrong gets a sentence.
        foreach (var link in _dependencies.Where(l => l.Status is Status.Error or Status.Warning or Status.Info))
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(link.Status switch { Status.Error => UiTheme.Error, Status.Warning => UiTheme.Warning, _ => UiTheme.TextMuted },
                Explanation(link, entity, archetype, names));
            ImGui.PopTextWrapPos();
        }
        if (_dependencies.Any(l => l.Status is Status.Error or Status.Warning) && state.Project is not null && AddFiles is { } add)
        {
            if (Widgets.Button(L($"{Icons.ArrowDownToLine}  Ajouter des fichiers au projet...##dependencies_add"),
                    L("Ajoute les .ytyp, .ydr, .yft, .ydd, .ytd manquants (ou leurs exports XML) ; la carte est rechargée, puis la liste revérifiée.")))
                add();
        }
        if (Widgets.Button(L($"{Icons.RefreshCw}  Revérifier##dependencies_again")))
            _dependencies = BuildDependencies(entity, library);
    }

    private List<Link> BuildDependencies(MapEntity entity, MapLibrary library)
    {
        var world = state.World;
        var archetype = library.GetArchetype(entity.ArchetypeHash);
        string? model = archetype is { Kind: not ArchetypeKind.Interior } && world.Models?.Locate(archetype) is { } location ? location.Path : null;
        string? textures = archetype is { TextureDictionaryHash: not 0 } ? world.Textures?.Locate(archetype.TextureDictionaryHash) : null;
        bool proxyOrder = state.Project is { } project && archetype is { Kind: ArchetypeKind.Interior }
            && ResourceExtras.ReadLines(project.Folder).Any(l => l.Contains("INTERIOR_PROXY_ORDER_FILE", StringComparison.OrdinalIgnoreCase));
        var map = entity.Map ?? entity.Interior?.Map;
        bool ours = map is null || map.IsCustom || map.IsSaved || state.MapsToSave.Contains(map);
        return Build(new EntityDependencies.Input(map?.FilePath, ours, archetype is null ? null : library.GetArchetypeFile(entity.ArchetypeHash),
            archetype, model, textures, proxyOrder));
    }

    private static string FileLabel(Link link, MapEntity entity, Archetype? archetype, HashNames names) => link.Role switch
    {
        _ when link.File is { } file && link.Role != Role.TypeRequest => Path.GetFileName(file),
        Role.Placement => L("(carte du projet, pas encore enregistrée)"),
        Role.Archetype => names.Describe(entity.ArchetypeHash),
        Role.Model => archetype is null ? L("modèle") : $"{names.Describe(archetype.AssetType == ArchetypeAssetType.DrawableDictionary ? archetype.DrawableDictionaryHash : archetype.AssetNameHash)}{ModelExtension(archetype)}",
        Role.Textures => archetype is { TextureDictionaryHash: not 0 } ? $"{names.Describe(archetype.TextureDictionaryHash)}.ytd" : L("textures"),
        Role.TypeRequest => "fxmanifest.lua",
        Role.ProxyOrder => "interiorproxies.meta",
        _ => "",
    };

    private static string ModelExtension(Archetype archetype) => archetype.AssetType switch
    {
        ArchetypeAssetType.Fragment => ".yft",
        ArchetypeAssetType.DrawableDictionary => ".ydd",
        _ => ".ydr",
    };

    private static string Detail(Link link) => link.Role switch
    {
        Role.Placement => L("placement") + SourceText(link.Source),
        Role.Archetype => link.Source == Source.Missing ? L("archétype introuvable") : L("archétype") + SourceText(link.Source),
        Role.Model => link.Status == Status.Skipped ? L("modèle") : link.Source == Source.Missing ? L("modèle introuvable") : L("modèle") + SourceText(link.Source),
        Role.Textures => link.Status == Status.Skipped ? L("textures")
            : link.Source switch
            {
                Source.InModel => L("textures dans le modèle"),
                Source.NotNeeded => L("pas de dictionnaire"),
                Source.Missing => L("textures introuvables"),
                _ => L("textures") + SourceText(link.Source),
            },
        Role.TypeRequest => L("DLC_ITYP_REQUEST · écrit à l'export"),
        Role.ProxyOrder => link.Status == Status.Ok ? L("INTERIOR_PROXY_ORDER_FILE déclaré") : L("non déclaré · facultatif"),
        _ => "",
    };

    private static string SourceText(Source source) => source switch
    {
        Source.Game => L(" · jeu"),
        Source.Project => L(" · projet"),
        Source.Library => L(" · bibliothèque"),
        _ => "",
    };

    private static string RoleTip(Role role) => role switch
    {
        Role.Placement => L("Le YMAP qui pose l'objet sur la carte."),
        Role.Archetype => L("Le type de l'objet, défini dans un .ytyp : son modèle, ses textures, sa distance d'affichage."),
        Role.Model => L("Le modèle 3D (.ydr, .yft ou .ydd) nommé par le type."),
        Role.Textures => L("Le dictionnaire de textures (.ytd) nommé par le type."),
        Role.TypeRequest => L("Le .ytyp du projet est déclaré dans fxmanifest.lua (data_file 'DLC_ITYP_REQUEST') : sans cette ligne, FiveM ne charge pas le type."),
        Role.ProxyOrder => L("Ordre des intérieurs pour OneSync (data_file 'INTERIOR_PROXY_ORDER_FILE')."),
        _ => "",
    };

    // An object placed by the game's own maps: the same in the original game.
    private static string Explanation(Link link, MapEntity entity, Archetype? archetype, HashNames names) =>
        link.Status == Status.Info && link.Role is Role.Archetype or Role.Model or Role.Textures
            ? L($"{MissingText(link, entity, archetype, names)} C'est déjà le cas dans le jeu d'origine (objet de script ou resté du développement) : rien à corriger.")
            : link.Role == Role.ProxyOrder
                ? L("Pas d'ordre des intérieurs déclaré. Rien à faire en général ; à ajouter seulement si des joueurs clignotent ou disparaissent aux portes de cet intérieur sur un serveur OneSync (un fichier mal réglé peut faire planter le jeu).")
                : MissingText(link, entity, archetype, names);

    private static string MissingText(Link link, MapEntity entity, Archetype? archetype, HashNames names) => link.Role switch
    {
        Role.Archetype => L($"Aucun .ytyp ne définit « {names.Describe(entity.ArchetypeHash)} » : l'objet sera invisible en jeu. Ajoute au projet le .ytyp qui le définit."),
        Role.Model => L($"« {FileLabel(link, entity, archetype, names)} » n'est ni dans le jeu ni dans le projet : l'objet sera invisible en jeu (on peut parfois marcher dessus)."),
        Role.Textures => L($"« {FileLabel(link, entity, archetype, names)} » est introuvable : l'objet peut apparaître sans textures, ou invisible."),
        _ => "",
    };
}
