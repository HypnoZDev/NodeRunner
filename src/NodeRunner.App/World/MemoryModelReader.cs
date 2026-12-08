using NodeRunner.Data.Models;
using NodeRunner.Data.Native.Models;
using NodeRunner.Data.Native.Resources;

namespace NodeRunner.App.World;

// Reads one model file kept in memory (a prop being made, not written yet); no other file.
internal sealed class MemoryModelReader(string path, byte[] file) : IModelReader
{
    public IReadOnlyDictionary<uint, ModelData> ReadModels(string file)
    {
        if (!string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
            return new Dictionary<uint, ModelData>();
        var (header, content) = ResourceFile.Read(_file);
        return DrawableReader.Read(content, header, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path));
    }

    private readonly byte[] _file = file;
}
