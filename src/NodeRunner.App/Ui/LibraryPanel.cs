using System.Numerics;
using ImGuiNET;
using NodeRunner.App.World;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;

namespace NodeRunner.App.Ui;

// Prop library (docked under the 3D view): pictures of the addon props shared by every project, filtered by pack or
// favourites, and a short choice of the game's props by kind; double-click or drag into the 3D view to place one.
internal sealed unsafe class LibraryPanel(AppState state, Action<uint> openInViewer)
{
    public const string Title = $"{Icons.LibraryBig}  Bibliothèque###Bibliothèque";

    private const float MinTile = 72f;
    private const float MaxTile = 160f;
    private const string FavoritesFilter = "\u0001favorites";
    private const string PacksFilter = "\u0001packs";
    private const string AssembliesFilter = "\u0001assemblies";
    private const string SelectionFilter = "\u0002";
    // Game models found by name beyond the short choice, at most (a search like "prop_" matches thousands).
    private const int MaxCatalogMatches = 300;

    private MapLibrary? _builtFor;
    private Task<List<ViewerItem>>? _building;
    private Task<List<ViewerItem>>? _catalogBuilding;
    private List<ViewerItem> _all = [];
    // Every object type of the game, read once a search is typed in "Everything".
    private List<ViewerItem> _catalog = [];
    private List<(string? Title, List<ViewerItem> Rows)> _sections = [];
    private (string Search, string? Pack, int Favorites, List<ViewerItem> All, List<ViewerItem> Catalog) _rowsBuiltFor;
    private List<(string Pack, int Count)> _packs = [];
    private List<ViewerItem>[] _selection = [];
    private string _search = "";
    private string? _pack;
    private ViewerItem? _selected;
    private ViewerItem? _dragging;
    private float _tile = 96f;
    private List<ObjectAssembly>? _assemblies;
    private string _assemblyName = "";
    private string? _assemblyError;
    private bool _focusAssemblyName;
    private ObjectAssembly? _assemblyToDelete;

    public int Count => _all.Count;

    private static string SelectionKey(int category) => SelectionFilter + category;

    private int? SelectedCategory =>
        _pack is { } pack && pack.StartsWith(SelectionFilter, StringComparison.Ordinal) && int.TryParse(pack.AsSpan(1), out int index)
        && index < _selection.Length ? index : null;

    private IEnumerable<ViewerItem> SelectionItems => _selection.SelectMany(c => c);

    public void Draw(ref bool open)
    {
        DropInScene();
        bool visible = ImGui.Begin(L(Title), ref open);
        if (visible && !state.Features.Editing)
        {
            Widgets.Hint(L("La bibliothèque place des props dans un projet GTA V : indisponible dans ce jeu."), wrap: true);
        }
        else if (visible)
        {
            Update();
            DrawToolbar();
            if (_pack == AssembliesFilter)
                DrawAssemblies();
            else if (_all.Count == 0 && _pack == PacksFilter)
                DrawEmpty();
            else
                DrawGrid();
        }
        ImGui.End();
    }

    private void Update()
    {
        var world = state.World;
        if (world.Maps != _builtFor)
        {
            _builtFor = world.Maps;
            _building = world.Maps is null ? null : Task.Run(() => ViewerCatalog.LibraryItems(world));
            _selection = world.Maps is null ? [] : PropSelection.Categories.Select(c => PropSelection.Items(c, world)).ToArray();
            _catalog = [];
            _catalogBuilding = null;
            _rowsBuiltFor = default;
        }
        if (_catalogBuilding is null && _catalog.Count == 0 && world.Maps is not null && _search.Trim().Length > 0
            && _pack is null or FavoritesFilter)
            _catalogBuilding = Task.Run(() => ViewerCatalog.GameObjects(world));
        if (_catalogBuilding is { IsCompleted: true } catalog)
        {
            _catalogBuilding = null;
            _catalog = catalog.IsCompletedSuccessfully ? catalog.Result : [];
        }
        if (_building is { IsCompleted: true } done)
        {
            _building = null;
            _all = done.Result;
            _packs = _all.GroupBy(i => i.Pack ?? "", StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, g.Count())).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
            if (_pack is not null && _pack != FavoritesFilter && _pack != PacksFilter && SelectedCategory is null
                && !_packs.Any(p => string.Equals(p.Pack, _pack, StringComparison.OrdinalIgnoreCase)))
                _pack = null;
            if (_selected is not null)
                _selected = _all.Concat(SelectionItems).FirstOrDefault(i => i.Name == _selected.Name);
        }
    }

    private HashSet<string> Favorites => _favorites.Count == state.Settings.LibraryFavorites.Count
        ? _favorites
        : _favorites = state.Settings.LibraryFavorites.ToHashSet(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> _favorites = new(StringComparer.OrdinalIgnoreCase);

    private bool IsFavorite(ViewerItem item) => Favorites.Contains(item.Name);

    private void ToggleFavorite(ViewerItem item)
    {
        var list = state.Settings.LibraryFavorites;
        if (list.RemoveAll(n => string.Equals(n, item.Name, StringComparison.OrdinalIgnoreCase)) == 0)
            list.Add(item.Name);
        _favorites = list.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _rowsBuiltFor = default;
        state.SaveSettings();
    }

    private void DrawToolbar()
    {
        Widgets.SearchField("##library_search", L("Chaise, table, prop_bench..."), ref _search, width: Math.Min(240f, ImGui.GetContentRegionAvail().X * 0.3f));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
            ImGui.SetTooltip(L("Cherche par nom en français ou en anglais, par nom technique du jeu (prop_chair_01a) ou par nom de pack.\n« Tout » cherche dans les props du jeu ET dans tes packs."));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(220f, ImGui.GetContentRegionAvail().X * 0.3f));
        string everything = L("Tout : jeu et packs");
        string packs = L($"Mes packs ({_all.Count} props importés)");
        string favorites = L($"{Icons.Star}  Favoris ({Favorites.Count})");
        string current = _pack switch
        {
            null => everything,
            PacksFilter => packs,
            FavoritesFilter => favorites,
            AssembliesFilter => L($"{Icons.Layers}  Assemblages"),
            "" => L("(racine de la bibliothèque)"),
            _ when SelectedCategory is { } category => PropSelection.Categories[category].Label,
            _ => _pack,
        };
        if (ImGui.BeginCombo("##library_pack", current))
        {
            if (ImGui.Selectable(everything, _pack is null))
                _pack = null;
            if (ImGui.Selectable(favorites, _pack == FavoritesFilter))
                _pack = FavoritesFilter;
            if (ImGui.Selectable(L($"{Icons.Layers}  Assemblages"), _pack == AssembliesFilter))
                ShowAssemblies(false);
            ImGui.SeparatorText(L("Mes packs"));
            if (ImGui.Selectable(packs, _pack == PacksFilter))
                _pack = PacksFilter;
            foreach (var (pack, count) in _packs)
            {
                if (ImGui.Selectable($"    {(pack.Length == 0 ? L("(racine de la bibliothèque)") : pack)} ({count})##pack_{pack}", _pack == pack))
                    _pack = pack;
            }
            ImGui.SeparatorText(L("Props du jeu"));
            for (int i = 0; i < _selection.Length; i++)
            {
                if (_selection[i].Count > 0
                    && ImGui.Selectable($"{PropSelection.Categories[i].Label} ({_selection[i].Count})##selection_{i}", _pack == SelectionKey(i)))
                    _pack = SelectionKey(i);
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        bool canPlace = _selected is not null;
        if (Widgets.Button(L($"{Icons.MapPinned}  Placer##library_place"),
                _selected is null ? L("Choisis d'abord un prop dans la liste.")
                : state.Project is null ? L("Il faut un projet pour poser des objets : NodeRunner propose d'en créer un ou d'en ouvrir un, puis la pose commence.")
                : L("Le prop suit la souris dans la vue 3D : un clic le pose, Échap termine (aussi : double-clic, ou glisser la vignette dans la vue 3D)."), enabled: canPlace))
            Place(_selected!, null);
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.Box}  Visionneuse##library_view"), L("Ouvre le prop dans la visionneuse (pièces, textures, capture)."), enabled: _selected is not null))
            openInViewer(_selected!.ArchetypeHash);

        // Pack actions and picture size, on the right (on a second line when the panel is narrow).
        float last = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        float actions = 4 * 30f + 130f;
        if (last + 8f + actions <= right)
            ImGui.SameLine(right - actions);
        ImGui.SetNextItemWidth(110f);
        ImGui.SliderFloat("##library_size", ref _tile, MinTile, MaxTile, "");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L("Taille des vignettes"));
        ImGui.SameLine(0, 6f);
        if (Widgets.IconButton(Icons.ArrowDownToLine, "library_add", L("Ajouter un pack (dossier d'une ressource FiveM ou dossier stream)...")))
            state.LibraryRequest = LibraryAction.AddFolder;
        ImGui.SameLine(0, 2f);
        if (Widgets.IconButton(Icons.Package, "library_zip", L("Ajouter un pack livré en .zip...")))
            state.LibraryRequest = LibraryAction.AddZip;
        ImGui.SameLine(0, 2f);
        if (Widgets.IconButton(Icons.FolderOpen, "library_open", L("Ouvrir le dossier de la bibliothèque")))
            ViewerPanel.OpenLibraryFolder(state);
        ImGui.SameLine(0, 2f);
        if (Widgets.IconButton(Icons.RefreshCw, "library_reload", L("Relire la bibliothèque (recharge la carte)")))
            state.LibraryRequest = LibraryAction.Reload;
    }

    // Shows the assemblies; focusName = to save the selection (right-click > Save as an assembly).
    public void ShowAssemblies(bool focusName)
    {
        _pack = AssembliesFilter;
        _assemblies = null;
        _assemblyError = null;
        _focusAssemblyName = focusName;
    }

    private void DrawAssemblies()
    {
        _assemblies ??= ObjectAssemblies.ReadAll(state.AssemblyFolder);
        int selected = state.SelectedEntities.Count;

        Widgets.Hint(L("Un assemblage garde plusieurs objets ensemble (une table et ses chaises...) pour les reposer d'un coup, dans n'importe quel projet."), wrap: true);
        if (_focusAssemblyName)
        {
            ImGui.SetKeyboardFocusHere();
            _focusAssemblyName = false;
        }
        ImGui.SetNextItemWidth(Math.Min(260f, ImGui.GetContentRegionAvail().X * 0.5f));
        bool enter = ImGui.InputTextWithHint("##assembly_name", L("Nom (ex. terrasse de café)"), ref _assemblyName, 80, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (Widgets.Button(L($"{Icons.Save}  Enregistrer la sélection ({selected})##assembly_save"),
                selected == 0 ? L("Sélectionne d'abord les objets dans la vue 3D (Ctrl ou Maj + clic, ou rectangle).")
                : L("Garde les objets sélectionnés et leur disposition. Un nom déjà pris est remplacé."), enabled: selected > 0) || enter && selected > 0)
        {
            _assemblyError = state.SaveAssembly(_assemblyName);
            if (_assemblyError is null)
            {
                _assemblyName = "";
                _assemblies = null;
            }
        }
        if (_assemblyError is { } error)
            Widgets.Hint(error, wrap: true);
        ImGui.Separator();

        var assemblies = _assemblies ?? [];
        if (assemblies.Count == 0)
        {
            Widgets.Hint(L("Aucun assemblage pour l'instant."));
            return;
        }
        bool canPlace = state.Project is not null;
        if (!ImGui.BeginTable("##assemblies", 3, ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV, Vector2.Zero))
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn(L("Assemblage"), ImGuiTableColumnFlags.WidthStretch, 0.4f);
        ImGui.TableSetupColumn(L("Objets"), ImGuiTableColumnFlags.WidthStretch, 0.6f);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 150f);
        ImGui.TableHeadersRow();
        foreach (var assembly in assemblies)
        {
            ImGui.PushID(assembly.FilePath ?? assembly.Name);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable(assembly.Name, false, ImGuiSelectableFlags.AllowDoubleClick) && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && canPlace)
                state.PlaceAssembly(assembly);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            string models = string.Join(", ", assembly.ModelNames.Where(n => n.Length > 0).GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));
            ImGui.TextUnformatted($"{assembly.Objects.Count} : {models}");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(models);
            ImGui.TableNextColumn();
            if (Widgets.Button(L($"{Icons.MapPinned}  Poser"), canPlace
                    ? L("Pose l'assemblage au sol, au centre de la vue 3D, dans le YMAP du projet ; il reste sélectionné pour le déplacer ou le tourner.")
                    : L("Il faut un projet ouvert pour poser des objets."), enabled: canPlace))
                state.PlaceAssembly(assembly);
            ImGui.SameLine();
            if (Widgets.IconButton(Icons.Trash, "assembly_delete", L("Supprimer l'assemblage (les objets déjà posés restent)")))
                _assemblyToDelete = assembly;
            ImGui.PopID();
        }
        ImGui.EndTable();
        DrawDeleteAssembly();
    }

    private void DrawDeleteAssembly()
    {
        const string id = "##assembly_delete_confirm";
        if (_assemblyToDelete is not null && !ImGui.IsPopupOpen(id))
            ImGui.OpenPopup(id);
        if (!ImGui.BeginPopupModal(id, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            return;
        var assembly = _assemblyToDelete;
        ImGui.TextUnformatted(L($"Supprimer l'assemblage « {assembly?.Name} » ?"));
        Widgets.Hint(L("Les objets déjà posés sur la carte restent."));
        if (Widgets.PrimaryButton(L("Supprimer")))
        {
            try
            {
                if (assembly?.FilePath is { } file)
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _assemblyError = ex.Message;
            }
            _assemblies = null;
            _assemblyToDelete = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (Widgets.Button(L("Annuler")) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _assemblyToDelete = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawEmpty()
    {
        ImGui.Dummy(new Vector2(0, 8));
        if (state.World.Maps is null || _building is not null)
        {
            Widgets.Hint(L("En attente du chargement de la carte..."));
            return;
        }
        Widgets.Hint(L("Bibliothèque vide. Ajoute un pack de props addons (dossier d'une ressource FiveM ou .zip avec ses .ytyp, .ydr et .ytd) : ses props seront disponibles dans tous les projets."), wrap: true);
        Widgets.Hint(L("Astuce : on peut aussi glisser le dossier ou le .zip du pack sur la fenêtre de NodeRunner."), wrap: true);
        ImGui.Dummy(new Vector2(0, 4));
        if (Widgets.PrimaryButton(L($"{Icons.ArrowDownToLine}  Ajouter un pack...##library_empty")))
            state.LibraryRequest = LibraryAction.AddFolder;
        ImGui.SameLine();
        if (Widgets.Button(L(".zip...##library_empty_zip")))
            state.LibraryRequest = LibraryAction.AddZip;
    }

    // Everything that can be placed: the packs, the game's short choice, then the game's other object types.
    private IEnumerable<ViewerItem> AllItems => _all.Concat(SelectionItems).Concat(_catalog).DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase);

    private static bool Matches(ViewerItem item, string search) =>
        item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
        || item.Label?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
        || item.Pack?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    private void UpdateRows()
    {
        int favorites = state.Settings.LibraryFavorites.Count;
        if (_rowsBuiltFor.All == _all && _rowsBuiltFor.Catalog == _catalog && _rowsBuiltFor.Search == _search
            && _rowsBuiltFor.Pack == _pack && _rowsBuiltFor.Favorites == favorites)
            return;
        _rowsBuiltFor = (_search, _pack, favorites, _all, _catalog);
        string search = _search.Trim();
        // Favourites first.
        List<ViewerItem> Filter(IEnumerable<ViewerItem> rows) =>
            (search.Length > 0 ? rows.Where(i => Matches(i, search)) : rows).OrderBy(i => IsFavorite(i) ? 0 : 1).ToList();

        _sections = [];
        if (_pack is null)
        {
            // Two groups: the user's packs, then the game (its short choice, and by name every other object type).
            var packs = Filter(_all);
            var game = Filter(SelectionItems.DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase));
            if (search.Length > 0)
            {
                var shown = game.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                game.AddRange(_catalog.Where(i => !shown.Contains(i.Name) && Matches(i, search)).Take(MaxCatalogMatches));
            }
            if (packs.Count > 0)
                _sections.Add((L($"Mes packs ({packs.Count})"), packs));
            if (game.Count > 0)
                _sections.Add((L($"GTA V ({game.Count})"), game));
            return;
        }
        IEnumerable<ViewerItem> rows = _pack switch
        {
            PacksFilter => _all,
            FavoritesFilter => AllItems.Where(IsFavorite),
            _ when SelectedCategory is { } category => _selection[category],
            _ => _all.Where(i => string.Equals(i.Pack, _pack, StringComparison.OrdinalIgnoreCase)),
        };
        var list = Filter(rows);
        if (list.Count > 0)
            _sections.Add((null, list));
    }

    private void DrawGrid()
    {
        UpdateRows();
        if (_sections.Count == 0)
        {
            if (_pack == FavoritesFilter)
                Widgets.Hint(L("Aucun favori : survole une vignette et clique sur l'étoile."));
            else if (_catalogBuilding is not null)
                Widgets.Hint(L("Recherche dans les modèles du jeu..."));
            else
                Widgets.Hint(_pack is null ? L("Aucun résultat, ni dans le jeu ni dans tes packs.") : L("Aucun résultat"));
            return;
        }
        if (!ImGui.BeginChild("##library_grid", Vector2.Zero, ImGuiChildFlags.None))
        {
            ImGui.EndChild();
            return;
        }
        float spacing = 6f;
        float tileHeight = _tile + ImGui.GetTextLineHeight() + 6f;
        int columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (_tile + spacing)));
        var drawList = ImGui.GetWindowDrawList();
        int first = 0;
        foreach (var (title, rows) in _sections)
        {
            if (title is not null)
                ImGui.SeparatorText(title);
            int rowCount = (rows.Count + columns - 1) / columns;
            var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
            clipper.Begin(rowCount, tileHeight + spacing);
            while (clipper.Step())
            {
                for (int row = clipper.DisplayStart; row < clipper.DisplayEnd; row++)
                {
                    for (int column = 0; column < columns; column++)
                    {
                        int index = row * columns + column;
                        if (index >= rows.Count)
                            break;
                        if (column > 0)
                            ImGui.SameLine(0, spacing);
                        DrawTile(drawList, rows[index], first + index, tileHeight);
                    }
                    ImGui.Dummy(new Vector2(0, spacing - ImGui.GetStyle().ItemSpacing.Y));
                }
            }
            clipper.End();
            clipper.Destroy();
            first += rows.Count;
        }
        if (_pack is null && _all.Count == 0 && _search.Trim().Length == 0)
        {
            ImGui.Dummy(new Vector2(0, 4));
            Widgets.Hint(L("Tes propres props (packs addons) s'ajoutent avec le bouton « Ajouter un pack » en haut à droite."), wrap: true);
        }
        ImGui.EndChild();
    }

    private void DrawTile(ImDrawListPtr drawList, ViewerItem item, int index, float tileHeight)
    {
        ImGui.PushID(index);
        var min = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##tile", new Vector2(_tile, tileHeight));
        bool hovered = ImGui.IsItemHovered();
        var max = min + new Vector2(_tile, tileHeight);
        bool selected = _selected?.Name == item.Name;
        bool favorite = IsFavorite(item);

        // Star in the top-right corner: favourite (always shown) or to add (on hover).
        float starSize = ImGui.GetTextLineHeight() + 4f;
        var starMin = new Vector2(max.X - starSize - 2f, min.Y + 2f);
        bool overStar = hovered && ImGui.IsMouseHoveringRect(starMin, starMin + new Vector2(starSize));

        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            if (overStar)
                ToggleFavorite(item);
            else
                _selected = item;
        }
        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !overStar)
            Place(item, null);

        if (ImGui.BeginDragDropSource(ImGuiDragDropFlags.SourceNoDisableHover))
        {
            ImGui.SetDragDropPayload("NR_LIBRARY_PROP", IntPtr.Zero, 0);
            _dragging = item;
            _selected = item;
            ImGui.TextUnformatted(item.Label ?? item.Name);
            ImGui.TextDisabled(state.Project is null ? L("Relâche dans la vue 3D : NodeRunner te proposera de créer un projet.") : L("Relâche dans la vue 3D pour le poser à cet endroit."));
            ImGui.EndDragDropSource();
        }

        if (ImGui.BeginPopupContextItem("##tile_menu"))
        {
            _selected = item;
            if (ImGui.MenuItem(L($"{Icons.MapPinned}  Placer avec la souris")))
                Place(item, null);
            if (ImGui.MenuItem(L($"{Icons.Box}  Voir dans la visionneuse")))
                openInViewer(item.ArchetypeHash);
            if (ImGui.MenuItem(L($"{Icons.Copy}  Copier le nom")))
                ImGui.SetClipboardText(item.Name);
            if (ImGui.MenuItem(favorite ? L($"{Icons.Star}  Retirer des favoris") : L($"{Icons.Star}  Ajouter aux favoris")))
                ToggleFavorite(item);
            if (item.Pack is not null && ImGui.MenuItem(L($"{Icons.FolderOpen}  Ouvrir le dossier du pack")))
                OpenPackFolder(item);
            ImGui.EndPopup();
        }

        if (hovered && !overStar && ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
        {
            if (item.Pack is null)
                ImGui.SetTooltip(L($"{item.Label ?? item.Name}\n{item.Name} (prop du jeu)\nDouble-clic : placer · glisser dans la vue 3D : placer à cet endroit · clic droit : plus"));
            else
            {
                string pack = item.Pack.Length == 0 ? L("(racine de la bibliothèque)") : item.Pack;
                ImGui.SetTooltip(L($"{item.Name}\nPack : {pack}\nDouble-clic : placer · glisser dans la vue 3D : placer à cet endroit · clic droit : plus"));
            }
        }

        // Background, picture, name.
        uint background = ImGui.GetColorU32(selected ? UiTheme.Accent with { W = 0.35f } : hovered ? UiTheme.FieldHovered : UiTheme.Field);
        drawList.AddRectFilled(min, max, background, 4f);
        if (selected)
            drawList.AddRect(min, max, ImGui.GetColorU32(UiTheme.Accent), 4f, ImDrawFlags.None, 1.5f);
        var pictureMin = min + new Vector2(4f, 4f);
        var pictureMax = new Vector2(max.X - 4f, min.Y + _tile - 4f);
        var picture = state.Thumbnails.Get(item, state.World);
        if (picture != IntPtr.Zero)
            drawList.AddImage(picture, pictureMin, pictureMax);
        else
        {
            var size = ImGui.CalcTextSize(Icons.Box);
            drawList.AddText((pictureMin + pictureMax - size) * 0.5f, ImGui.GetColorU32(UiTheme.TextMuted), Icons.Box);
        }
        string name = Widgets.Fit(item.Label ?? item.Name, _tile - 8f);
        var nameSize = ImGui.CalcTextSize(name);
        drawList.AddText(new Vector2(min.X + (_tile - nameSize.X) * 0.5f, min.Y + _tile), ImGui.GetColorU32(selected ? UiTheme.Text : UiTheme.TextMuted), name);
        if (favorite || hovered)
        {
            var color = favorite ? new Vector4(1f, 0.78f, 0.25f, 1f) : overStar ? UiTheme.Text : UiTheme.TextMuted;
            drawList.AddText(starMin + new Vector2(2f, 2f), ImGui.GetColorU32(color), Icons.Star);
        }
        ImGui.PopID();
    }

    private void Place(ViewerItem item, Vector2? at)
    {
        _selected = item;
        // Without a project, StartPlacement asks for one and placing starts once it is open.
        if (at is null || state.Project is null)
        {
            state.StartPlacement(item.ArchetypeHash);
            return;
        }
        state.PlacePoint = at;
        state.PlaceRequest = item.ArchetypeHash;
    }

    // A picture dragged out of the panel and let go over the 3D view: the prop goes where the mouse points.
    private void DropInScene()
    {
        if (_dragging is not { } item)
            return;
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            return;
        _dragging = null;
        var (position, size) = DockLayout.SceneArea;
        var mouse = ImGui.GetMousePos();
        if (size.X < 1 || size.Y < 1 || mouse.X < position.X || mouse.Y < position.Y || mouse.X > position.X + size.X || mouse.Y > position.Y + size.Y)
            return;
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow))
            return;
        Place(item, (mouse - position) / size);
    }

    private void OpenPackFolder(ViewerItem item)
    {
        string? disk = state.World.ProjectFiles?.LibraryFileOf(item.Location.Path)?.Disk;
        string folder = disk is null ? state.LibraryFolder : Path.GetDirectoryName(disk)!;
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            state.Notify(ex.Message, warning: true);
        }
    }
}
