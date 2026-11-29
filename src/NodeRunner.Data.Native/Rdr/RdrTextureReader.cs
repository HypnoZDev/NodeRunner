using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Native.Rdr;

// Texture dictionaries (".wtd") of a Red Dead Redemption installation: the GTA IV dictionary, with the texture fields
// of Red Dead Redemption.
public sealed class RdrTextureReader(RdrFileSystem files) : ITextureReader
{
    public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path)
    {
        if (files.ReadResource(path) is not { } resource)
            return new Dictionary<uint, TextureData>();
        try
        {
            return Gta4Textures.ReadDictionary(new Gta4Drawables.Resource(resource.Data, resource.SystemSize), 0,
                TextureFields.Rdr);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException($"{path} : textures illisibles ({ex.Message})", ex);
        }
    }
}
