using System.Globalization;
using System.Numerics;
using System.Text;
using NodeRunner.Data.Collisions;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Paths;
using NodeRunner.Editor;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

public class OnlineEditTests
{
    private const uint InteriorHash = 0x500;
    private static readonly Quaternion Quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);

    internal sealed record World(MapLibrary Library, CollisionEdits Collisions, PathNetwork Paths, EditHistory History, NodeRunner.Data.Scenarios.ScenarioSet Scenarios)
    {
        public EditContext Context => new() { Library = Library, Collisions = Collisions, Paths = Paths, Scenarios = Scenarios };
        public MapData Map => Library.Maps[0];
        public MapEntity Instance(int i) => Map.Entities[4 + i];
    }

    private static MapEntity Def(uint hash, Vector3 position, int room) =>
        new() { ArchetypeHash = hash, Position = position, InteriorRoom = room, InteriorPortal = -1 };

    // A LOD with two buildings, a bench, two instances of an interior (objects, an entity set, two rooms, a portal),
    // two road nodes.
    internal static World Build(EditHistory? history = null)
    {
        var interior = new Archetype
        {
            NameHash = InteriorHash,
            Kind = ArchetypeKind.Interior,
            InteriorEntities = [Def(1, new(1, 0, 0), 1), Def(2, new(2, 0, 0), 1), Def(3, new(0, 3, 0), 0)],
            InteriorEntitySets = [new InteriorEntitySet(0xAA, [Def(4, new(0, 0, 1), 1)])],
            InteriorRooms =
            [
                new InteriorRoom(new Vector3(-100), new Vector3(100)) { Name = "limbo", SourceIndex = 0 },
                new InteriorRoom(new Vector3(-5, -5, 0), new Vector3(5, 5, 3)) { Name = "room", SourceIndex = 1 },
            ],
            InteriorPortals = [new InteriorPortal(1, 0, 0) { Corners = [new(5, 0, 0), new(5, 1, 0), new(5, 1, 2), new(5, 0, 2)], SourceIndex = 0 }],
        };
        var map = new MapData
        {
            NameHash = 0x10,
            Entities =
            [
                new MapEntity { ArchetypeHash = 0x20, Position = new(0, 0, 0), LodLevel = LodLevel.Lod, ChildCount = 2 },
                new MapEntity { ArchetypeHash = 0x21, Position = new(10, 0, 0), LodLevel = LodLevel.Hd, ParentIndex = 0 },
                new MapEntity { ArchetypeHash = 0x22, Position = new(20, 0, 0), LodLevel = LodLevel.Hd, ParentIndex = 0 },
                new MapEntity { ArchetypeHash = 0x23, Position = new(30, 5, 1), LodLevel = LodLevel.OrphanHd },
                new MapEntity { ArchetypeHash = InteriorHash, Position = new(100, 0, 0), StoredRotation = Quarter, IsInterior = true },
                new MapEntity { ArchetypeHash = InteriorHash, Position = new(0, 500, 10), IsInterior = true },
            ],
            CarGenerators = [new CarGenerator { Position = new(40, 0, 0), Orientation = new(0, 5), Width = 2.5f, SourceIndex = 0 }],
            TimecycleModifiers = [new TimecycleModifier { NameHash = 0x9CFCA62E, BoundsMin = new(-5, -5, 0), BoundsMax = new(5, 5, 4), Percentage = 100, Range = 2, EndHour = 23, SourceIndex = 0 }],
            DistantLights = [new DistantLodLight(new(1, 1, 1), 0xFF102030), new DistantLodLight(new(2, 2, 2), 0x80FFAA00)],
            LodLights = [new LodLight(new(0, 0, -1), 5f, 8f, 0x08F0003F, 0x11, 1, 2, 3), new LodLight(new(1, 0, 0), 6f, 4f, 0x04FFFFFF, 0x22, 4, 5, 6)],
        };
        var library = MapLibrary.Create([interior], (map, "test.ymap"));
        var paths = new PathNetwork();
        paths.SetArea(new PathNodeArea
        {
            AreaId = 5,
            Nodes =
            [
                new PathNode { Id = new(5, 0), Position = new(1, 2, 3) },
                new PathNode { Id = new(5, 1), Position = new(4, 5, 6), FirstLink = 0, LinkCount = 1 },
                new PathNode { Id = new(5, 2), Position = new(7, 8, 9), FirstLink = 1, LinkCount = 1 },
            ],
            Links = [new PathLink(new(5, 2), 0, 0, 0x20, 5), new PathLink(new(5, 1), 0, 0, 0x20, 5)],
            VehicleNodeCount = 3,
        }, "nodes5.ynd");
        var scenarios = new NodeRunner.Data.Scenarios.ScenarioSet();
        var region = new NodeRunner.Data.Scenarios.ScenarioRegion
        {
            Name = "test_region",
            OwnPointCount = 2,
            Points = [new NodeRunner.Data.Scenarios.ScenarioPoint { Position = new(1, 1, 1) }, new NodeRunner.Data.Scenarios.ScenarioPoint { Position = new(2, 2, 2) }],
        };
        foreach (var (point, i) in region.Points.Select((p, i) => (p, i)))
            (point.Region, point.Index) = (region, i);
        scenarios.Regions.Add(region);
        return new World(library, new CollisionEdits(), paths, history ?? new EditHistory(), scenarios);
    }

    // Everything an edit can change, in a fixed order, numbers written exactly.
    internal static string Snapshot(World w)
    {
        var text = new StringBuilder();
        static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
        static string V(Vector3 v) => $"{F(v.X)},{F(v.Y)},{F(v.Z)}";
        void Entity(MapEntity e) => text.Append(CultureInfo.InvariantCulture,
            $"  {e.ArchetypeHash:X} {V(e.Position)} {F(e.StoredRotation.X)},{F(e.StoredRotation.Y)},{F(e.StoredRotation.Z)},{F(e.StoredRotation.W)} {V(e.Scale)} del={e.IsDeleted} room={e.InteriorRoom} portal={e.InteriorPortal} guid={e.Guid}\n");

        foreach (var map in w.Library.Maps)
        {
            text.Append(CultureInfo.InvariantCulture, $"map {map.FilePath} {map.NameHash:X}\n");
            foreach (var e in map.Entities)
            {
                Entity(e);
                foreach (var inside in e.InteriorEntities)
                    Entity(inside);
                foreach (var set in e.EntitySets)
                {
                    text.Append(CultureInfo.InvariantCulture, $"  set {set.NameHash:X}\n");
                    foreach (var inside in set.Entities)
                        Entity(inside);
                }
            }
        }
        foreach (var zone in w.Library.Maps.SelectMany(m => m.TimecycleModifiers))
            text.Append(CultureInfo.InvariantCulture, $"zone {zone.NameHash:X} {V(zone.BoundsMin)} {V(zone.BoundsMax)} {F(zone.Percentage)} {F(zone.Range)} {zone.StartHour}-{zone.EndHour} del={zone.IsDeleted}\n");
        foreach (var spot in w.Library.Maps.SelectMany(m => m.CarGenerators))
            text.Append(CultureInfo.InvariantCulture, $"spot {V(spot.Position)} {F(spot.Orientation.X)},{F(spot.Orientation.Y)} {F(spot.Width)} {spot.CarModel:X} {spot.Flags:X} {spot.Color1} {spot.Color4} {spot.PopGroup:X} {spot.Livery} {spot.SourceIndex} del={spot.IsDeleted}\n");
        foreach (var m in w.Library.Maps)
        {
            for (int i = 0; i < m.DistantLights.Count; i++)
                text.Append(CultureInfo.InvariantCulture, $"light {m.FilePath} {V(m.DistantLights[i].Position)} {m.DistantLights[i].Rgbi:X} del={m.IsLightDeleted(i)}\n");
            for (int i = 0; i < m.LodLights.Count; i++)
            {
                var d = m.LodLights[i];
                text.Append(CultureInfo.InvariantCulture, $"details {m.FilePath} {V(d.Direction)} {F(d.Falloff)} {F(d.FalloffExponent)} {d.TimeAndStateFlags:X} {d.Hash:X} {d.ConeInnerAngle} {d.ConeOuterAngleOrCapExt} {d.CoronaIntensity} del={m.IsLightDeleted(i)} parent={m.ParentHash:X}\n");
            }
        }
        var archetype = w.Library.GetArchetype(InteriorHash)!;
        foreach (var room in archetype.InteriorRooms)
            text.Append(CultureInfo.InvariantCulture, $"room {room.Name} {V(room.BoundsMin)} {V(room.BoundsMax)} {room.Flags}\n");
        foreach (var portal in archetype.InteriorPortals)
            text.Append(CultureInfo.InvariantCulture, $"portal {portal.RoomFrom}-{portal.RoomTo} {string.Join(" ", portal.Corners.Select(V))} {portal.Opacity}\n");
        text.Append(CultureInfo.InvariantCulture, $"deleted {w.Library.DeletedCount}\n");
        text.Append(w.Collisions.ToJson()).Append('\n');
        foreach (var node in w.Paths.GetArea(5)!.Nodes)
            text.Append(CultureInfo.InvariantCulture, $"node {node.Id} {V(node.Position)} {node.Values} {node.FirstLink}+{node.LinkCount}\n");
        text.Append(string.Join(",", w.Paths.GetArea(5)!.Links)).Append('\n');
        foreach (var point in w.Scenarios.AllPoints)
            text.Append(CultureInfo.InvariantCulture, $"scenario {point.Index} {V(point.Position)} {F(point.Heading)} {point.Values}\n");
        return text.ToString();
    }

    [Fact]
    public void Every_kind_of_edit_is_replayed_identically_on_another_computer()
    {
        var codecs = EditCodecs.ForEditor();
        var a = Build();
        var b = Build();
        Assert.Equal(Snapshot(a), Snapshot(b));

        void Share(IEdit edit)
        {
            a.History.Add(edit);
            var message = codecs.Encode(edit, a.Library);
            var replayed = codecs.Apply(message, b.Context);
            Assert.Equal(edit.GetType(), replayed.GetType());
            Assert.Equal(edit.Description, replayed.Description);
            b.History.Add(replayed);
            Assert.Equal(Snapshot(a), Snapshot(b));
        }

        // Objects of the map: one moved, a group moved, objects added to the project's map then moved.
        var bench = a.Map.Entities[3];
        var before = Placement.Of(bench);
        var after = new Placement(new(31, 6, 2), Quarter, new(2, 2, 1));
        after.ApplyTo(bench);
        // Its map collision moved with it.
        var follow = new CollisionMoveEdit(a.Collisions, "Déplacer le banc", [("z.ybn", CollisionMove.Of([4, 5], Matrix4x4.CreateTranslation(1, 0, 0)))]);
        follow.Redo();
        Share(new PlacementEdit(bench, before, after, "Déplacer le banc") { Collision = follow });

        var group = new[] { a.Map.Entities[1], a.Map.Entities[2] };
        var groupBefore = group.Select(Placement.Of).ToList();
        var groupAfter = groupBefore.Select(p => GroupTransform.Move(p, new Vector3(0, 0, 3))).ToList();
        for (int i = 0; i < 2; i++)
            groupAfter[i].ApplyTo(group[i]);
        Share(new GroupPlacementEdit(group, groupBefore, groupAfter, "Déplacer 2 objets"));

        var props = a.Library.CreateCustomMap("projet_props.ymap");
        Share(AddEdit.Apply(a.Library, props,
            [Adding.NewEntity(0x30, null, new(1, 1, 1), Quarter), Adding.NewEntity(0x31, null, new(2, 2, 2), Quaternion.Identity)], "Ajouter"));
        var added = props.Entities[1];
        var addedBefore = Placement.Of(added);
        var addedAfter = addedBefore with { Position = new(9, 9, 9) };
        addedAfter.ApplyTo(added);
        Share(new PlacementEdit(added, addedBefore, addedAfter, "Déplacer l'ajout"));

        // Both buildings deleted: their LOD goes with them.
        Share(DeleteEdit.Apply(a.Library, DeletionPlan.For([a.Map.Entities[1], a.Map.Entities[2]]), "Supprimer"));

        // Interior: object added to every instance, one moved, entity sets made, renamed, filled, an object deleted.
        var instance = a.Instance(0);
        var placed = Adding.NewEntity(0x40, null, instance.Position + new Vector3(0, 1, 1), Quaternion.Identity);
        Share(InteriorAddEdit.Apply(a.Library, instance, [Adding.InteriorDefinition(placed, instance, 1)], "Ajouter dans l'intérieur"));

        var inside = a.Instance(1).InteriorEntities[0];
        var insideBefore = Placement.Of(inside);
        var insideAfter = insideBefore with { Position = inside.Position + new Vector3(0.5f, 0, 0) };
        insideAfter.ApplyTo(inside);
        Share(new PlacementEdit(inside, insideBefore, insideAfter, "Déplacer dans l'intérieur"));

        Share(EntitySetEdit.Create(a.Library, instance, 0xBB, "Créer un entity set"));
        Share(EntitySetEdit.Rename(a.Library, instance, 0, 0xCC, "Renommer"));
        Share(EntitySetMoveEdit.Apply(a.Library, [instance.InteriorEntities[1]], 1, "Ranger dans le set"));
        Share(EntitySetMoveEdit.Apply(a.Library, [instance.EntitySets[0].Entities[0]], -1, "Sortir du set"));
        Share(DeleteEdit.Apply(a.Library, DeletionPlan.For(a.Instance(1).InteriorEntities[2]), "Supprimer dans l'intérieur"));

        Share(EntityRoomEdit.Apply(a.Library, [instance.InteriorEntities[0]], [0], "Changer de salle"));

        // Rooms and portals.
        var room =a.Library.GetArchetype(InteriorHash)!.InteriorRooms[1];
        Share(RoomEdit.Apply(a.Library, instance, 1, room with { Name = "salon", BoundsMax = new(6, 6, 3), Flags = 0x40 }, "Salle"));
        var portal = a.Library.GetArchetype(InteriorHash)!.InteriorPortals[0];
        Share(PortalEdit.Apply(a.Library, instance, 0, portal with { Opacity = 50, Corners = [new(5, 0, 0), new(5, 2, 0), new(5, 2, 2), new(5, 0, 2)] }, "Portail"));
        Share(InteriorLayoutEdit.Apply(a.Library, instance,
            () => a.Library.AddRoom(InteriorHash, new InteriorRoom(new(-2, -2, 0), new(2, 2, 3)) { Name = "cuisine" }), "Ajouter une salle", isPortal: false, added: true));
        Share(InteriorLayoutEdit.Apply(a.Library, instance,
            () => a.Library.AddPortal(InteriorHash, new InteriorPortal(2, 1, 0) { Corners = [new(2, 0, 0), new(2, 1, 0), new(2, 1, 2), new(2, 0, 2)] }), "Ajouter un portail", isPortal: true, added: true));
        Share(InteriorLayoutEdit.Apply(a.Library, instance,
            () => { a.Library.RemovePortal(InteriorHash, 0); return 0; }, "Supprimer un portail", isPortal: true, added: false));
        Share(InteriorLayoutEdit.Apply(a.Library, instance,
            () => { a.Library.RemoveRoom(InteriorHash, 1); return 1; }, "Supprimer une salle", isPortal: false, added: false));

        // Changes of another project taken in, collision, road node.
        var plan = new MergePlan();
        plan.Moves.Add((a.Map.Entities[3], new Placement(new(40, 0, 0), Quaternion.Identity, Vector3.One)));
        plan.Deletions.Add(props.Entities[0]);
        Share(MergeEdit.Apply(a.Library, plan, props, [Adding.NewEntity(0x50, null, new(7, 7, 7), Quaternion.Identity)], "Reprendre"));
        // A conflict settled by bringing back an object deleted here.
        a.Library.SetDeleted([a.Map.Entities[2]], true);
        b.Library.SetDeleted([b.Map.Entities[2]], true);
        var resolved = new MergePlan();
        resolved.Restorations.Add(a.Map.Entities[2]);
        resolved.Moves.Add((a.Map.Entities[2], new Placement(new(41, 1, 0), Quaternion.Identity, Vector3.One)));
        Share(MergeEdit.Apply(a.Library, resolved, null, [], "Reprendre avec choix"));

        Share(Apply(CollisionEdit.Remove(a.Collisions, [new("x.ybn", 3), new("x.ybn", 4)])));
        Share(Apply(CollisionEdit.SetMaterial(a.Collisions, [new("y.ybn", 1)], 7, "herbe")));
        var flagsEdit = CollisionFlagsEdit.Switch(a.Collisions, [(new("y.ybn", 1), CollisionFlags.NotClimbable, CollisionFlags.NotClimbable),
            (new("y.ybn", 2), (ushort)0, (ushort)0)], CollisionFlags.ShootThrough, true, "on tire à travers");
        flagsEdit.Redo();
        Share(flagsEdit);
        var addEdit = new CollisionAddEdit(a.Collisions, "ajouter un triangle de collision", "y.ybn",
            [CollisionTriangle.Of(new(1, 2, 3), new(4, 5, 6), new(7, 8, 10), 9, CollisionFlags.NoDecal)]);
        addEdit.Redo();
        Share(addEdit);
        var shapesEdit = new CollisionAddEdit(a.Collisions, "ajouter une capsule de collision", "y.ybn",
            [CollisionTriangle.Capsule(new(1, 2, 3), new(1, 2, 6), 0.4f, 9, 0), CollisionTriangle.Box(new(5, 5, 5), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 3, 0)]);
        shapesEdit.Redo();
        Share(shapesEdit);
        var createEdit = new CollisionAddEdit(a.Collisions, "ajouter une boîte de collision", @"noderunner_project.rpf	est_col_01.ybn",
            [CollisionTriangle.Box(new(9, 9, 1), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 3, 0)]) { Creates = true };
        createEdit.Redo();
        Share(createEdit);
        var collisionMove = new CollisionMoveEdit(a.Collisions, "déplacer des surfaces de collision",
            [("y.ybn", CollisionMove.Of([1, 2], Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateTranslation(1, 2, 3)))]);
        collisionMove.Redo();
        Share(collisionMove);
        var cornerMove = new CollisionMoveEdit(a.Collisions, "déplacer un coin de collision",
            [("y.ybn", CollisionMove.OfCorner(2, 1, Matrix4x4.CreateTranslation(0, 0, 1)))]);
        cornerMove.Redo();
        Share(cornerMove);

        var node = a.Paths.GetNode(new(5, 1))!;
        var nodeBefore = node.Position;
        a.Paths.MoveNode(node, new Vector3(8, 8, 8));
        Share(new PathNodeMoveEdit(a.Paths, node, nodeBefore, node.Position, "Déplacer un nœud"));
        var valuesBefore = node.Values;
        a.Paths.SetValues(node, valuesBefore.WithSpeed(3).WithDensity(9).WithSpecial(PathNodeSpecialType.StopSign).With(PathNodeFlag.Tunnel, true));
        Share(new PathNodeValuesEdit(a.Paths, node, valuesBefore, node.Values, "Modifier un nœud"));
        PathNode[] nodeGroup = [node, a.Paths.GetNode(new(5, 2))!];
        var nodesBefore = nodeGroup.Select(n => n.Position).ToArray();
        foreach (var n in nodeGroup)
            a.Paths.MoveNode(n, n.Position + new Vector3(1, 2, 0));
        Share(new PathNodeGroupMoveEdit(a.Paths, nodeGroup, nodesBefore, [.. nodeGroup.Select(n => n.Position)], "Déplacer des nœuds"));
        var nodesValues = nodeGroup.Select(n => n.Values).ToArray();
        foreach (var n in nodeGroup)
            a.Paths.SetValues(n, n.Values.WithSpeed(1).With(PathNodeFlag.OffRoad, true));
        Share(new PathNodeGroupValuesEdit(a.Paths, nodeGroup, nodesValues, [.. nodeGroup.Select(n => n.Values)], "Modifier des nœuds"));
        Share(PathNodeDeleteEdit.Apply(a.Paths, a.Paths.GetNode(new(5, 0))!, "Supprimer un nœud")!);
        Share(PathLinkDeleteEdit.Apply(a.Paths, node, a.Paths.GetNode(new(5, 1))!, "Supprimer un lien")!);
        // Area 5 spans x -5632 to -5120, y -8192 to -7680.
        var addedNode = PathNodeAddEdit.Apply(a.Paths, new Vector3(-5400, -8000, 4), false, node.Values, 0x55, node, 2, 1, "Ajouter un nœud")!;
        Share(addedNode);
        Share(PathLinkAddEdit.Apply(a.Paths, node, a.Paths.GetNode(new(5, 1))!, 1, 1, "Relier deux nœuds")!);
        Share(PathLinkLanesEdit.Apply(a.Paths, node, a.Paths.GetNode(new(5, 1))!, 3, 2, "Voies d'un lien")!);
        Share(PathNodeGroupDeleteEdit.Apply(a.Paths, [node, addedNode.Node], "Supprimer des nœuds")!);
        var scenario = a.Scenarios.Regions[0].Points[1];
        var scenarioBefore = scenario.Values;
        a.Scenarios.SetValues(scenario, scenarioBefore with { Position = new(3, 4, 5), Heading = 1.5f, TypeHash = 0x1234, Probability = 50, StartHour = 6, EndHour = 22, Availability = 2, Radius = 4, TimeTillPedLeaves = 9, Flags = 0x81 });
        Share(new ScenarioEdit(a.Scenarios, scenario, scenarioBefore, scenario.Values, "Modifier un point de scénario"));
        var scenarioRegion = a.Scenarios.Regions[0];
        Share(ScenarioAddEdit.Apply(a.Scenarios, scenarioRegion, scenario.Values with { Position = new(9, 9, 9) }, scenarioRegion.Points[0], "Ajouter un point de scénario"));
        Share(ScenarioDeleteEdit.Apply(a.Scenarios, scenarioRegion.Points[0], "Supprimer un point de scénario")!);

        // A parking spot moved, turned and given a model.
        var spotBefore = a.Map.CarGenerators[0];
        var spotAfter = spotBefore with { Position = new(41, 2, 0.5f), Orientation = new(-4, 0), Width = 3f, CarModel = 0xB779A091, Flags = 0x1, Color1 = 5, Color4 = 7, PopGroup = 0x99, Livery = 2 };
        a.Map.SetCarGenerator(0, spotAfter);
        Share(new CarGeneratorEdit(a.Map, 0, spotBefore, spotAfter, "Modifier la place"));

        // A timecycle zone moved and changed.
        var zoneBefore = a.Map.TimecycleModifiers[0];
        var zoneAfter = zoneBefore with { NameHash = 0x431ED452, BoundsMin = new(1, 2, 3), BoundsMax = new(9, 8, 7), Percentage = 30, Range = 4, StartHour = 6, EndHour = 20 };
        a.Map.SetTimecycleModifier(0, zoneAfter);
        Share(new TimecycleEdit(a.Map, 0, zoneBefore, zoneAfter, "Modifier la zone"));

        // A parking spot added to the project's map, the map file's one deleted.
        var projectMap = a.Library.FindCustomMap("proj_props.ymap") ?? a.Library.CreateCustomMap("proj_props.ymap");
        Share(CarGeneratorAddEdit.Apply(projectMap, new CarGenerator { Position = new(9, 8, 7), Orientation = new(0, 5), Width = 3f, Flags = 0xE60, CarModel = 0x55 }, "Ajouter une place"));
        Share(CarGeneratorDeleteEdit.Apply(a.Map, 0, "Supprimer la place"));

        // A timecycle zone added to the project's map, the map file's one deleted.
        Share(TimecycleAddEdit.Apply(projectMap, new TimecycleModifier { NameHash = 0x77, BoundsMin = new(1, 1, 1), BoundsMax = new(3, 3, 3), Percentage = 80, Range = 2, EndHour = 23 }, "Ajouter une zone"));
        Share(TimecycleDeleteEdit.Apply(a.Map, 0, "Supprimer la zone"));

        // A distant light moved, recoloured, its details changed.
        var lightBefore = LodLightValues.Of(a.Map, a.Map, 1);
        var lightAfter = new LodLightValues(new DistantLodLight(new(3, 4, 5), DistantLodLight.Pack(10, 20, 30, 40)),
            lightBefore.Details!.Value.WithType(LodLightType.Capsule).WithHourMask(LodLight.HourRange(19, 7)) with { Falloff = 9.5f, CoronaIntensity = 99 });
        lightAfter.ApplyTo(a.Map, a.Map, 1);
        Share(new LodLightEdit(a.Map, a.Map, 1, lightBefore, lightAfter, "Modifier la lumière"));

        // A light added to the project's light files (made on the other computer by the edit), the map file's first deleted.
        var projectDistant = a.Library.CreateCustomMap("proj_distlodlights.ymap");
        var projectLod = a.Library.CreateCustomMap("proj_lodlights.ymap");
        projectLod.ParentHash = projectDistant.NameHash;
        Share(LodLightAddEdit.Apply(projectDistant, projectLod, new DistantLodLight(new(6, 6, 9), 0xAAFF9D66),
            new LodLight(new(0, 0, -1), 10f, 64f, 0x08F0003F, 0x1234, 14, 85, 7), "Ajouter une lumière"));
        Share(LodLightDeleteEdit.Apply(a.Map, a.Map, 0, "Supprimer la lumière"));

        // Undone and redone the same way on both computers.
        while (a.History.CanUndo)
        {
            a.History.Undo();
            b.History.Undo();
            Assert.Equal(Snapshot(a), Snapshot(b));
        }
        while (a.History.CanRedo)
        {
            a.History.Redo();
            b.History.Redo();
            Assert.Equal(Snapshot(a), Snapshot(b));
        }
    }

    private static CollisionEdit Apply(CollisionEdit edit)
    {
        edit.Redo();
        return edit;
    }

    [Fact]
    public void Every_editor_edit_has_a_codec()
    {
        // A new kind of edit needs its codec (EditCodecs.ForEditor) to be shared in an online session.
        Assert.Empty(EditCodecs.ForEditor().Missing(typeof(IEdit).Assembly).Select(t => t.Name));
    }

    // Same check on the source of every project (the application's own edits, e.g. occluders, are not reachable by
    // reflection from here): each class implementing IEdit has an EditCodec<ThatClass>, or is marked [LocalEdit].
    [Fact]
    public void Every_edit_of_the_application_has_a_codec()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NodeRunner.sln")))
            dir = dir.Parent;
        var sources = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText).ToList();
        string all = string.Join("\n", sources);
        var edits = sources.SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s,
                @"(\[LocalEdit[^\]]*\]\s*)?(?:public|internal)\s+sealed\s+class\s+(\w+)[^{;]*?:[^{;]*IEdit"))
            .Where(m => !m.Groups[1].Success)
            .Select(m => m.Groups[2].Value)
            .ToList();
        Assert.Contains("OccluderBoxEdit", edits);
        Assert.Contains("PlacementEdit", edits);
        Assert.DoesNotContain(edits, e => !all.Contains($"Codec<{e}>", StringComparison.Ordinal));
    }

    [Fact]
    public void A_message_from_a_different_map_is_refused()
    {
        var codecs = EditCodecs.ForEditor();
        var a = Build();
        var bench = a.Map.Entities[3];
        var before = Placement.Of(bench);
        var message = codecs.Encode(new PlacementEdit(bench, before, before with { Position = Vector3.One }, "Déplacer"), a.Library);

        var other = new MapLibrary();
        Assert.Throws<InvalidDataException>(() => codecs.Apply(message, new EditContext { Library = other }));
        Assert.Throws<InvalidDataException>(() => codecs.Apply([1, (byte)'?', 0], new EditContext { Library = other }));
    }

    [Fact]
    public void Signature_depends_on_the_kinds_of_edits()
    {
        var editor = EditCodecs.ForEditor();
        Assert.Equal(editor.Signature, EditCodecs.ForEditor().Signature);
        Assert.Equal(16, editor.Signature.Length);
    }
}
