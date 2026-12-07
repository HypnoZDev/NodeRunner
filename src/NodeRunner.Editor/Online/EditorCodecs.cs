using NodeRunner.Data.Collisions;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Paths;
using NodeRunner.Data.Scenarios;

namespace NodeRunner.Editor.Online;

// Codecs of the editor's edits. Each Apply makes the change through the same calls as the local edit.

internal sealed class PlacementCodec : EditCodec<PlacementEdit>
{
    public override string Tag => "move";

    protected override void Write(PlacementEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Entity);
        w.Write(edit.After);
        CollisionMoveCodec.WriteFollowing(edit.Collision, w);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entity = r.ReadEntity();
        var after = r.ReadPlacement();
        var before = Placement.Of(entity);
        after.ApplyTo(entity);
        return new PlacementEdit(entity, before, after, description) { Collision = CollisionMoveCodec.ReadFollowing(r, description) };
    }
}

internal sealed class GroupPlacementCodec : EditCodec<GroupPlacementEdit>
{
    public override string Tag => "move-group";

    protected override void Write(GroupPlacementEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.WriteList(edit.After, w.Write);
        CollisionMoveCodec.WriteFollowing(edit.Collision, w);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entities = r.ReadEntities();
        var after = r.ReadList(r.ReadPlacement);
        if (after.Count != entities.Count)
            throw new InvalidDataException("Group sizes differ.");
        var before = entities.Select(Placement.Of).ToList();
        for (int i = 0; i < entities.Count; i++)
            after[i].ApplyTo(entities[i]);
        return new GroupPlacementEdit(entities, before, after, description) { Collision = CollisionMoveCodec.ReadFollowing(r, description) };
    }
}

internal sealed class AddCodec : EditCodec<AddEdit>
{
    public override string Tag => "add";

    protected override void Write(AddEdit edit, EditWriter w)
    {
        var entities = edit.Entities.ToList();
        w.WriteMap(entities[0].Map ?? throw new InvalidOperationException("Added object without a map."));
        w.WriteList(entities, w.WriteNewEntity);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        var library = r.Context.Library;
        return AddEdit.Apply(library, map, r.ReadList(r.ReadNewEntity).Select(e => AsInterior(e, library)).ToList(), description);
    }

    // An added interior instance (its type is an interior): the stored rotation is already that of an instance.
    private static MapEntity AsInterior(MapEntity e, Data.Maps.MapLibrary library) =>
        library.GetArchetype(e.ArchetypeHash) is not { Kind: Data.Maps.ArchetypeKind.Interior } ? e : new MapEntity
        {
            ArchetypeHash = e.ArchetypeHash,
            Position = e.Position,
            StoredRotation = e.StoredRotation,
            Scale = e.Scale,
            Flags = e.Flags,
            Guid = e.Guid,
            LodDistance = e.LodDistance,
            ChildLodDistance = e.ChildLodDistance,
            LodLevel = e.LodLevel,
            ParentIndex = e.ParentIndex,
            IsInterior = true,
        };
}

internal sealed class InteriorAddCodec : EditCodec<InteriorAddEdit>
{
    public override string Tag => "add-interior";

    protected override void Write(InteriorAddEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Selection[0].Interior ?? throw new InvalidOperationException("Not in an interior."));
        w.WriteList(edit.Selection, p => w.WriteNewEntity(p.Definition ?? throw new InvalidOperationException("No definition.")));
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var instance = r.ReadEntity();
        return InteriorAddEdit.Apply(r.Context.Library, instance, r.ReadList(r.ReadNewEntity), description);
    }
}

internal sealed class EntitySetMoveCodec : EditCodec<EntitySetMoveEdit>
{
    public override string Tag => "entity-set-move";

    protected override void Write(EntitySetMoveEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.OldPlaced);
        w.Write(edit.SetIndex);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var placed = r.ReadEntities();
        return EntitySetMoveEdit.Apply(r.Context.Library, placed, r.ReadInt(), description);
    }
}

internal sealed class EntityRoomCodec : EditCodec<EntityRoomEdit>
{
    public override string Tag => "entity-room";

    protected override void Write(EntityRoomEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.WriteList(edit.Rooms, w.Write);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var placed = r.ReadEntities();
        return EntityRoomEdit.Apply(r.Context.Library, placed, r.ReadList(r.ReadInt), description);
    }
}

internal sealed class EntityPortalCodec : EditCodec<EntityPortalEdit>
{
    public override string Tag => "entity-portal";

    protected override void Write(EntityPortalEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.WriteList(edit.Places, p =>
        {
            w.Write(p.Room);
            w.Write(p.Portal);
        });
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var placed = r.ReadEntities();
        var places = r.ReadList(() => (r.ReadInt(), r.ReadInt()));
        return EntityPortalEdit.Apply(r.Context.Library, placed, places, description);
    }
}

internal sealed class ArchetypeCodec : EditCodec<ArchetypeEdit>
{
    public override string Tag => "archetype";

    protected override void Write(ArchetypeEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.Write(edit.Archetype);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entities = r.ReadEntities();
        return ArchetypeEdit.Apply(entities, r.ReadUInt(), description);
    }
}

internal sealed class GuidCodec : EditCodec<GuidEdit>
{
    public override string Tag => "guid";

    protected override void Write(GuidEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.WriteList(edit.Guids, w.Write);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entities = r.ReadEntities();
        return GuidEdit.Apply(entities, r.ReadList(r.ReadUInt), description);
    }
}

internal sealed class LodLinkCutCodec : EditCodec<LodLinkCutEdit>
{
    public override string Tag => "lod-link-cut";

    protected override void Write(LodLinkCutEdit edit, EditWriter w) => w.WriteEntities(edit.Selection);

    public override IEdit Apply(EditReader r, string description) => LodLinkCutEdit.Apply(r.ReadEntities(), description);
}

internal sealed class LodParentCodec : EditCodec<LodParentEdit>
{
    public override string Tag => "lod-parent";

    protected override void Write(LodParentEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.WriteEntity(edit.Parent);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var children = r.ReadEntities();
        return LodParentEdit.Apply(children, r.ReadEntity(), description);
    }
}

internal sealed class LodValuesCodec : EditCodec<LodValuesEdit>
{
    public override string Tag => "lod-values";

    protected override void Write(LodValuesEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.Write((int)edit.Level);
        w.Write(edit.LodDistance);
        w.Write(edit.ChildLodDistance);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entities = r.ReadEntities();
        var level = (LodLevel)r.ReadInt();
        float distance = r.ReadFloat();
        return LodValuesEdit.Apply(entities, level, distance, r.ReadFloat(), description);
    }
}

internal sealed class DoorReplaceCodec : EditCodec<DoorReplaceEdit>
{
    public override string Tag => "door-replace";

    protected override void Write(DoorReplaceEdit edit, EditWriter w)
    {
        w.WriteEntities(edit.Selection);
        w.Write(edit.Archetype);
        w.WriteList(edit.After, w.Write);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var entities = r.ReadEntities();
        uint archetype = r.ReadUInt();
        var after = r.ReadList(r.ReadPlacement);
        if (after.Count != entities.Count)
            throw new InvalidDataException("Group sizes differ.");
        return DoorReplaceEdit.Apply(entities, archetype, after, description);
    }
}

internal sealed class EntitySetCodec : EditCodec<EntitySetEdit>
{
    public override string Tag => "entity-set";

    protected override void Write(EntitySetEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Interior);
        w.Write(edit.IsCreation);
        w.Write(edit.Index);
        w.Write(edit.NewName);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var interior = r.ReadEntity();
        bool create = r.ReadBool();
        int index = r.ReadInt();
        uint name = r.ReadUInt();
        return create
            ? EntitySetEdit.Create(r.Context.Library, interior, name, description)
            : EntitySetEdit.Rename(r.Context.Library, interior, index, name, description);
    }
}

internal sealed class DeleteCodec : EditCodec<DeleteEdit>
{
    public override string Tag => "delete";

    // The whole plan is sent (not recomputed): the other computer deletes exactly the same objects.
    protected override void Write(DeleteEdit edit, EditWriter w)
    {
        var plan = edit.Plan;
        w.WriteEntities(plan.Targets);
        w.WriteEntities(plan.Entities);
        w.WriteEntities(plan.Children);
        w.WriteEntities(plan.Parents);
        w.WriteEntities(plan.Copies);
        w.WriteEntities(plan.KeptParents);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var plan = new DeletionPlan
        {
            Targets = r.ReadEntities(),
            Entities = r.ReadEntities(),
            Children = r.ReadEntities(),
            Parents = r.ReadEntities(),
            Copies = r.ReadEntities(),
            KeptParents = r.ReadEntities(),
        };
        return DeleteEdit.Apply(r.Context.Library, plan, description);
    }
}

internal sealed class MergeCodec : EditCodec<MergeEdit>
{
    public override string Tag => "merge";

    protected override void Write(MergeEdit edit, EditWriter w)
    {
        w.WriteList(edit.Moves, m =>
        {
            w.WriteEntity(m.Entity);
            w.Write(m.After);
        });
        w.WriteEntities(edit.Deleted);
        w.Write(edit.Added.Count > 0);
        if (edit.Added.Count > 0)
        {
            w.WriteMap(edit.Added[0].Map ?? throw new InvalidOperationException("Added object without a map."));
            w.WriteList(edit.Added, w.WriteNewEntity);
        }
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var plan = new MergePlan();
        plan.Moves.AddRange(r.ReadList(() => (r.ReadEntity(), r.ReadPlacement())));
        plan.Deletions.AddRange(r.ReadEntities());
        MapData? addTo = null;
        List<MapEntity> added = [];
        if (r.ReadBool())
        {
            addTo = r.ReadMap();
            added = r.ReadList(r.ReadNewEntity);
        }
        return MergeEdit.Apply(r.Context.Library, plan, addTo, added, description);
    }
}

internal sealed class ResolvedMergeCodec : EditCodec<ResolvedMergeEdit>
{
    public override string Tag => "merge-resolved";

    protected override void Write(ResolvedMergeEdit edit, EditWriter w)
    {
        w.WriteList(edit.Moves, m =>
        {
            w.WriteEntity(m.Entity);
            w.Write(m.After);
        });
        w.WriteEntities(edit.Deleted);
        w.WriteEntities(edit.Restored);
        w.Write(edit.Added.Count > 0);
        if (edit.Added.Count > 0)
        {
            w.WriteMap(edit.Added[0].Map ?? throw new InvalidOperationException("Added object without a map."));
            w.WriteList(edit.Added, w.WriteNewEntity);
        }
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var plan = new MergePlan();
        plan.Moves.AddRange(r.ReadList(() => (r.ReadEntity(), r.ReadPlacement())));
        plan.Deletions.AddRange(r.ReadEntities());
        plan.Restorations.AddRange(r.ReadEntities());
        MapData? addTo = null;
        List<MapEntity> added = [];
        if (r.ReadBool())
        {
            addTo = r.ReadMap();
            added = r.ReadList(r.ReadNewEntity);
        }
        return MergeEdit.Apply(r.Context.Library, plan, addTo, added, description);
    }
}

internal sealed class CollisionCodec : EditCodec<CollisionEdit>
{
    public override string Tag => "collision";

    protected override void Write(CollisionEdit edit, EditWriter w) =>
        w.WriteList(edit.After, a =>
        {
            w.Write(a.Polygon.Path);
            w.Write(a.Polygon.Polygon);
            w.Write(a.Removed);
            w.Write(a.Material.HasValue);
            w.Write(a.Material ?? 0);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var after = r.ReadList(() =>
        {
            var polygon = new CollisionPolygon(r.ReadString(), r.ReadInt());
            bool removed = r.ReadBool();
            bool hasMaterial = r.ReadBool();
            byte material = r.ReadByte();
            return (polygon, removed, hasMaterial ? material : (byte?)null);
        });
        var edits = r.Context.Collisions ?? throw new InvalidOperationException("No collision edits here.");
        return CollisionEdit.ToStates(edits, description, after);
    }
}

internal sealed class CollisionFlagsCodec : EditCodec<CollisionFlagsEdit>
{
    public override string Tag => "collision-flags";

    protected override void Write(CollisionFlagsEdit edit, EditWriter w) =>
        w.WriteList(edit.After, a =>
        {
            w.Write(a.Polygon.Path);
            w.Write(a.Polygon.Polygon);
            w.Write(a.Flags.HasValue);
            w.Write((ushort)(a.Flags ?? 0));
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var after = r.ReadList(() =>
        {
            var polygon = new CollisionPolygon(r.ReadString(), r.ReadInt());
            bool has = r.ReadBool();
            ushort flags = r.ReadUShort();
            return (polygon, has ? flags : (ushort?)null);
        });
        var edits = r.Context.Collisions ?? throw new InvalidOperationException("No collision edits here.");
        return CollisionFlagsEdit.ToStates(edits, description, after);
    }
}

internal sealed class NavMeshFlagsCodec : EditCodec<NavMeshFlagsEdit>
{
    public override string Tag => "navmesh-flags";

    protected override void Write(NavMeshFlagsEdit edit, EditWriter w) =>
        w.WriteList(edit.After, a =>
        {
            w.Write(a.Polygon.Tile);
            w.Write(a.Polygon.Polygon);
            w.Write(a.Flags.HasValue);
            var flags = a.Flags ?? default;
            w.Write(flags.Flags0);
            w.Write(flags.Flags1);
            w.Write(flags.Flags2);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var after = r.ReadList(() =>
        {
            var polygon = new NodeRunner.Data.NavMeshes.NavMeshPolygonRef(r.ReadString(), r.ReadInt());
            bool has = r.ReadBool();
            var flags = new NodeRunner.Data.NavMeshes.NavMeshPolygonFlags(r.ReadUShort(), r.ReadUInt(), r.ReadUInt());
            return (polygon, has ? flags : (NodeRunner.Data.NavMeshes.NavMeshPolygonFlags?)null);
        });
        var edits = r.Context.NavMeshes ?? throw new InvalidOperationException("No navmesh edits here.");
        return NavMeshFlagsEdit.ToStates(edits, description, after);
    }
}

internal sealed class NavMeshMoveCodec : EditCodec<NavMeshMoveEdit>
{
    public override string Tag => "navmesh-move";

    protected override void Write(NavMeshMoveEdit edit, EditWriter w) =>
        w.WriteList(edit.After, a =>
        {
            w.Write(a.Vertex.Tile);
            w.Write(a.Vertex.Vertex);
            w.Write(a.Position.HasValue);
            w.Write(a.Position ?? default);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var after = r.ReadList(() =>
        {
            var vertex = new NodeRunner.Data.NavMeshes.NavMeshVertexRef(r.ReadString(), r.ReadInt());
            bool has = r.ReadBool();
            var position = r.ReadVector3();
            return (vertex, has ? position : (System.Numerics.Vector3?)null);
        });
        var edits = r.Context.NavMeshes ?? throw new InvalidOperationException("No navmesh edits here.");
        var edit = new NavMeshMoveEdit(edits, description, after);
        edit.Redo();
        return edit;
    }
}

internal sealed class NavMeshShapeCodec : EditCodec<NavMeshShapeEdit>
{
    public override string Tag => "navmesh-shape";

    protected override void Write(NavMeshShapeEdit edit, EditWriter w)
    {
        var after = edit.After;
        w.WriteList(after.Deleted, d =>
        {
            Write(w, d.Polygon);
            w.Write(d.Deleted);
            w.Write(d.BasePolygons);
        });
        w.WriteList(after.Added, a =>
        {
            Write(w, a.Polygon);
            w.Write(a.BasePolygons);
            w.Write(a.Added is not null);
            if (a.Added is { } added)
            {
                w.WriteList(added.Vertices, w.Write);
                w.Write(added.Flags.Flags0);
                w.Write(added.Flags.Flags1);
                w.Write(added.Flags.Flags2);
            }
        });
        w.WriteList(after.Vertices, v =>
        {
            w.Write(v.Vertex.Tile);
            w.Write(v.Vertex.Vertex);
            w.Write(v.Position.HasValue);
            w.Write(v.Position ?? default);
        });
        w.WriteList(after.Links, l =>
        {
            w.Write(l.Edge.Tile);
            w.Write(l.Edge.Polygon);
            w.Write(l.Edge.Corner);
            w.Write(l.Target.HasValue);
            var target = l.Target ?? default;
            w.Write(target.Tile ?? "");
            w.Write(target.Polygon);
        });
    }

    private static void Write(EditWriter w, NodeRunner.Data.NavMeshes.NavMeshPolygonRef polygon)
    {
        w.Write(polygon.Tile);
        w.Write(polygon.Polygon);
    }

    private static NodeRunner.Data.NavMeshes.NavMeshPolygonRef ReadPolygon(EditReader r) => new(r.ReadString(), r.ReadInt());

    public override IEdit Apply(EditReader r, string description)
    {
        var deleted = r.ReadList(() => (ReadPolygon(r), r.ReadBool(), r.ReadInt()));
        var added = r.ReadList(() =>
        {
            var polygon = ReadPolygon(r);
            int count = r.ReadInt();
            NodeRunner.Data.NavMeshes.NavMeshAddedPolygon? shape = null;
            if (r.ReadBool())
            {
                var vertices = r.ReadList(r.ReadInt);
                shape = new(vertices, new NodeRunner.Data.NavMeshes.NavMeshPolygonFlags(r.ReadUShort(), r.ReadUInt(), r.ReadUInt()));
            }
            return (polygon, shape, count);
        });
        var vertices = r.ReadList(() =>
        {
            var vertex = new NodeRunner.Data.NavMeshes.NavMeshVertexRef(r.ReadString(), r.ReadInt());
            bool has = r.ReadBool();
            var position = r.ReadVector3();
            return (vertex, has ? position : (System.Numerics.Vector3?)null);
        });
        var links = r.ReadList(() =>
        {
            var edge = new NodeRunner.Data.NavMeshes.NavMeshEdgeRef(r.ReadString(), r.ReadInt(), r.ReadInt());
            bool has = r.ReadBool();
            var target = new NodeRunner.Data.NavMeshes.NavMeshLinkTarget(r.ReadString(), r.ReadInt());
            return (edge, has ? target : (NodeRunner.Data.NavMeshes.NavMeshLinkTarget?)null);
        });
        var edits = r.Context.NavMeshes ?? throw new InvalidOperationException("No navmesh edits here.");
        var edit = new NavMeshShapeEdit(edits, description,
            new NavMeshShapeEdit.Change { Deleted = deleted, Added = added, Vertices = vertices, Links = links });
        edit.Redo();
        return edit;
    }
}

internal sealed class CollisionAddCodec : EditCodec<CollisionAddEdit>
{
    public override string Tag => "collision-add";

    protected override void Write(CollisionAddEdit edit, EditWriter w)
    {
        w.Write(edit.Path);
        w.Write(edit.Creates);
        w.WriteList(edit.Triangles, t =>
        {
            w.WriteList(t.Corners, w.Write);
            w.Write(t.Material);
            w.Write(t.Flags);
            w.Write((int)t.Shape);
            w.Write(t.Radius);
        });
    }

    public override IEdit Apply(EditReader r, string description)
    {
        string path = r.ReadString();
        bool creates = r.ReadBool();
        var triangles = r.ReadList(() =>
        {
            var corners = r.ReadList(r.ReadFloat);
            byte material = r.ReadByte();
            ushort flags = r.ReadUShort();
            var shape = (CollisionShape)r.ReadInt();
            float radius = r.ReadFloat();
            var added = new CollisionTriangle([.. corners], material, flags) { Shape = shape, Radius = radius };
            if (!Enum.IsDefined(shape) || !added.IsValid)
                throw new InvalidDataException("Collision shape: wrong corners or radius.");
            return added;
        });
        var edits = r.Context.Collisions ?? throw new InvalidOperationException("No collision edits here.");
        var edit = new CollisionAddEdit(edits, description, path, triangles) { Creates = creates };
        edit.Redo();
        return edit;
    }
}

internal sealed class CollisionMoveCodec : EditCodec<CollisionMoveEdit>
{
    public override string Tag => "collision-move";

    protected override void Write(CollisionMoveEdit edit, EditWriter w) => WriteMoves(edit, w);

    public override IEdit Apply(EditReader r, string description)
    {
        var moves = ReadMoves(r);
        var edits = r.Context.Collisions ?? throw new InvalidOperationException("No collision edits here.");
        var edit = new CollisionMoveEdit(edits, description, moves);
        edit.Redo();
        return edit;
    }

    private static void WriteMoves(CollisionMoveEdit edit, EditWriter w) =>
        w.WriteList(edit.Moves, m =>
        {
            w.Write(m.Path);
            w.WriteList(m.Move.Polygons, w.Write);
            w.WriteList(m.Move.Matrix, w.Write);
            w.Write(m.Move.Corner);
        });

    private static List<(string, CollisionMove)> ReadMoves(EditReader r) => r.ReadList(() =>
    {
        string path = r.ReadString();
        var polygons = r.ReadList(r.ReadInt);
        var matrix = r.ReadList(r.ReadFloat);
        if (matrix.Count != 16)
            throw new InvalidDataException("Collision move: 16 numbers expected.");
        int corner = r.ReadInt();
        return (path, new CollisionMove([.. polygons], [.. matrix]) { Corner = corner });
    });

    // The collision moved with objects (PlacementEdit.Collision): already applied by the caller's move.
    public static void WriteFollowing(CollisionMoveEdit? edit, EditWriter w)
    {
        w.Write(edit is not null);
        if (edit is not null)
            WriteMoves(edit, w);
    }

    public static CollisionMoveEdit? ReadFollowing(EditReader r, string description)
    {
        if (!r.ReadBool())
            return null;
        var moves = ReadMoves(r);
        if (r.Context.Collisions is not { } edits)
            return null;
        var edit = new CollisionMoveEdit(edits, description, moves);
        edit.Redo();
        return edit;
    }
}

internal sealed class CollisionOpeningCodec : EditCodec<CollisionOpeningEdit>
{
    public override string Tag => "collision-opening";

    protected override void Write(CollisionOpeningEdit edit, EditWriter w) => WriteOpenings(edit, w);

    public override IEdit Apply(EditReader r, string description)
    {
        var openings = ReadOpenings(r);
        var edits = r.Context.Collisions ?? throw new InvalidOperationException("No collision edits here.");
        var edit = new CollisionOpeningEdit(edits, description, openings);
        edit.Redo();
        return edit;
    }

    public static void WriteOpenings(CollisionOpeningEdit edit, EditWriter w) =>
        w.WriteList(edit.Openings, o =>
        {
            w.Write(o.Path);
            w.WriteList(o.Opening.Bottom, w.Write);
            w.WriteList(o.Opening.Normal, w.Write);
            w.Write(o.Opening.Width);
            w.Write(o.Opening.Height);
            w.Write(o.Opening.Depth);
        });

    public static List<(string, CollisionOpening)> ReadOpenings(EditReader r) => r.ReadList(() =>
    {
        string path = r.ReadString();
        var bottom = r.ReadList(r.ReadFloat);
        var normal = r.ReadList(r.ReadFloat);
        if (bottom.Count != 3 || normal.Count != 3)
            throw new InvalidDataException("Collision opening: 3 numbers expected.");
        return (path, new CollisionOpening([.. bottom], [.. normal], r.ReadFloat(), r.ReadFloat(), r.ReadFloat()));
    });
}

internal sealed class PathNodeMoveCodec : EditCodec<PathNodeMoveEdit>
{
    public override string Tag => "path-node-move";

    protected override void Write(PathNodeMoveEdit edit, EditWriter w)
    {
        w.Write(edit.Node.Id.AreaId);
        w.Write(edit.Node.Id.NodeId);
        w.Write(edit.After);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var id = new PathNodeId(r.ReadUShort(), r.ReadUShort());
        var after = r.ReadVector3();
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = network.GetNode(id) ?? throw new InvalidDataException($"Path node {id.AreaId}:{id.NodeId} not found here.");
        var before = node.Position;
        network.MoveNode(node, after);
        return new PathNodeMoveEdit(network, node, before, after, description);
    }
}

internal sealed class PathNodeValuesCodec : EditCodec<PathNodeValuesEdit>
{
    public override string Tag => "path-node-values";

    protected override void Write(PathNodeValuesEdit edit, EditWriter w)
    {
        w.Write(edit.Node.Id.AreaId);
        w.Write(edit.Node.Id.NodeId);
        PathNodeCodecs.Write(w, edit.After);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var id = new PathNodeId(r.ReadUShort(), r.ReadUShort());
        var after = PathNodeCodecs.ReadValues(r);
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = network.GetNode(id) ?? throw new InvalidDataException($"Path node {id.AreaId}:{id.NodeId} not found here.");
        var before = node.Values;
        network.SetValues(node, after);
        return new PathNodeValuesEdit(network, node, before, after, description);
    }
}

internal sealed class PathNodeDeleteCodec : EditCodec<PathNodeDeleteEdit>
{
    public override string Tag => "path-node-delete";

    protected override void Write(PathNodeDeleteEdit edit, EditWriter w)
    {
        w.Write(edit.Id.AreaId);
        w.Write(edit.Id.NodeId);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = PathNodeCodecs.Node(network, r);
        return PathNodeDeleteEdit.Apply(network, node, description) ?? throw new InvalidDataException("Path node not deleted here.");
    }
}

internal sealed class PathNodeGroupMoveCodec : EditCodec<PathNodeGroupMoveEdit>
{
    public override string Tag => "path-node-move-group";

    protected override void Write(PathNodeGroupMoveEdit edit, EditWriter w) =>
        w.WriteList([.. edit.Nodes.Zip(edit.After)], item =>
        {
            w.Write(item.First.Id.AreaId);
            w.Write(item.First.Id.NodeId);
            w.Write(item.Second);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var moves = r.ReadList(() => (Node: PathNodeCodecs.Node(network, r), After: r.ReadVector3()));
        var before = moves.Select(m => m.Node.Position).ToList();
        foreach (var (node, after) in moves)
            network.MoveNode(node, after);
        return new PathNodeGroupMoveEdit(network, [.. moves.Select(m => m.Node)], before, [.. moves.Select(m => m.After)], description);
    }
}

internal sealed class PathNodeGroupValuesCodec : EditCodec<PathNodeGroupValuesEdit>
{
    public override string Tag => "path-node-values-group";

    protected override void Write(PathNodeGroupValuesEdit edit, EditWriter w) =>
        w.WriteList([.. edit.Nodes.Zip(edit.After)], item =>
        {
            w.Write(item.First.Id.AreaId);
            w.Write(item.First.Id.NodeId);
            PathNodeCodecs.Write(w, item.Second);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var changes = r.ReadList(() => (Node: PathNodeCodecs.Node(network, r), After: PathNodeCodecs.ReadValues(r)));
        var before = changes.Select(c => c.Node.Values).ToList();
        foreach (var (node, after) in changes)
            network.SetValues(node, after);
        return new PathNodeGroupValuesEdit(network, [.. changes.Select(c => c.Node)], before, [.. changes.Select(c => c.After)], description);
    }
}

internal sealed class PathNodeGroupDeleteCodec : EditCodec<PathNodeGroupDeleteEdit>
{
    public override string Tag => "path-node-delete-group";

    // The numbers as they were at each deletion: deleting them again in this order finds the same nodes.
    protected override void Write(PathNodeGroupDeleteEdit edit, EditWriter w) =>
        w.WriteList(edit.Ids, id =>
        {
            w.Write(id.AreaId);
            w.Write(id.NodeId);
        });

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var ids = r.ReadList(() => new PathNodeId(r.ReadUShort(), r.ReadUShort()));
        return PathNodeGroupDeleteEdit.ApplyByIds(network, ids, description)
            ?? throw new InvalidDataException("Path nodes not deleted here.");
    }
}

internal sealed class PathLinkDeleteCodec : EditCodec<PathLinkDeleteEdit>
{
    public override string Tag => "path-link-delete";

    protected override void Write(PathLinkDeleteEdit edit, EditWriter w)
    {
        w.Write(edit.Node.Id.AreaId);
        w.Write(edit.Node.Id.NodeId);
        w.Write(edit.Other.Id.AreaId);
        w.Write(edit.Other.Id.NodeId);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = PathNodeCodecs.Node(network, r);
        var other = PathNodeCodecs.Node(network, r);
        return PathLinkDeleteEdit.Apply(network, node, other, description) ?? throw new InvalidDataException("Path link not deleted here.");
    }
}

internal sealed class PathNodeAddCodec : EditCodec<PathNodeAddEdit>
{
    public override string Tag => "path-node-add";

    protected override void Write(PathNodeAddEdit edit, EditWriter w)
    {
        w.Write(edit.Position);
        w.Write(edit.Pedestrian);
        PathNodeCodecs.Write(w, edit.Values);
        w.Write(edit.StreetName);
        w.Write(edit.LinkedTo is not null);
        if (edit.LinkedTo is { } id)
        {
            w.Write(id.AreaId);
            w.Write(id.NodeId);
            w.Write((byte)edit.LanesForward);
            w.Write((byte)edit.LanesBackward);
        }
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var position = r.ReadVector3();
        bool pedestrian = r.ReadBool();
        var values = PathNodeCodecs.ReadValues(r);
        uint street = r.ReadUInt();
        PathNode? linkTo = null;
        int forward = 0, backward = 0;
        if (r.ReadBool())
        {
            linkTo = PathNodeCodecs.Node(network, r);
            forward = r.ReadByte();
            backward = r.ReadByte();
        }
        return PathNodeAddEdit.Apply(network, position, pedestrian, values, street, linkTo, forward, backward, description)
            ?? throw new InvalidDataException("Path node not added here.");
    }
}

internal sealed class PathLinkAddCodec : EditCodec<PathLinkAddEdit>
{
    public override string Tag => "path-link-add";

    protected override void Write(PathLinkAddEdit edit, EditWriter w)
    {
        w.Write(edit.Node.Id.AreaId);
        w.Write(edit.Node.Id.NodeId);
        w.Write(edit.Other.Id.AreaId);
        w.Write(edit.Other.Id.NodeId);
        w.Write((byte)edit.LanesForward);
        w.Write((byte)edit.LanesBackward);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = PathNodeCodecs.Node(network, r);
        var other = PathNodeCodecs.Node(network, r);
        int forward = r.ReadByte(), backward = r.ReadByte();
        return PathLinkAddEdit.Apply(network, node, other, forward, backward, description) ?? throw new InvalidDataException("Path link not added here.");
    }
}

internal sealed class PathLinkLanesCodec : EditCodec<PathLinkLanesEdit>
{
    public override string Tag => "path-link-lanes";

    protected override void Write(PathLinkLanesEdit edit, EditWriter w)
    {
        w.Write(edit.Node.Id.AreaId);
        w.Write(edit.Node.Id.NodeId);
        w.Write(edit.Other.Id.AreaId);
        w.Write(edit.Other.Id.NodeId);
        w.Write((byte)edit.LanesForward);
        w.Write((byte)edit.LanesBackward);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var network = r.Context.Paths ?? throw new InvalidOperationException("No road network here.");
        var node = PathNodeCodecs.Node(network, r);
        var other = PathNodeCodecs.Node(network, r);
        int forward = r.ReadByte(), backward = r.ReadByte();
        return PathLinkLanesEdit.Apply(network, node, other, forward, backward, description) ?? throw new InvalidDataException("Path link lanes not changed here.");
    }
}

internal sealed class ScenarioCodec : EditCodec<ScenarioEdit>
{
    public override string Tag => "scenario";

    protected override void Write(ScenarioEdit edit, EditWriter w)
    {
        w.Write(edit.Point.Region?.Name ?? "");
        w.Write(edit.Point.Index);
        var v = edit.After;
        w.Write(v.Position);
        w.Write(v.Heading);
        w.Write(v.TypeHash);
        foreach (byte b in (byte[])[v.Probability, v.StartHour, v.EndHour, v.Availability, v.Radius, v.TimeTillPedLeaves])
            w.Write(b);
        w.Write(v.Flags);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var set = r.Context.Scenarios ?? throw new InvalidOperationException("No scenarios here.");
        string region = r.ReadString();
        int index = r.ReadInt();
        var point = set.Regions.FirstOrDefault(g => string.Equals(g.Name, region, StringComparison.OrdinalIgnoreCase)) is { } found && index >= 0 && index < found.Points.Count
            ? found.Points[index]
            : throw new InvalidDataException($"Scenario point {region}:{index} not found here.");
        var after = new ScenarioValues(r.ReadVector3(), r.ReadFloat(), r.ReadUInt(), r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte(),
            r.ReadByte(), r.ReadByte(), r.ReadUInt());
        var before = point.Values;
        set.SetValues(point, after);
        return new ScenarioEdit(set, point, before, after, description);
    }
}

internal sealed class ScenarioAddCodec : EditCodec<ScenarioAddEdit>
{
    public override string Tag => "scenario-add";

    protected override void Write(ScenarioAddEdit edit, EditWriter w)
    {
        w.Write(edit.RegionName);
        w.Write(edit.Index);
        w.Write(edit.TemplateIndex);
        ScenarioCodecs.Write(w, edit.Values);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var set = r.Context.Scenarios ?? throw new InvalidOperationException("No scenarios here.");
        var region = ScenarioCodecs.Region(set, r.ReadString());
        int index = r.ReadInt();
        int template = r.ReadInt();
        var values = ScenarioCodecs.ReadValues(r);
        var source = template >= 0 && template < region.Points.Count ? region.Points[template] : null;
        return ScenarioAddEdit.Apply(set, region, values, source, description, index);
    }
}

internal sealed class ScenarioDeleteCodec : EditCodec<ScenarioDeleteEdit>
{
    public override string Tag => "scenario-delete";

    protected override void Write(ScenarioDeleteEdit edit, EditWriter w)
    {
        w.Write(edit.RegionName);
        w.Write(edit.Index);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var set = r.Context.Scenarios ?? throw new InvalidOperationException("No scenarios here.");
        var region = ScenarioCodecs.Region(set, r.ReadString());
        int index = r.ReadInt();
        var point = index >= 0 && index < region.Points.Count ? region.Points[index] : throw new InvalidDataException($"Scenario point {region.Name}:{index} not found here.");
        return ScenarioDeleteEdit.Apply(set, point, description) ?? throw new InvalidDataException("Scenario point not deleted here.");
    }
}

internal static class ScenarioCodecs
{
    public static void Write(EditWriter w, ScenarioValues v)
    {
        w.Write(v.Position);
        w.Write(v.Heading);
        w.Write(v.TypeHash);
        foreach (byte b in (byte[])[v.Probability, v.StartHour, v.EndHour, v.Availability, v.Radius, v.TimeTillPedLeaves])
            w.Write(b);
        w.Write(v.Flags);
    }

    public static ScenarioValues ReadValues(EditReader r) => new(r.ReadVector3(), r.ReadFloat(), r.ReadUInt(), r.ReadByte(), r.ReadByte(),
        r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadUInt());

    public static ScenarioRegion Region(ScenarioSet set, string name) =>
        set.Regions.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Scenario region {name} not found here.");
}

internal static class PathNodeCodecs
{
    public static void Write(EditWriter w, PathNodeValues v)
    {
        foreach (byte b in (byte[])[v.Flags0, v.Flags1, v.Flags2, v.Flags3, v.Flags4, v.LinkCountExtra])
            w.Write(b);
    }

    public static PathNodeValues ReadValues(EditReader r) =>
        new(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());

    public static PathNode Node(PathNetwork network, EditReader r)
    {
        var id = new PathNodeId(r.ReadUShort(), r.ReadUShort());
        return network.GetNode(id) ?? throw new InvalidDataException($"Path node {id.AreaId}:{id.NodeId} not found here.");
    }
}

internal sealed class RoomCodec : EditCodec<RoomEdit>
{
    public override string Tag => "room";

    protected override void Write(RoomEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Interior);
        w.Write(edit.Index);
        w.Write(edit.After);
        w.WriteList(edit.Portals, p => { w.Write(p.Index); w.Write(p.After); });
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var interior = r.ReadEntity();
        int index = r.ReadInt();
        var room = r.ReadRoom();
        var portals = r.ReadList(() => (r.ReadInt(), r.ReadPortal()));
        return RoomEdit.Apply(r.Context.Library, interior, index, room, description, portals);
    }
}

internal sealed class PortalCodec : EditCodec<PortalEdit>
{
    public override string Tag => "portal";

    protected override void Write(PortalEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Interior);
        w.Write(edit.Index);
        w.Write(edit.After);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var interior = r.ReadEntity();
        int index = r.ReadInt();
        return PortalEdit.Apply(r.Context.Library, interior, index, r.ReadPortal(), description);
    }
}

internal sealed class InteriorLayoutCodec : EditCodec<InteriorLayoutEdit>
{
    public override string Tag => "interior-layout";

    // Sent as the operation (add or remove a room or portal), not as the whole layout: the other computer renumbers
    // its objects with the same rules.
    protected override void Write(InteriorLayoutEdit edit, EditWriter w)
    {
        w.WriteEntity(edit.Interior);
        w.Write(edit.IsPortal);
        w.Write(edit.Added);
        w.Write(edit.Index);
        if (edit.Added && edit.IsPortal)
            w.Write(edit.After.Portals[edit.Index]);
        else if (edit.Added)
            w.Write(edit.After.Rooms[edit.Index]);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var library = r.Context.Library;
        var interior = r.ReadEntity();
        bool isPortal = r.ReadBool(), added = r.ReadBool();
        int index = r.ReadInt();
        uint hash = interior.ArchetypeHash;
        Func<int> change = (isPortal, added) switch
        {
            (true, true) => AddAt(r.ReadPortal(), p => library.AddPortal(hash, p)),
            (false, true) => AddAt(r.ReadRoom(), room => library.AddRoom(hash, room)),
            (true, false) => () => { library.RemovePortal(hash, index); return index; },
            (false, false) => () => { library.RemoveRoom(hash, index); return index; },
        };
        return InteriorLayoutEdit.Apply(library, interior, change, description, isPortal, added);

        Func<int> AddAt<T>(T item, Func<T, int> add) => () =>
        {
            int at = add(item);
            return at == index ? at : throw new InvalidDataException("Interior rooms differ here.");
        };
    }
}

internal sealed class InteriorCreateCodec : EditCodec<InteriorCreateEdit>
{
    public override string Tag => "interior-create";

    protected override void Write(InteriorCreateEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Interior.Map ?? throw new InvalidOperationException("Interior without a map."));
        w.Write(edit.Name);
        w.Write(edit.Interior.Position);
        w.Write(edit.Interior.Orientation);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        string name = r.ReadString();
        var position = r.ReadVector3();
        return InteriorCreateEdit.Apply(r.Context.Library, map, name, position, r.ReadQuaternion(), description);
    }
}

internal sealed class InteriorDuplicateCodec : EditCodec<InteriorDuplicateEdit>
{
    public override string Tag => "interior-duplicate";

    protected override void Write(InteriorDuplicateEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Interior.Map ?? throw new InvalidOperationException("Interior without a map."));
        w.Write(edit.SourceHash);
        w.Write(edit.Name);
        w.Write(edit.Interior.Position);
        w.Write(edit.Interior.Orientation);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        uint source = r.ReadUInt();
        string name = r.ReadString();
        var position = r.ReadVector3();
        return InteriorDuplicateEdit.Apply(r.Context.Library, map, source, name, position, r.ReadQuaternion(), description);
    }
}

internal sealed class CarGeneratorCodec : EditCodec<CarGeneratorEdit>
{
    public override string Tag => "car-generator";

    protected override void Write(CarGeneratorEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
        var s = edit.After;
        w.Write(s.Position);
        w.Write(s.Orientation.X);
        w.Write(s.Orientation.Y);
        w.Write(s.Width);
        w.Write(s.CarModel);
        w.Write(s.Flags);
        w.Write(s.Color1);
        w.Write(s.Color2);
        w.Write(s.Color3);
        w.Write(s.Color4);
        w.Write(s.PopGroup);
        w.Write(s.Livery);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        int index = r.ReadInt();
        if (index < 0 || index >= map.CarGenerators.Count)
            throw new InvalidDataException("Parking spot not found here.");
        var before = map.CarGenerators[index];
        var after = before with
        {
            Position = r.ReadVector3(),
            Orientation = new System.Numerics.Vector2(r.ReadFloat(), r.ReadFloat()),
            Width = r.ReadFloat(),
            CarModel = r.ReadUInt(),
            Flags = r.ReadUInt(),
            Color1 = r.ReadInt(),
            Color2 = r.ReadInt(),
            Color3 = r.ReadInt(),
            Color4 = r.ReadInt(),
            PopGroup = r.ReadUInt(),
            Livery = r.ReadInt(),
        };
        map.SetCarGenerator(index, after);
        return new CarGeneratorEdit(map, index, before, after, description);
    }
}

internal sealed class TimecycleCodec : EditCodec<TimecycleEdit>
{
    public override string Tag => "timecycle";

    protected override void Write(TimecycleEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
        var z = edit.After;
        w.Write(z.NameHash);
        w.Write(z.BoundsMin);
        w.Write(z.BoundsMax);
        w.Write(z.Percentage);
        w.Write(z.Range);
        w.Write(z.StartHour);
        w.Write(z.EndHour);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        int index = r.ReadInt();
        if (index < 0 || index >= map.TimecycleModifiers.Count)
            throw new InvalidDataException("Timecycle zone not found here.");
        var before = map.TimecycleModifiers[index];
        var after = before with
        {
            NameHash = r.ReadUInt(),
            BoundsMin = r.ReadVector3(),
            BoundsMax = r.ReadVector3(),
            Percentage = r.ReadFloat(),
            Range = r.ReadFloat(),
            StartHour = r.ReadUInt(),
            EndHour = r.ReadUInt(),
        };
        map.SetTimecycleModifier(index, after);
        return new TimecycleEdit(map, index, before, after, description);
    }
}

internal sealed class TimecycleAddCodec : EditCodec<TimecycleAddEdit>
{
    public override string Tag => "timecycle-add";

    protected override void Write(TimecycleAddEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
        var z = edit.Zone;
        w.Write(z.NameHash);
        w.Write(z.BoundsMin);
        w.Write(z.BoundsMax);
        w.Write(z.Percentage);
        w.Write(z.Range);
        w.Write(z.StartHour);
        w.Write(z.EndHour);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        // Zones are only added at the end: the same number on every computer.
        if (r.ReadInt() != map.TimecycleModifiers.Count)
            throw new InvalidDataException("Timecycle zones differ here.");
        var zone = new TimecycleModifier
        {
            NameHash = r.ReadUInt(),
            BoundsMin = r.ReadVector3(),
            BoundsMax = r.ReadVector3(),
            Percentage = r.ReadFloat(),
            Range = r.ReadFloat(),
            StartHour = r.ReadUInt(),
            EndHour = r.ReadUInt(),
        };
        return TimecycleAddEdit.Apply(map, zone, description);
    }
}

internal sealed class TimecycleDeleteCodec : EditCodec<TimecycleDeleteEdit>
{
    public override string Tag => "timecycle-delete";

    protected override void Write(TimecycleDeleteEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        return TimecycleDeleteEdit.Apply(map, r.ReadInt(), description);
    }
}

internal sealed class LodLightCodec : EditCodec<LodLightEdit>
{
    public override string Tag => "lod-light";

    protected override void Write(LodLightEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Distant);
        w.Write(edit.Index);
        w.Write(edit.After.Light.Position);
        w.Write(edit.After.Light.Rgbi);
        bool details = edit.Lod is not null && edit.After.Details is not null;
        w.Write(details);
        if (!details)
            return;
        w.WriteMap(edit.Lod!);
        var d = edit.After.Details!.Value;
        w.Write(d.Direction);
        w.Write(d.Falloff);
        w.Write(d.FalloffExponent);
        w.Write(d.TimeAndStateFlags);
        w.Write(d.Hash);
        w.Write(d.ConeInnerAngle);
        w.Write(d.ConeOuterAngleOrCapExt);
        w.Write(d.CoronaIntensity);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var distant = r.ReadMap();
        int index = r.ReadInt();
        if (index < 0 || index >= distant.DistantLights.Count)
            throw new InvalidDataException("Distant light not found here.");
        var light = new DistantLodLight(r.ReadVector3(), r.ReadUInt());
        MapData? lod = null;
        LodLight? details = null;
        if (r.ReadBool())
        {
            lod = r.ReadMap();
            if (index >= lod.LodLights.Count)
                throw new InvalidDataException("Light details not found here.");
            details = new LodLight(r.ReadVector3(), r.ReadFloat(), r.ReadFloat(), r.ReadUInt(), r.ReadUInt(), r.ReadByte(), r.ReadByte(), r.ReadByte());
        }
        var before = LodLightValues.Of(distant, lod, index);
        var after = new LodLightValues(light, details ?? before.Details);
        after.ApplyTo(distant, lod, index);
        return new LodLightEdit(distant, lod, index, before, after, description);
    }
}

internal sealed class LodLightAddCodec : EditCodec<LodLightAddEdit>
{
    public override string Tag => "lod-light-add";

    protected override void Write(LodLightAddEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Distant);
        w.WriteMap(edit.Lod!);
        w.Write(edit.Index);
        var (light, details) = (edit.Values.Light, edit.Values.Details!.Value);
        w.Write(light.Position);
        w.Write(light.Rgbi);
        w.Write(details.Direction);
        w.Write(details.Falloff);
        w.Write(details.FalloffExponent);
        w.Write(details.TimeAndStateFlags);
        w.Write(details.Hash);
        w.Write(details.ConeInnerAngle);
        w.Write(details.ConeOuterAngleOrCapExt);
        w.Write(details.CoronaIntensity);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var distant = r.ReadMap();
        var lod = r.ReadMap();
        // A light file made on the other computer: its details file is the child of its distant one.
        if (lod.IsCustom && lod != distant)
            lod.ParentHash = distant.NameHash;
        // Lights are only added at the end: the same number on every computer.
        if (r.ReadInt() != distant.DistantLights.Count)
            throw new InvalidDataException("Distant lights differ here.");
        var light = new DistantLodLight(r.ReadVector3(), r.ReadUInt());
        var details = new LodLight(r.ReadVector3(), r.ReadFloat(), r.ReadFloat(), r.ReadUInt(), r.ReadUInt(), r.ReadByte(), r.ReadByte(), r.ReadByte());
        return LodLightAddEdit.Apply(distant, lod, light, details, description);
    }
}

internal sealed class LodLightDeleteCodec : EditCodec<LodLightDeleteEdit>
{
    public override string Tag => "lod-light-delete";

    protected override void Write(LodLightDeleteEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Distant);
        w.Write(edit.Lod is not null);
        if (edit.Lod is { } lod)
            w.WriteMap(lod);
        w.Write(edit.Index);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var distant = r.ReadMap();
        var lod = r.ReadBool() ? r.ReadMap() : null;
        return LodLightDeleteEdit.Apply(distant, lod, r.ReadInt(), description);
    }
}

internal sealed class CarGeneratorAddCodec : EditCodec<CarGeneratorAddEdit>
{
    public override string Tag => "car-generator-add";

    protected override void Write(CarGeneratorAddEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
        var s = edit.Spot;
        w.Write(s.Position);
        w.Write(s.Orientation.X);
        w.Write(s.Orientation.Y);
        w.Write(s.Width);
        w.Write(s.CarModel);
        w.Write(s.Flags);
        w.Write(s.Color1);
        w.Write(s.Color2);
        w.Write(s.Color3);
        w.Write(s.Color4);
        w.Write(s.PopGroup);
        w.Write(s.Livery);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        // Spots are only added at the end: the same number on every computer.
        if (r.ReadInt() != map.CarGenerators.Count)
            throw new InvalidDataException("Parking spots differ here.");
        var spot = new CarGenerator
        {
            Position = r.ReadVector3(),
            Orientation = new System.Numerics.Vector2(r.ReadFloat(), r.ReadFloat()),
            Width = r.ReadFloat(),
            CarModel = r.ReadUInt(),
            Flags = r.ReadUInt(),
            Color1 = r.ReadInt(),
            Color2 = r.ReadInt(),
            Color3 = r.ReadInt(),
            Color4 = r.ReadInt(),
            PopGroup = r.ReadUInt(),
            Livery = r.ReadInt(),
        };
        return CarGeneratorAddEdit.Apply(map, spot, description);
    }
}

internal sealed class CarGeneratorDeleteCodec : EditCodec<CarGeneratorDeleteEdit>
{
    public override string Tag => "car-generator-delete";

    protected override void Write(CarGeneratorDeleteEdit edit, EditWriter w)
    {
        w.WriteMap(edit.Map);
        w.Write(edit.Index);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var map = r.ReadMap();
        return CarGeneratorDeleteEdit.Apply(map, r.ReadInt(), description);
    }
}

internal sealed class GrassPaintCodec : EditCodec<GrassPaintEdit>
{
    public override string Tag => "grass-paint";

    protected override void Write(GrassPaintEdit edit, EditWriter w)
    {
        w.WriteList(edit.Kinds, k =>
        {
            w.Write(k.Archetype);
            w.Write(k.ScaleRange);
            w.Write(k.LodDistance);
            w.Write(k.FadeStart);
            w.Write(k.InstanceFadeRange);
            w.Write(k.OrientToTerrain);
        });
        w.WriteList(edit.Changes, c =>
        {
            w.Write(c.File);
            w.WriteBytes(GrassEdits.Pack(c.Added));
            w.WriteBytes(GrassEdits.Pack(c.Erased));
            w.WriteList(c.ErasedOriginals, w.Write);
        });
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var kinds = r.ReadList(() => new GrassKind(r.ReadUInt(), r.ReadVector3(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat()));
        var changes = r.ReadList(() => new GrassFileChange(r.ReadString(), GrassEdits.Unpack(r.ReadBytes()), GrassEdits.Unpack(r.ReadBytes()),
            r.ReadList(r.ReadLong)));
        var edits = r.Context.Grass ?? throw new InvalidOperationException("No grass edits here.");
        var edit = new GrassPaintEdit(edits, description, kinds, changes);
        edit.Redo();
        return edit;
    }
}

internal sealed class WaterAreaCodec : EditCodec<WaterAreaEdit>
{
    public override string Tag => "water-area";

    protected override void Write(WaterAreaEdit edit, EditWriter w)
    {
        w.Write(edit.Item.File);
        w.Write((byte)edit.Item.Kind);
        w.Write(edit.Item.Index);
        WriteState(edit.Before, w);
        WriteState(edit.After, w);
    }

    private static void WriteState(NodeRunner.Data.Water.WaterState state, EditWriter w)
    {
        w.Write(state.Deleted);
        WriteArea(state.Area, w);
    }

    private static NodeRunner.Data.Water.WaterState ReadState(EditReader r)
    {
        bool deleted = r.ReadBool();
        return new NodeRunner.Data.Water.WaterState(ReadArea(r), deleted);
    }

    private static void WriteArea(NodeRunner.Data.Water.WaterArea? area, EditWriter w)
    {
        w.Write(area is not null);
        if (area is not { } a)
            return;
        w.Write((byte)a.Kind);
        w.Write(a.MinX);
        w.Write(a.MaxX);
        w.Write(a.MinY);
        w.Write(a.MaxY);
        w.Write(a.Z);
        w.Write((int)a.Shape);
        w.Write(a.Invisible);
        w.Write(a.LimitedDepth);
        w.Write(a.NoStencil);
        w.Write(a.Alpha1);
        w.Write(a.Alpha2);
        w.Write(a.Alpha3);
        w.Write(a.Alpha4);
        w.Write(a.Dampening);
        w.Write(a.Amplitude);
        w.Write(a.Direction.X);
        w.Write(a.Direction.Y);
    }

    private static NodeRunner.Data.Water.WaterArea? ReadArea(EditReader r)
    {
        if (!r.ReadBool())
            return null;
        return new NodeRunner.Data.Water.WaterArea((NodeRunner.Data.Water.WaterKind)r.ReadByte(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
        {
            Z = r.ReadFloat(),
            Shape = (NodeRunner.Data.Water.WaterQuadShape)r.ReadInt(),
            Invisible = r.ReadBool(),
            LimitedDepth = r.ReadBool(),
            NoStencil = r.ReadBool(),
            Alpha1 = r.ReadInt(),
            Alpha2 = r.ReadInt(),
            Alpha3 = r.ReadInt(),
            Alpha4 = r.ReadInt(),
            Dampening = r.ReadFloat(),
            Amplitude = r.ReadFloat(),
            Direction = new System.Numerics.Vector2(r.ReadFloat(), r.ReadFloat()),
        };
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var item = new NodeRunner.Data.Water.WaterRef(r.ReadInt(), (NodeRunner.Data.Water.WaterKind)r.ReadByte(), r.ReadInt());
        var before = ReadState(r);
        var after = ReadState(r);
        var edits = r.Context.Water ?? throw new InvalidOperationException("No water edits here.");
        var edit = new WaterAreaEdit(edits, item, before, after, description);
        edit.Redo();
        return edit;
    }
}

internal sealed class TrainTrackCodec : EditCodec<TrainTrackEdit>
{
    public override string Tag => "train-track";

    protected override void Write(TrainTrackEdit edit, EditWriter w)
    {
        w.Write(edit.Track);
        WriteState(edit.Before, w);
        WriteState(edit.After, w);
    }

    private static void WriteState(NodeRunner.Data.Trains.TrainTrackState? state, EditWriter w)
    {
        w.Write(state is not null);
        if (state is null)
            return;
        w.Write(state.IsPingPong);
        w.Write(state.StopsAtStations);
        w.Write(state.MultiplayerStopsAtStations);
        w.Write(state.Speed);
        w.Write(state.BrakingDistance);
        w.Write(state.Nodes.Length);
        foreach (var node in state.Nodes)
        {
            w.Write(node.Position);
            w.Write(node.Kind);
        }
    }

    private static NodeRunner.Data.Trains.TrainTrackState? ReadState(EditReader r)
    {
        if (!r.ReadBool())
            return null;
        bool pingPong = r.ReadBool(), stops = r.ReadBool(), multiplayerStops = r.ReadBool();
        float speed = r.ReadFloat(), braking = r.ReadFloat();
        int count = r.ReadInt();
        if (count < 0 || count > 1_000_000)
            throw new InvalidDataException("Train track too long.");
        var nodes = new NodeRunner.Data.Trains.TrainTrackNode[count];
        for (int i = 0; i < count; i++)
            nodes[i] = new NodeRunner.Data.Trains.TrainTrackNode(r.ReadVector3(), r.ReadInt());
        return new NodeRunner.Data.Trains.TrainTrackState(pingPong, stops, multiplayerStops, speed, braking, nodes);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        int track = r.ReadInt();
        var before = ReadState(r);
        var after = ReadState(r);
        var edits = r.Context.Trains ?? throw new InvalidOperationException("No train edits here.");
        var edit = new TrainTrackEdit(edits, track, before, after, description);
        edit.Redo();
        return edit;
    }
}

internal sealed class AudioItemCodec : EditCodec<AudioItemEdit>
{
    public override string Tag => "audio-item";

    protected override void Write(AudioItemEdit edit, EditWriter w)
    {
        w.Write((byte)edit.Item.Kind);
        w.Write(edit.Item.Name);
        WriteState(edit.Before, w);
        WriteState(edit.After, w);
    }

    private static void WriteVolume(NodeRunner.Data.Audio.AudioZoneVolume v, EditWriter w)
    {
        w.Write(v.Centre);
        w.Write(v.Size);
        w.Write(v.RotationDegrees);
    }

    private static NodeRunner.Data.Audio.AudioZoneVolume ReadVolume(EditReader r) => new(r.ReadVector3(), r.ReadVector3(), r.ReadFloat());

    private static void WriteState(NodeRunner.Data.Audio.AudioState state, EditWriter w)
    {
        w.Write(state.Deleted);
        w.Write(state.Zone is not null);
        if (state.Zone is { } z)
        {
            w.Write(z.NameHash);
            w.Write(z.File);
            w.Write(z.Flags);
            w.Write((byte)z.Shape);
            WriteVolume(z.Activation, w);
            WriteVolume(z.Positioning, w);
            w.Write(z.BuiltUpFactor);
            w.Write(z.MinPedDensity);
            w.Write(z.MaxPedDensity);
            w.Write(z.WindSounds);
            w.Write(z.EnvironmentRule);
            w.Write(z.AudioScene);
            w.Write(z.PedWalla);
            w.Write(z.RulesToPlay);
            w.WriteList(z.Rules.ToList(), w.Write);
            w.WriteList(z.DirectionalAmbiences.ToList(), d =>
            {
                w.Write(d.Sound);
                w.Write(d.Volume);
            });
            w.WriteBytes(z.Raw);
        }
        w.Write(state.Emitter is not null);
        if (state.Emitter is { } e)
        {
            w.Write(e.NameHash);
            w.Write(e.File);
            w.Write(e.Flags);
            w.Write(e.ChildSound);
            w.Write(e.RadioStation);
            w.Write(e.Position);
            w.Write(e.MinDistance);
            w.Write(e.MaxDistance);
            w.Write(e.Volume);
            w.Write(e.Interior);
            w.Write(e.Room);
            w.Write(e.StartMinutes);
            w.Write(e.EndMinutes);
            w.WriteBytes(e.Raw);
        }
    }

    private static NodeRunner.Data.Audio.AudioState ReadState(EditReader r)
    {
        bool deleted = r.ReadBool();
        NodeRunner.Data.Audio.AmbientZone? zone = null;
        if (r.ReadBool())
        {
            uint name = r.ReadUInt();
            string file = r.ReadString();
            uint flags = r.ReadUInt();
            var shape = (NodeRunner.Data.Audio.AudioZoneShape)r.ReadByte();
            var activation = ReadVolume(r);
            var positioning = ReadVolume(r);
            float builtUp = r.ReadFloat(), minPed = r.ReadFloat(), maxPed = r.ReadFloat();
            uint wind = r.ReadUInt(), environment = r.ReadUInt(), scene = r.ReadUInt(), walla = r.ReadUInt();
            int rulesToPlay = r.ReadInt();
            var rules = r.ReadList(r.ReadUInt);
            var directional = r.ReadList(() => new NodeRunner.Data.Audio.DirectionalAmbience(r.ReadUInt(), r.ReadFloat()));
            zone = new NodeRunner.Data.Audio.AmbientZone(name, flags, shape, activation, positioning, builtUp, minPed, maxPed, wind,
                environment, scene, walla, rulesToPlay, rules, directional, file) { Raw = r.ReadBytes() };
        }
        NodeRunner.Data.Audio.StaticEmitter? emitter = null;
        if (r.ReadBool())
        {
            uint name = r.ReadUInt();
            string file = r.ReadString();
            uint flags = r.ReadUInt(), sound = r.ReadUInt(), radio = r.ReadUInt();
            var position = r.ReadVector3();
            float min = r.ReadFloat(), max = r.ReadFloat();
            int volume = r.ReadInt();
            uint interior = r.ReadUInt(), room = r.ReadUInt();
            int start = r.ReadInt(), end = r.ReadInt();
            emitter = new NodeRunner.Data.Audio.StaticEmitter(name, flags, sound, radio, position, min, max, volume, interior, room, start,
                end, file) { Raw = r.ReadBytes() };
        }
        return new NodeRunner.Data.Audio.AudioState(zone, emitter, deleted);
    }

    public override IEdit Apply(EditReader r, string description)
    {
        var kind = (NodeRunner.Data.Audio.AudioItemKind)r.ReadByte();
        var item = new NodeRunner.Data.Audio.AudioItemRef(kind, r.ReadUInt());
        var before = ReadState(r);
        var after = ReadState(r);
        var edits = r.Context.Audio ?? throw new InvalidOperationException("No audio edits here.");
        var edit = new AudioItemEdit(edits, item, before, after, description);
        edit.Redo();
        return edit;
    }
}
