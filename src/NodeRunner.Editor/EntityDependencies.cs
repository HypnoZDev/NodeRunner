using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Maps;

namespace NodeRunner.Editor;

// The files one placed object needs to show in game, link by link: the map placing it, its type (.ytyp), its model,
// its textures, and for a type of the project the manifest lines the export writes. Reads only.
public static class EntityDependencies
{
    public enum Role { Placement, Archetype, Model, Textures, TypeRequest, ProxyOrder }

    // Where a file comes from: the game, the open project, the prop library, or nowhere.
    public enum Source { Game, Project, Library, Missing, InModel, NotNeeded }

    // Skipped: not checked because a link before it is missing.
    public enum Status { Ok, Error, Warning, Info, Skipped }

    public sealed record Link(Role Role, string? File, Source Source, Status Status);

    // MapFile / ArchetypeFile / ModelFile / TextureFile: paths as the game file system names them, null when not found.
    // PlacedByProject: the map is one of the project's (added, saved or changed), not the game's as it ships.
    // ProxyOrderDeclared: the project's resource declares an INTERIOR_PROXY_ORDER_FILE.
    public sealed record Input(string? MapFile, bool PlacedByProject, string? ArchetypeFile, Archetype? Archetype, string? ModelFile, string? TextureFile,
        bool ProxyOrderDeclared);

    public static Source SourceOf(string? path) =>
        path is null ? Source.Missing
        : GameContent.IsLibraryFile(path) ? Source.Library
        : GameContent.IsLooseFile(path) ? Source.Project
        : Source.Game;

    public static List<Link> Build(Input input)
    {
        var mapSource = input.PlacedByProject ? Source.Project : Source.Game;
        var links = Chain(input, mapSource);
        // Placed by the game's own maps (scripted destruction, test leftovers...): the same in the original game, not the
        // mapper's to fix.
        if (mapSource == Source.Game)
            links = links.Select(l => l.Status is Status.Error or Status.Warning ? l with { Status = Status.Info } : l).ToList();
        return links;
    }

    private static List<Link> Chain(Input input, Source mapSource)
    {
        var links = new List<Link>();
        links.Add(new Link(Role.Placement, input.MapFile, mapSource, Status.Ok));

        if (input.Archetype is not { } archetype)
        {
            links.Add(new Link(Role.Archetype, null, Source.Missing, Status.Error));
            links.Add(new Link(Role.Model, null, Source.Missing, Status.Skipped));
            links.Add(new Link(Role.Textures, null, Source.Missing, Status.Skipped));
            return links;
        }
        var typeSource = SourceOf(input.ArchetypeFile);
        links.Add(new Link(Role.Archetype, input.ArchetypeFile, typeSource, Status.Ok));

        bool interior = archetype.Kind == ArchetypeKind.Interior;
        if (!interior)
        {
            var modelSource = SourceOf(input.ModelFile);
            links.Add(new Link(Role.Model, input.ModelFile, modelSource, modelSource == Source.Missing ? Status.Error : Status.Ok));
            if (modelSource == Source.Missing)
                links.Add(new Link(Role.Textures, null, Source.Missing, Status.Skipped));
            else
                links.Add(Textures(archetype, input.TextureFile, modelSource));
        }

        // The export declares every type file of its own (DLC_ITYP_REQUEST); the game's are loaded by the game.
        if (typeSource is Source.Project or Source.Library)
        {
            links.Add(new Link(Role.TypeRequest, input.ArchetypeFile, typeSource, Status.Ok));
            if (interior)
                links.Add(new Link(Role.ProxyOrder, null, input.ProxyOrderDeclared ? Source.Project : Source.NotNeeded,
                    input.ProxyOrderDeclared ? Status.Ok : Status.Info));
        }
        return links;
    }

    // No dictionary, or one named like the type or its model: the textures are inside the model (Sollumz does it by default).
    // A model of the game whose dictionary is not found by its name: the game's own business (LOD and emissive models of
    // the map name dictionaries that do not exist).
    private static Link Textures(Archetype archetype, string? textureFile, Source modelSource)
    {
        uint dictionary = archetype.TextureDictionaryHash;
        if (dictionary == 0)
            return new Link(Role.Textures, null, Source.NotNeeded, Status.Ok);
        if (textureFile is not null)
            return new Link(Role.Textures, textureFile, SourceOf(textureFile), Status.Ok);
        if (dictionary == archetype.NameHash || dictionary == archetype.AssetNameHash)
            return new Link(Role.Textures, null, Source.InModel, Status.Ok);
        if (modelSource == Source.Game)
            return new Link(Role.Textures, null, Source.Game, Status.Ok);
        return new Link(Role.Textures, null, Source.Missing, Status.Warning);
    }

    public static bool HasProblem(IEnumerable<Link> links) => links.Any(l => l.Status is Status.Error or Status.Warning);
}
