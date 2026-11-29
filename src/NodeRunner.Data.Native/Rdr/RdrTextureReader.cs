using NodeRunner.Data.Native.Gta4;
using NodeRunner.Data.Textures;

namespace NodeRunner.Data.Native.Rdr;

// Texture dictionaries of a Red Dead Redemption installation: ".wtd" files (the GTA IV dictionary, with the texture
// fields of Red Dead Redemption) and the dictionary of a ".wvd" file (a place's shared textures).
public sealed class RdrTextureReader(RdrFileSystem files) : ITextureReader
{
    public IReadOnlyDictionary<uint, TextureData> ReadTextures(string path)
    {
        if (files.ReadResource(path) is not { } resource)
            return new Dictionary<uint, TextureData>();
        try
        {
            var res = new Gta4Drawables.Resource(resource.Data, resource.SystemSize);
            return path.EndsWith(".wvd", StringComparison.OrdinalIgnoreCase)
                ? RdrDrawables.ReadDictionaryTextures(res)
                : Gta4Textures.ReadDictionary(res, 0, TextureFields.Rdr);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException($"{path} : textures illisibles ({ex.Message})", ex);
        }
    }
}
