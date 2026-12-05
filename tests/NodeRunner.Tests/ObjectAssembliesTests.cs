using System.Numerics;
using NodeRunner.Editor;

namespace NodeRunner.Tests;

public class ObjectAssembliesTests
{
    private static ObjectAssembly Terrace() => new("Terrasse : café", [
        new CopiedObject(0x11111111, new Vector3(0f, 0f, 0f), Quaternion.Identity, Vector3.One),
        new CopiedObject(0x22222222, new Vector3(0.8f, -0.25f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.2f), new Vector3(1f, 1f, 1.1f)),
    ], ["prop_table_01", "prop_chair_01a"]);

    [Fact]
    public void SavedAssembly_IsReadBackTheSame()
    {
        string folder = Path.Combine(Path.GetTempPath(), "nr-assemblies-" + Guid.NewGuid().ToString("N"));
        try
        {
            string file = ObjectAssemblies.Save(folder, Terrace());
            Assert.Equal("Terrasse _ café" + ObjectAssemblies.Extension, Path.GetFileName(file));

            var read = Assert.Single(ObjectAssemblies.ReadAll(folder));
            var expected = Terrace();
            Assert.Equal(expected.Name, read.Name);
            Assert.Equal(expected.ModelNames, read.ModelNames);
            Assert.Equal(expected.Objects.Count, read.Objects.Count);
            for (int i = 0; i < expected.Objects.Count; i++)
            {
                Assert.Equal(expected.Objects[i].ArchetypeHash, read.Objects[i].ArchetypeHash);
                Assert.True(Vector3.Distance(expected.Objects[i].Offset, read.Objects[i].Offset) < 1e-6f);
                Assert.True(Vector3.Distance(expected.Objects[i].Scale, read.Objects[i].Scale) < 1e-6f);
                Assert.True(MathF.Abs(Quaternion.Dot(expected.Objects[i].Orientation, read.Objects[i].Orientation)) > 0.99999f);
            }
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void DamagedFile_IsSkipped()
    {
        string folder = Path.Combine(Path.GetTempPath(), "nr-assemblies-" + Guid.NewGuid().ToString("N"));
        try
        {
            ObjectAssemblies.Save(folder, Terrace());
            File.WriteAllText(Path.Combine(folder, "abime" + ObjectAssemblies.Extension), "{ \"objects\": [ { \"hash\": 1 } ] }");
            File.WriteAllText(Path.Combine(folder, "coupe" + ObjectAssemblies.Extension), "{ \"name\": ");
            Assert.Single(ObjectAssemblies.ReadAll(folder));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }
}
