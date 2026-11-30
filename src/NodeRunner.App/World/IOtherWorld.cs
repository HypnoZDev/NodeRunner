using NodeRunner.Data.Hashing;
using NodeRunner.Data.Maps;
using NodeRunner.Data.Models;
using NodeRunner.Data.Textures;
using NodeRunner.Data.Water;

namespace NodeRunner.App.World;

// A game other than GTA V (GTA IV, the first trilogy), shown read only: its map in the form the 3D view draws, read on
// a worker thread.
internal interface IOtherWorld
{
    bool IsBusy { get; }

    // The game folder, null until a load starts.
    string? Folder { get; }

    string Status { get; }

    string? Error { get; }

    bool IsLoaded { get; }

    MapLibrary? Library { get; }

    ModelCatalog? Models { get; }

    TextureCatalog? Textures { get; }

    HashNames? Names { get; }

    IModelReader ModelReader { get; }

    // The Viewer's: every part of a model, where the map's leaves some out.
    IModelReader ViewerModelReader => ModelReader;

    ITextureReader TextureReader { get; }

    WaterMap? Water { get; }

    // Textures found by name alone (Red Dead Redemption's shared pool): their dictionary, by name hash.
    IReadOnlyDictionary<uint, string>? TexturePool => null;

    // Short name for messages ("GTA IV", "San Andreas").
    string GameName { get; }

    // Name of a placement file kind ("WPL", "IPL").
    string MapFileKind { get; }
}
