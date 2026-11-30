using System.Text.RegularExpressions;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;

namespace NodeRunner.App.World;

internal enum ViewerKind { Vehicle, Object, Ped }

// A model the viewer can open: its name (spawn name for a vehicle, archetype for an object) and where it is.
internal sealed record ViewerItem(string Name, ViewerKind Kind, ModelLocation Location)
{
    // Pack of the prop library the object type comes from, null for the game's.
    public string? Pack { get; init; }

    // Name shown instead of the model name (props of the library's selection).
    public string? Label { get; init; }

    // A ped: the files of its parts and how it is dressed.
    public PedFiles? Ped { get; init; }

    // Icon of the row in the list, instead of the kind's.
    public string? Icon { get; init; }

    // A .ydr read with its own skeleton, its parts following its bones when animated (cutscene props).
    public bool OwnBones { get; init; }

    public uint ArchetypeHash => Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                                 && uint.TryParse(Name.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out uint hash)
        ? hash : Joaat.Hash(Name);
}

// Files of a ped: its parts (a drawable dictionary, or one file per part), the .yft holding its skeleton, the
// textures of the parts stored one per file, and a number choosing its clothes (null: the first ones).
internal sealed record PedFiles(string? Dictionary, string? Skeleton, IReadOnlyList<string> Parts, IReadOnlyList<string> Textures, int? Variant)
{
    // Clothes chosen by component number (a cutscene's), over the others: drawable and colour.
    public IReadOnlyDictionary<int, (int Drawable, int Texture)>? Outfit { get; init; }
}

// Everything the model viewer lists: the vehicles of the game (DLC included), the object types of the map and those of
// the prop library.
internal sealed partial class ViewerCatalog
{
    public required IReadOnlyList<ViewerItem> Vehicles { get; init; }
    public required IReadOnlyList<ViewerItem> Objects { get; init; }
    public IReadOnlyList<ViewerItem> Library { get; init; } = [];

    // Vehicle archives: levels\gta5\vehicles.rpf, and in DLC packs levels\gta5\vehicles\<pack>vehicles.rpf
    // (tuning parts are in "vehiclemods", not listed). GTA IV: models\cdimages\vehicles.img.
    [GeneratedRegex(@"[\\/]vehicles(\.rpf|\.img)?[\\/]|[\\/][^\\/]*vehicles\.rpf[\\/]", RegexOptions.IgnoreCase)]
    private static partial Regex VehicleArchive();

    public static bool IsVehicleFile(string path) => VehicleArchive().IsMatch(path);

    // A ped or animal by name; outfit picks its clothes (null: the first ones).
    public static ViewerItem Ped(ModelCatalog models, string name, int? outfit) => Ped(models, Joaat.Hash(name), name, outfit);

    public static ViewerItem Ped(ModelCatalog models, uint hash, string name, int? outfit)
    {
        string? dictionary = models.DictionaryPath(hash);
        var (parts, textures) = models.PedParts(hash);
        // Peds stored one part per file are the story characters and some animals: their usual clothes.
        var files = new PedFiles(dictionary, models.FragmentPath(hash), parts, textures, dictionary is null ? null : outfit);
        return new ViewerItem(name, ViewerKind.Ped, new ModelLocation(dictionary ?? parts.FirstOrDefault() ?? "", hash, hash)) { Ped = files };
    }

    // Whether a ped's clothes can be changed (its parts in one dictionary, not one file each).
    public static bool HasOutfits(ModelCatalog models, string name) => models.DictionaryPath(Joaat.Hash(name)) is not null;

    public static ViewerCatalog Build(WorldLoader world)
    {
        var vehicles = new List<ViewerItem>();
        var objects = new List<ViewerItem>();
        var props = new List<ViewerItem>();
        if (world.Models is not { } models)
            return new ViewerCatalog { Vehicles = vehicles, Objects = objects };

        foreach (var path in models.FragmentFiles)
        {
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            // "_hi" = very detailed version of the same vehicle, used only up close.
            if (!VehicleArchive().IsMatch(path) || name.EndsWith("_hi", StringComparison.Ordinal))
                continue;
            uint hash = Joaat.Hash(name);
            vehicles.Add(new ViewerItem(name, ViewerKind.Vehicle, new ModelLocation(path, hash, hash)));
        }

        if (world.Maps is { } library && world.Names is { } names)
        {
            foreach (uint hash in library.GetArchetypeHashes())
            {
                if (library.GetArchetype(hash) is not { IsShadowOrReflectionProxy: false } archetype
                    || models.Locate(archetype) is not { } location)
                    continue;
                objects.Add(new ViewerItem(names.Describe(hash), ViewerKind.Object, location));
            }
        }

        props = LibraryItems(world);
        vehicles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        objects.Sort(ByName);
        return new ViewerCatalog { Vehicles = vehicles, Objects = objects, Library = props };
    }

    // Readable names first, the names only known by their hash ("0x...") at the end.
    private static int ByName(ViewerItem a, ViewerItem b)
    {
        int byKind = a.Name.StartsWith("0x", StringComparison.Ordinal).CompareTo(b.Name.StartsWith("0x", StringComparison.Ordinal));
        return byKind != 0 ? byKind : string.CompareOrdinal(a.Name, b.Name);
    }

    // GTA IV: the vehicles of the game or episode (".wft" of "vehicles.img"), and the object types of its map.
    public static ViewerCatalog BuildGta4(Data.Native.Gta4.Gta4Scene scene)
    {
        var vehicles = new List<ViewerItem>();
        foreach (var path in scene.Models.FragmentFiles)
        {
            if (!path.Contains(@"\vehicles.img\", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            uint hash = Joaat.Hash(name);
            vehicles.Add(new ViewerItem(name, ViewerKind.Vehicle, new ModelLocation(path, hash, hash)));
        }
        var objects = new List<ViewerItem>();
        foreach (uint hash in scene.Library.GetArchetypeHashes())
        {
            if (scene.Library.GetArchetype(hash) is not { } archetype || scene.Models.Locate(archetype) is not { } location)
                continue;
            // The search is in lower case; some ".ide" names are not.
            string name = scene.Names.Describe(hash);
            objects.Add(new ViewerItem(name.StartsWith("0x", StringComparison.Ordinal) ? name : name.ToLowerInvariant(), ViewerKind.Object, location));
        }
        vehicles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        objects.Sort(ByName);
        return new ViewerCatalog { Vehicles = vehicles, Objects = objects };
    }

    // GTA III / Vice City / San Andreas: the vehicles of the "cars" sections and every object type with a model.
    public static ViewerCatalog BuildClassic(Data.Native.Classic.ClassicScene scene)
    {
        var vehicles = new List<ViewerItem>();
        foreach (var vehicle in scene.Definitions.Vehicles)
        {
            uint hash = Joaat.Hash(vehicle.Name);
            if (scene.Models.DrawablePath(hash) is { } path)
                vehicles.Add(new ViewerItem(vehicle.Name.ToLowerInvariant(), ViewerKind.Vehicle, new ModelLocation(path, hash, Joaat.Hash(vehicle.TextureDictionary))));
        }
        var objects = new List<ViewerItem>();
        foreach (uint hash in scene.Library.GetArchetypeHashes())
        {
            if (scene.Library.GetArchetype(hash) is not { } archetype || scene.Models.Locate(archetype) is not { } location)
                continue;
            string name = scene.Names.Describe(hash);
            objects.Add(new ViewerItem(name.StartsWith("0x", StringComparison.Ordinal) ? name : name.ToLowerInvariant(), ViewerKind.Object, location));
        }
        vehicles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        objects.Sort(ByName);
        return new ViewerCatalog { Vehicles = vehicles, Objects = objects };
    }

    // Red Dead Redemption: the vehicles the game describes (tune\vehicle\<name>.vehmodel, model "<name>.wft"), its horses,
    // and every model placed on the map (the pieces of ground left out).
    public static ViewerCatalog BuildRdr(Data.Native.Rdr.RdrScene scene, Data.Native.Rdr.RdrFileSystem files)
    {
        var fragments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var vehicleNames = new List<string>();
        foreach (string path in files.AllFiles)
        {
            string extension = Path.GetExtension(path);
            if (extension.Equals(".wft", StringComparison.OrdinalIgnoreCase))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (!fragments.TryGetValue(name, out var known) || path.Length < known.Length)
                    fragments[name] = path;
            }
            else if (extension.Equals(".vehmodel", StringComparison.OrdinalIgnoreCase))
            {
                vehicleNames.Add(Path.GetFileNameWithoutExtension(path).ToLowerInvariant());
            }
        }
        var vehicles = new List<ViewerItem>();
        foreach (string name in vehicleNames.Distinct())
        {
            if (fragments.TryGetValue(name, out var path))
                vehicles.Add(new ViewerItem(name, ViewerKind.Vehicle, Detailed(path, name)));
        }
        foreach (var (file, path) in fragments)
        {
            string name = file.ToLowerInvariant();
            if (Data.Native.Rdr.RdrModelReader.IsHorse(name))
                vehicles.Add(new ViewerItem(name, ViewerKind.Vehicle, Detailed(path, name)) { Icon = Ui.Icons.PawPrint });
        }

        // Trains (like characters) keep their detailed model beside the fragment.
        ModelLocation Detailed(string path, string name) =>
            new(Data.Native.Rdr.RdrModelReader.DetailedFragmentPath(files, path) ?? path, Joaat.Hash(name), 0);
        vehicles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        var objects = new List<ViewerItem>();
        foreach (uint hash in scene.Library.GetArchetypeHashes())
        {
            if (scene.Library.GetArchetype(hash) is not { } archetype || scene.Models.Locate(archetype) is not { } location
                || location.Path.Contains(@"	errainlodres.rpf\", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = scene.Names.Describe(hash);
            objects.Add(new ViewerItem(name.StartsWith("0x", StringComparison.Ordinal) ? name : name.ToLowerInvariant(), ViewerKind.Object, location));
        }
        objects.Sort(ByName);
        return new ViewerCatalog { Vehicles = vehicles, Objects = objects };
    }
    // Manhunt 2: the characters of the global files in the first list (in place of vehicles), and every other model the
    // level can use (its own, then the global ones: weapons, pickups).
    public static ViewerCatalog BuildMh2(Data.Native.Manhunt2.Mh2Level level)
    {
        var characters = new List<ViewerItem>();
        var objects = new List<ViewerItem>();
        foreach (var model in level.AllModels)
        {
            var location = new ModelLocation(model.Path, model.Hash, model.Textures);
            string name = model.Name.ToLowerInvariant();
            if (IsMh2Character(model.Path))
                characters.Add(new ViewerItem(name, ViewerKind.Object, location) { Icon = Ui.Icons.PersonStanding });
            else
                objects.Add(new ViewerItem(name, ViewerKind.Object, location));
        }
        characters.Sort(ByName);
        objects.Sort(ByName);
        return new ViewerCatalog { Vehicles = characters, Objects = objects };
    }

    // global\<character>_pc.mdl, one file per character and outfit; gmodelspc.mdl holds the shared objects.
    private static bool IsMh2Character(string path) =>
        path.StartsWith("global", StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileName(path).Equals("gmodelspc.mdl", StringComparison.OrdinalIgnoreCase);

    // The object types of the prop library, by pack then name.
    // Object types of the game (DLC and projects included, packs of the library and LOD models left out), found by
    // name from the library's search.
    public static List<ViewerItem> GameObjects(WorldLoader world)
    {
        var objects = new List<ViewerItem>();
        if (world.Maps is not { } library || world.Names is not { } names || world.Models is not { } models)
            return objects;
        foreach (uint hash in library.GetArchetypeHashes())
        {
            if (library.GetArchetypeFile(hash) is { } file && Data.FileSystem.GameContent.IsLibraryFile(file))
                continue;
            string name = names.Describe(hash);
            if (name.StartsWith("0x", StringComparison.Ordinal) || name.Contains("slod", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("_lod", StringComparison.OrdinalIgnoreCase)
                || library.GetArchetype(hash) is not { IsShadowOrReflectionProxy: false } archetype
                || models.Locate(archetype) is not { } location)
                continue;
            objects.Add(new ViewerItem(name, ViewerKind.Object, location));
        }
        objects.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return objects;
    }

    public static List<ViewerItem> LibraryItems(WorldLoader world)
    {
        var props = new List<ViewerItem>();
        if (world.Maps is not { } library || world.Names is not { } names || world.Models is not { } models
            || world.ProjectFiles is not { LibraryFileCount: > 0 } overlay)
            return props;
        foreach (uint hash in library.GetArchetypeHashes())
        {
            if (library.GetArchetypeFile(hash) is not { } file || !Data.FileSystem.GameContent.IsLibraryFile(file)
                || library.GetArchetype(hash) is not { IsShadowOrReflectionProxy: false } archetype
                || models.Locate(archetype) is not { } location)
                continue;
            props.Add(new ViewerItem(names.Describe(hash), ViewerKind.Object, location) { Pack = overlay.LibraryFileOf(file)?.Pack ?? "" });
        }
        props.Sort((a, b) =>
        {
            int byPack = string.Compare(a.Pack, b.Pack, StringComparison.OrdinalIgnoreCase);
            return byPack != 0 ? byPack : string.CompareOrdinal(a.Name, b.Name);
        });
        return props;
    }
}
