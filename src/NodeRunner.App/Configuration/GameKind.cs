namespace NodeRunner.App.Configuration;

// The game NodeRunner works on in this session.
public enum GameKind
{
    Gta5,

    Gta4,

    Gta3,

    ViceCity,

    SanAndreas,

    RedDead,

    Manhunt2,
}

public static class GameKinds
{
    // The game of the first trilogy, null for GTA IV and GTA V.
    public static NodeRunner.Data.Installation.ClassicGame? Classic(this GameKind game) => game switch
    {
        GameKind.Gta3 => NodeRunner.Data.Installation.ClassicGame.Gta3,
        GameKind.ViceCity => NodeRunner.Data.Installation.ClassicGame.ViceCity,
        GameKind.SanAndreas => NodeRunner.Data.Installation.ClassicGame.SanAndreas,
        _ => null,
    };

    public static OwnedGame Owned(this GameKind game) => game switch
    {
        GameKind.Gta5 => OwnedGame.Gta5,
        GameKind.Gta4 => OwnedGame.Gta4,
        GameKind.RedDead => OwnedGame.RedDead,
        GameKind.Manhunt2 => OwnedGame.Manhunt2,
        _ => OwnedGame.Trilogy,
    };

    public static GameKind Kind(this NodeRunner.Data.Installation.ClassicGame game) => game switch
    {
        NodeRunner.Data.Installation.ClassicGame.Gta3 => GameKind.Gta3,
        NodeRunner.Data.Installation.ClassicGame.ViceCity => GameKind.ViceCity,
        _ => GameKind.SanAndreas,
    };
}

// A game the user says they own, as listed on the first start-up and in Settings > Folders (the trilogy is one entry).
public enum OwnedGame
{
    Gta5,

    Gta4,

    Trilogy,

    RedDead,

    Manhunt2,
}
