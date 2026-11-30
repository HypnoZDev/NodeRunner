using NodeRunner.Data.FileSystem;
using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Editor;
using static NodeRunner.Editor.EntityDependencies;

namespace NodeRunner.Tests;

public class EntityDependenciesTests
{
    private static readonly string Project = GameContent.LooseFilesRoot + @"\stream\";
    private const string Game = @"x64i.rpf\levels\gta5\props\prop_chair.ydr";

    private static Archetype Type(string name, string? textures = null, ArchetypeKind kind = ArchetypeKind.Base) => new()
    {
        NameHash = Joaat.Hash(name),
        AssetNameHash = Joaat.Hash(name),
        TextureDictionaryHash = textures is null ? 0 : Joaat.Hash(textures),
        Kind = kind,
    };

    private static Link Of(List<Link> links, Role role) => links.Single(l => l.Role == role);

    [Fact]
    public void A_game_prop_needs_nothing_from_the_project()
    {
        var links = Build(new Input(Project + "terrace.ymap", true, @"x64i.rpf\props.ytyp", Type("prop_chair", "prop_chair_txd"), Game,
            @"x64i.rpf\prop_chair_txd.ytd", false));
        Assert.False(HasProblem(links));
        Assert.Equal(Source.Game, Of(links, Role.Model).Source);
        Assert.DoesNotContain(links, l => l.Role == Role.TypeRequest);
    }

    [Fact]
    public void A_missing_model_is_an_error_and_its_textures_are_not_checked()
    {
        var links = Build(new Input(Project + "terrace.ymap", true, Project + "custom.ytyp", Type("chair_custom", "chair_custom_txd"), null, null, false));
        Assert.Equal(Status.Error, Of(links, Role.Model).Status);
        Assert.Equal(Status.Skipped, Of(links, Role.Textures).Status);
        // The project's type file is declared by the export.
        Assert.Equal(Status.Ok, Of(links, Role.TypeRequest).Status);
    }

    [Fact]
    public void An_unknown_type_stops_the_chain()
    {
        var links = Build(new Input(Project + "terrace.ymap", true, null, null, null, null, false));
        Assert.Equal(Status.Error, Of(links, Role.Archetype).Status);
        Assert.All(links.Where(l => l.Role is Role.Model or Role.Textures), l => Assert.Equal(Status.Skipped, l.Status));
    }

    [Fact]
    public void Textures_named_like_the_model_are_inside_it_and_others_are_missing()
    {
        var inside = Build(new Input(null, true, Project + "a.ytyp", Type("chair_custom", "chair_custom"), Project + "chair_custom.ydr", null, false));
        Assert.Equal(Source.InModel, Of(inside, Role.Textures).Source);
        Assert.False(HasProblem(inside));

        var missing = Build(new Input(null, true, Project + "a.ytyp", Type("chair_custom", "chairs_txd"), Project + "chair_custom.ydr", null, false));
        Assert.Equal(Status.Warning, Of(missing, Role.Textures).Status);
    }

    [Fact]
    public void What_the_game_lacks_itself_is_not_the_mappers_problem()
    {
        // A game model whose dictionary is not found by its name (LOD, emissive models).
        var gameModel = Build(new Input(Project + "terrace.ymap", true, @"x64i.rpf\a.ytyp", Type("ch2_lod", "ch2_txd"), Game, null, false));
        Assert.False(HasProblem(gameModel));

        // Placed by a map of the game itself, with a type that no .ytyp defines (scripted destruction).
        var scripted = Build(new Input(@"x64i.rpf\levels\des.ymap", false, null, null, null, null, false));
        Assert.False(HasProblem(scripted));
        Assert.Equal(Status.Info, Of(scripted, Role.Archetype).Status);
    }

    [Fact]
    public void An_interior_of_the_project_only_mentions_the_proxy_order()
    {
        var links = Build(new Input(Project + "shop.ymap", true, Project + "shop.ytyp", Type("shop_milo", kind: ArchetypeKind.Interior), null, null, false));
        Assert.DoesNotContain(links, l => l.Role == Role.Model);
        Assert.Equal(Status.Info, Of(links, Role.ProxyOrder).Status);
        Assert.False(HasProblem(links));
    }
}
