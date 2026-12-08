using NodeRunner.App.World;
using NodeRunner.Editor;

namespace NodeRunner.App;

internal sealed partial class MainForm
{
    // Writes the plaque's files (its model already made) in a temporary folder, then adds them to the prop library as a
    // pack of its name (which reloads the map so that it can be placed).
    private void CreateImageProp(ImageProp.Options options, byte[] model)
    {
        string folder = Path.Combine(Path.GetTempPath(), "NodeRunner", "props", options.Name);
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            ImagePropMaker.Write(model, options, folder, MetaSchema());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(this, L($"Le prop n'a pas pu être créé :\n{ex.Message}"), L("Prop depuis une image"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        AddLibraryPack(folder);
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a temporary folder left behind.
        }
    }
}
