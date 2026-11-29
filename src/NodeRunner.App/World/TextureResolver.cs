using NodeRunner.Data.Hashing;
using NodeRunner.Data.Models;
using NodeRunner.Data.Textures;

namespace NodeRunner.App.World;

// Identifies a texture: the file it comes from (.ytd, or the model file for embedded ones) and its name.
internal readonly record struct TextureKey(string Source, uint NameHash);

// Data is null when the texture was already on the GPU (its dictionary was not read again).
internal sealed record ResolvedTexture(TextureKey Key, TextureData? Data);

// Finds the colour texture of each mesh of a model, as the game does: first in the model file itself, then in the
// archetype's texture dictionary (.ytd), then in its parent dictionaries, then (pool) in the dictionary given for its
// name. Can be used by several threads at once.
internal sealed class TextureResolver(TextureCatalog catalog, ITextureReader reader, IReadOnlyDictionary<uint, string>? pool = null)
{
    private readonly RecentFileCache<IReadOnlyDictionary<uint, TextureData>> _recentFiles = new(32);

    // The textures of each mesh of model (same order; for each mesh, same order as TextureNames), null when it has
    // none or it was not found. namedDictionaries: dictionaries holding one texture each, named after it (story
    // characters' parts), only opened for that texture.
    public ResolvedTexture?[][] Resolve(ModelLocation location, ModelData model, List<string> errors, IReadOnlyList<string>? fallbackDictionaries = null,
        Func<TextureKey, bool>? isOnGpu = null, IReadOnlyList<string>? namedDictionaries = null, bool surfaces = false)
    {
        var result = new ResolvedTexture?[model.Meshes.Count][];
        List<string>? chain = null;
        var named = namedDictionaries?.GroupBy(p => Joaat.Hash(Path.GetFileNameWithoutExtension(p).ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.First());
        // Names searched in vain, not searched again for the next meshes.
        var missing = new HashSet<uint>();
        for (int i = 0; i < result.Length; i++)
        {
            var names = surfaces ? model.Meshes[i].TextureNamesWithSurface : model.Meshes[i].TextureNames;
            result[i] = new ResolvedTexture?[names.Count];
            for (int t = 0; t < names.Count; t++)
            {
                if (names[t] is not { } text)
                    continue;
                uint name = Joaat.Hash(text);
                if (model.EmbeddedTextures.TryGetValue(name, out var embedded))
                {
                    result[i][t] = new ResolvedTexture(new TextureKey(location.Path, name), embedded);
                    continue;
                }

                if (missing.Contains(name))
                    continue;
                chain ??= [.. catalog.GetSearchChain(location.TextureDictionaryHash), .. fallbackDictionaries ?? []];
                IEnumerable<string> paths = named?.GetValueOrDefault(name) is { } own ? [own, .. chain] : chain;
                if (pool?.GetValueOrDefault(name) is { } pooled)
                    paths = paths.Append(pooled);
                foreach (var path in paths)
                {
                    var key = new TextureKey(path, name);
                    if (isOnGpu?.Invoke(key) == true)
                    {
                        result[i][t] = new ResolvedTexture(key, null);
                        break;
                    }
                    if (Read(path, errors).TryGetValue(name, out var texture))
                    {
                        result[i][t] = new ResolvedTexture(key, texture);
                        break;
                    }
                }
                if (result[i][t] is null)
                    missing.Add(name);
            }
        }
        return result;
    }

    private IReadOnlyDictionary<uint, TextureData> Read(string path, List<string> errors)
    {
        string? error = null;
        var textures = _recentFiles.Get(path, p =>
        {
            try
            {
                return reader.ReadTextures(p);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Any error: the models using this dictionary are still shown, without its textures.
                error = $"{Path.GetFileName(p)} : {ex.Message}";
                if (ex is not (InvalidDataException or IOException))
                    Diagnostics.ErrorLog.Add(L($"Textures {Path.GetFileName(p)}"), ex);
                return new Dictionary<uint, TextureData>(); // Remembered so it is not read again.
            }
        });
        if (error is not null)
            errors.Add(error);
        return textures;
    }
}
