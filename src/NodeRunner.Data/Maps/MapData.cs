using System.Numerics;

namespace NodeRunner.Data.Maps;

// The content of one map data file (.ymap): a list of placed objects ("entities") and the area they cover.
public sealed class MapData
{
    public required uint NameHash { get; init; }

    // Settable for a light file made by the user (its lodlights file is the child of its distlodlights file).
    public uint ParentHash { get; set; }

    public uint Flags { get; init; }
    public uint ContentFlags { get; init; }

    // Loaded only when a script asks for it (flag 1): prologue, Cayo Perico, mission states, time-of-day variants,
    // special reflection models...
    public bool IsScripted => (Flags & 1) != 0;

    // Holds grass (content flag 1024): its tufts are read on demand (GrassBatch), not with the map.
    public bool HasGrass => (ContentFlags & GrassContentFlag) != 0;
    public const uint GrassContentFlag = 1024;

    public Vector3 StreamingExtentsMin { get; init; }
    public Vector3 StreamingExtentsMax { get; init; }

    public Vector3 EntitiesExtentsMin { get; init; }
    public Vector3 EntitiesExtentsMax { get; init; }

    public required IReadOnlyList<MapEntity> Entities { get => _entities; init => _entities = value.ToList(); }
    private List<MapEntity> _entities = [];

    // A new list, not changed in place: background threads may be going through the old one.
    internal void AddEntity(MapEntity entity) => _entities = [.. _entities, entity];

    // Parking spots where the game may park a car.
    public IReadOnlyList<CarGenerator> CarGenerators { get => _carGenerators; init => _carGenerators = value.ToList(); }
    private List<CarGenerator> _carGenerators = [];

    // Raised by any change of a parking spot, in any map (the 3D layer is built again).
    public static int CarGeneratorRevision => _carGeneratorRevision;
    private static int _carGeneratorRevision;

    // A new list, not changed in place (see AddEntity).
    public void SetCarGenerator(int index, CarGenerator spot)
    {
        var list = _carGenerators.ToList();
        list[index] = spot;
        _carGenerators = list;
        Interlocked.Increment(ref _carGeneratorRevision);
    }

    // Adds a spot at the end of the list and returns its number.
    public int AddCarGenerator(CarGenerator spot)
    {
        _carGenerators = [.. _carGenerators, spot];
        Interlocked.Increment(ref _carGeneratorRevision);
        return _carGenerators.Count - 1;
    }

    public IEnumerable<CarGenerator> KeptCarGenerators => CarGenerators.Where(s => !s.IsDeleted);

    // Lights seen from far away (a distlodlights file), and their details (a lodlights file, child of that one).
    public IReadOnlyList<DistantLodLight> DistantLights { get => _distantLights; init => _distantLights = value as DistantLodLight[] ?? value.ToArray(); }
    private DistantLodLight[] _distantLights = [];
    public IReadOnlyList<LodLight> LodLights { get => _lodLights; init => _lodLights = value as LodLight[] ?? value.ToArray(); }
    private LodLight[] _lodLights = [];

    // Raised by any change of a light, in any map (the 3D layer is built again).
    public static int LodLightRevision => _lodLightRevision;
    private static int _lodLightRevision;

    // New arrays, not changed in place (see AddEntity).
    public void SetDistantLight(int index, DistantLodLight light)
    {
        var lights = (DistantLodLight[])_distantLights.Clone();
        lights[index] = light;
        _distantLights = lights;
        Interlocked.Increment(ref _lodLightRevision);
    }

    public void SetLodLight(int index, LodLight details)
    {
        var lights = (LodLight[])_lodLights.Clone();
        lights[index] = details;
        _lodLights = lights;
        Interlocked.Increment(ref _lodLightRevision);
    }

    // Adds a light (or its details) at the end and returns its number. A distant light and its details have the same
    // number in their two files.
    public int AddDistantLight(DistantLodLight light)
    {
        _distantLights = [.. _distantLights, light];
        Interlocked.Increment(ref _lodLightRevision);
        return _distantLights.Length - 1;
    }

    public int AddLodLight(LodLight details)
    {
        _lodLights = [.. _lodLights, details];
        Interlocked.Increment(ref _lodLightRevision);
        return _lodLights.Length - 1;
    }

    // Lights left out of the file when saved (kept in the lists: the numbers of the others do not change).
    public bool IsLightDeleted(int index) => (uint)index < (uint)_deletedLights.Length && _deletedLights[index];

    public void SetLightDeleted(int index, bool deleted)
    {
        var flags = new bool[Math.Max(_deletedLights.Length, index + 1)];
        _deletedLights.CopyTo(flags, 0);
        flags[index] = deleted;
        _deletedLights = flags;
        Interlocked.Increment(ref _lodLightRevision);
    }

    private bool[] _deletedLights = [];

    public bool HasDeletedLights => Array.IndexOf(_deletedLights, true) >= 0;

    public IReadOnlyList<DistantLodLight> KeptDistantLights => HasDeletedLights ? _distantLights.Where((_, i) => !IsLightDeleted(i)).ToArray() : _distantLights;

    public IReadOnlyList<LodLight> KeptLodLights => HasDeletedLights ? _lodLights.Where((_, i) => !IsLightDeleted(i)).ToArray() : _lodLights;

    // The street lights left (the first ones of the list).
    public int KeptStreetLights
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Math.Min(DistantStreetLights, _distantLights.Length); i++)
                if (!IsLightDeleted(i))
                    count++;
            return count;
        }
    }

    // Of a distlodlights file: how many of its first lights are street lights, and its size category (0 small,
    // 1 medium, 2 large, as in the file names).
    public int DistantStreetLights { get; init; }
    public int DistantCategory { get; init; }

    // Zones where the game changes the look of the picture.
    public IReadOnlyList<TimecycleModifier> TimecycleModifiers { get => _timecycleModifiers; init => _timecycleModifiers = value.ToList(); }
    private List<TimecycleModifier> _timecycleModifiers = [];

    // Raised by any change of a timecycle zone, in any map (the 3D layer is built again).
    public static int TimecycleRevision => _timecycleRevision;
    private static int _timecycleRevision;

    // A new list, not changed in place (see AddEntity).
    public void SetTimecycleModifier(int index, TimecycleModifier zone)
    {
        var list = _timecycleModifiers.ToList();
        list[index] = zone;
        _timecycleModifiers = list;
        Interlocked.Increment(ref _timecycleRevision);
    }

    // Adds a zone at the end of the list and returns its number.
    public int AddTimecycleModifier(TimecycleModifier zone)
    {
        _timecycleModifiers = [.. _timecycleModifiers, zone];
        Interlocked.Increment(ref _timecycleRevision);
        return _timecycleModifiers.Count - 1;
    }

    // Path of the file in the game archives, once loaded by MapLibrary; for a IsCustom map, its file name only.
    public string? FilePath { get; internal set; }

    // A map that is not a game file: made by the user (the project's map of added objects, see CreateCustomMap) or
    // taken from the save folder without a game file of that name.
    public bool IsCustom { get; internal set; }

    // Loaded from the user's save folder (a version saved by NodeRunner) instead of the game's file, or saved since.
    public bool IsSaved { get; set; }

    // For a map loaded from the user's save folder: the file's decompressed content, which saving starts from (its
    // entities' SourceIndex refer to it).
    public byte[]? SavedContent { get; internal set; }

    public IEnumerable<MapEntity> KeptEntities => Entities.Where(e => !e.IsDeleted);

    public int KeptIndexOf(MapEntity entity)
    {
        int index = 0;
        foreach (var e in Entities)
        {
            if (e == entity)
                return e.IsDeleted ? -1 : index;
            if (!e.IsDeleted)
                index++;
        }
        return -1;
    }
}

// An object placed on the map: which model (archetype), where, how it is turned and scaled.
public sealed class MapEntity
{
    public required uint ArchetypeHash { get => _archetypeHash; init => _archetypeHash = _fileArchetypeHash = value; }
    private uint _archetypeHash;

    // The type stored in the file the object was read from (ArchetypeHash differs once SetArchetype changed it).
    public uint FileArchetypeHash => _fileArchetypeHash;
    private uint _fileArchetypeHash;

    // Replaces the object's model by another type (an object of a map file, not of an interior).
    public void SetArchetype(uint archetypeHash)
    {
        if (Interior is not null || IsInterior)
            throw new InvalidOperationException("The type of an interior or of an object inside one cannot be changed.");
        _archetypeHash = archetypeHash;
        Revision++;
    }

    public required Vector3 Position { get => _position; init => _position = _filePosition = value; }
    private Vector3 _position;

    // The position stored in the file the object was read from.
    public Vector3 FilePosition => _filePosition;
    private Vector3 _filePosition;

    // Rotation exactly as stored in the file; for an object inside an interior, already combined with the interior's
    // rotation.
    public Quaternion StoredRotation { get => _storedRotation; init => _storedRotation = value; }
    private Quaternion _storedRotation = Quaternion.Identity;

    public Vector3 Scale { get => _scale; init => _scale = value; }
    private Vector3 _scale = Vector3.One;

    // Incremented each time the object is moved, turned or scaled, so that what was computed from its placement (draw
    // transform, rotation angles shown...) can be refreshed.
    public int Revision { get; private set; }

    // Every placed object can be moved. An object inside an interior is defined by the interior's archetype (.ytyp):
    // moving it moves it in every instance of the interior.
    public bool CanEdit => true;

    // Deleting an object of an interior deletes it from the interior's archetype, in every instance.
    public bool CanDelete => true;

    // For an object inside an interior: its definition in the interior's archetype (placed relative to the interior).
    public MapEntity? Definition => _definition;

    // For a definition: its copies placed in the interior instances.
    public IReadOnlyList<MapEntity> Copies => _copies ?? (IReadOnlyList<MapEntity>)[];

    // For a definition moved into or out of an entity set (MapLibrary.MoveToEntitySet): the definition it replaces,
    // whose file data it keeps.
    public MapEntity? MovedFrom { get; init; }

    // Moves, turns and scales the object (orientation is the world orientation, as Orientation).
    public void SetPlacement(Vector3 position, Quaternion orientation, Vector3 scale)
    {
        if (Interior is { } interior && _definition is { } definition)
        {
            var toLocal = Quaternion.Inverse(interior.Orientation);
            definition.SetPlacement(Vector3.Transform(position - interior.Position, toLocal),
                Quaternion.Normalize(toLocal * orientation), scale);
            return;
        }

        _position = position;
        _storedRotation = IsInterior ? orientation : Quaternion.Inverse(orientation);
        _scale = scale;
        Revision++;
        Index?.Relocate(this);
        foreach (var copy in _copies ?? [])
            copy.FollowInterior();
        foreach (var inside in InteriorEntities)
            inside.FollowInterior();
        foreach (var set in EntitySets)
        {
            foreach (var inside in set.Entities)
                inside.FollowInterior();
        }
    }

    public uint Flags { get; init; }
    public uint Guid { get => _guid; init => _guid = value; }
    private uint _guid;

    // Gives the object another identifier (two objects of the exported files with the same one).
    public void SetGuid(uint guid) => _guid = guid;

    public int SourceIndex { get; init; } = -1;

    public bool IsDeleted { get; internal set; }

    // Index of the lower-detail entity, -1 if none: in the parent ymap if LodInParentMap, otherwise in the same ymap.
    public int ParentIndex { get; init; } = -1;

    public bool LodInParentMap => (Flags & 8) != 0;

    // Link to the lower-detail parent dropped (broken, or ignored by the game): saved as none, an HD object as an
    // orphan. ParentIndex keeps the file's value.
    public bool IsLodLinkCut { get; private set; }

    public void SetLodLinkCut(bool cut) => IsLodLinkCut = cut;

    // Lower-detail parent chosen in the editor, in this map or in its parent map: written in place of the file's link
    // (which is cut meanwhile).
    public MapEntity? ChosenLodParent { get; private set; }

    // Objects that chose this one as their lower-detail parent.
    public IReadOnlyList<MapEntity> ChosenLodChildren => _chosenLodChildren ?? (IReadOnlyList<MapEntity>)[];
    private List<MapEntity>? _chosenLodChildren;

    public void ChooseLodParent(MapEntity? parent)
    {
        ChosenLodParent?._chosenLodChildren?.Remove(this);
        ChosenLodParent = parent;
        if (parent is not null)
            (parent._chosenLodChildren ??= []).Add(this);
    }

    // The lower-detail parent as it will be saved.
    public MapEntity? LodParent => ChosenLodParent ?? (IsLodLinkCut ? null : Parent);

    // Children as they will be saved: linked in the file (link kept) or chosen in the editor.
    public IEnumerable<MapEntity> LodChildren =>
        Children.Where(c => !c.IsDeleted && !c.IsLodLinkCut).Concat(ChosenLodChildren.Where(c => !c.IsDeleted));

    // Level and distances changed in the editor: written in place of the file's.
    public bool IsLodChanged { get; private set; }

    public void SetLod(LodLevel level, float lodDistance, float childLodDistance, bool changed = true)
    {
        _lodLevel = level;
        _lodDistance = lodDistance;
        _childLodDistance = childLodDistance;
        IsLodChanged = changed;
    }

    // Render flags: only drawn in shadows, in reflections, in water reflections, in mirrors.
    private const uint OnlyInShadowsOrReflections = 0x800000 | 0x2000000 | 0x8000000 | 0x20000000;

    // False for stand-ins the game only draws in shadows or reflections (e.g. closed boxes standing for a metro
    // tunnel in reflections): they must not be drawn in the normal view.
    public bool IsDrawnInMainView => (Flags & OnlyInShadowsOrReflections) == 0;

    public float LodDistance { get => _lodDistance; init => _lodDistance = value; }
    private float _lodDistance;

    public float ChildLodDistance { get => _childLodDistance; init => _childLodDistance = value; }
    private float _childLodDistance;

    public LodLevel LodLevel { get => _lodLevel; init => _lodLevel = value; }
    private LodLevel _lodLevel;
    public int ChildCount { get; init; }

    public bool IsInterior { get; init; }

    public IReadOnlyList<MapEntity> InteriorEntities { get; internal set; } = [];

    public IReadOnlyList<PlacedEntitySet> EntitySets { get; internal set; } = [];

    public PlacedEntitySet? EntitySet { get; internal set; }

    public MapEntity? Interior { get; private init; }

    private MapEntity? _definition;
    // For a definition: its copies placed in the interior instances.
    private List<MapEntity>? _copies;

    public MapData? Map { get; internal set; }

    // The library whose spatial grid holds this entity, and the cell it is in there.
    internal MapLibrary? Index { get; set; }
    internal (int X, int Y) IndexedCell { get; set; }

    public int InteriorRoom { get => _interiorRoom; init => _interiorRoom = value; }
    private int _interiorRoom = -1;

    public int InteriorPortal { get => _interiorPortal; init => _interiorPortal = value; }
    private int _interiorPortal = -1;

    // For a definition: its room and portal (renumbered when rooms or portals of the interior are added or removed),
    // and those of its copies.
    internal void SetInteriorPlace(int room, int portal)
    {
        _interiorRoom = room;
        _interiorPortal = portal;
        foreach (var copy in _copies ?? [])
        {
            copy._interiorRoom = room;
            copy._interiorPortal = portal;
        }
    }

    // For an object inside an interior: a simplified view of the surroundings, only seen through the windows from
    // inside.
    public bool IsWindowView { get; internal set; }

    // Copy of this object (placed relative to an interior, as in the interior's archetype) moved into the world by
    // the interior instance: its rotation and position apply on top of this one's.
    internal MapEntity PlaceInside(MapEntity instance)
    {
        var (position, storedRotation) = PlacedInside(instance);
        var copy = new MapEntity
        {
            ArchetypeHash = ArchetypeHash,
            Position = position,
            StoredRotation = storedRotation,
            Scale = Scale,
            Flags = Flags,
            Guid = Guid,
            LodDistance = LodDistance,
            ChildLodDistance = ChildLodDistance,
            LodLevel = LodLevel,
            Interior = instance,
            Map = instance.Map,
            InteriorRoom = InteriorRoom,
            InteriorPortal = InteriorPortal,
            IsWindowView = IsWindowView,
            _definition = this,
        };
        (_copies ??= []).Add(copy);
        return copy;
    }

    // For a definition of an interior's object: the same definition for another interior archetype
    // (MapLibrary.DuplicateInterior); movedFrom: the copy of the definition this one replaces.
    internal MapEntity CopyDefinition(MapEntity? movedFrom) => new()
    {
        ArchetypeHash = ArchetypeHash,
        Position = Position,
        StoredRotation = StoredRotation,
        Scale = Scale,
        Flags = Flags,
        Guid = Guid,
        SourceIndex = SourceIndex,
        ParentIndex = ParentIndex,
        LodDistance = LodDistance,
        ChildLodDistance = ChildLodDistance,
        LodLevel = LodLevel,
        ChildCount = ChildCount,
        InteriorRoom = InteriorRoom,
        InteriorPortal = InteriorPortal,
        IsWindowView = IsWindowView,
        IsDeleted = IsDeleted,
        MovedFrom = movedFrom,
    };

    private (Vector3 Position, Quaternion StoredRotation) PlacedInside(MapEntity instance) =>
        (instance.Position + Vector3.Transform(Position, instance.Orientation),
         Quaternion.Inverse(instance.Orientation * Orientation));

    private void FollowInterior()
    {
        if (Interior is null || _definition is null)
            return;
        (_position, _storedRotation) = _definition.PlacedInside(Interior);
        _scale = _definition.Scale;
        Revision++;
    }

    public MapEntity? Parent { get; internal set; }

    public IReadOnlyList<MapEntity> Children => _children ?? (IReadOnlyList<MapEntity>)[];
    private List<MapEntity>? _children;

    internal void AddChild(MapEntity child)
    {
        (_children ??= new List<MapEntity>()).Add(child);
        child.Parent = this;
    }

    public Quaternion Orientation => IsInterior ? StoredRotation : Quaternion.Inverse(StoredRotation);

    public Matrix4x4 Transform =>
        Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Orientation) * Matrix4x4.CreateTranslation(Position);
}

// An entity set of one interior instance: its objects placed in the world, and whether it is shown. Hidden by
// default, as in the game until a script activates it.
public sealed class PlacedEntitySet
{
    public required uint NameHash { get => _nameHash; init => _nameHash = value; }
    private uint _nameHash;

    internal void Rename(uint nameHash) => _nameHash = nameHash;

    public required MapEntity Interior { get; init; }

    public IReadOnlyList<MapEntity> Entities { get; internal set; } = [];

    public bool IsActive { get; internal set; }
}

// Level of detail of an entity, from the most detailed (HD) to the coarsest (SLOD4).
public enum LodLevel
{
    Hd = 0,
    Lod = 1,
    Slod1 = 2,
    Slod2 = 3,
    Slod3 = 4,
    OrphanHd = 5,
    Slod4 = 6,
}

public static class LodLevels
{
    public static int Coarseness(this LodLevel level) => level switch
    {
        LodLevel.OrphanHd => 0,
        LodLevel.Slod4 => 5,
        _ => (int)level,
    };
}

// Decodes a map data file (.ymap).
public interface IMapDataReader
{
    // Parses the decompressed content of a .ymap (as returned by IGameFileSystem.ReadFile).
    MapData Read(ReadOnlySpan<byte> data);
}

// Boxes of a map file: where its objects are, and from where the game must load it (streaming).
public readonly record struct MapExtents(Vector3 StreamingMin, Vector3 StreamingMax, Vector3 EntitiesMin, Vector3 EntitiesMax)
{
    public static MapExtents Of(MapData map) =>
        new(map.StreamingExtentsMin, map.StreamingExtentsMax, map.EntitiesExtentsMin, map.EntitiesExtentsMax);
}

// Decompressed content of a resource file to write, and the system page flags of its header.
public readonly record struct MapFileContent(byte[] Content, uint SystemPageFlags);

public interface IMapDataWriter
{
    // Builds the decompressed content of a .ymap from source, the file map was read from (the game's, or
    // SavedContent): placement of the entities, deleted entities left out, links to lower-detail parents and boxes of
    // the map updated; everything else is kept.
    MapFileContent Write(ReadOnlySpan<byte> source, MapData map, MapExtents extents);
}
