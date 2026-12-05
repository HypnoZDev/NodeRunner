using NodeRunner.Editor;

namespace NodeRunner.Tests;

public class CodeWalkerProjectTests
{
    private const string ProjectXml = """
        <CodeWalkerProject>
          <Name>Terrasse</Name>
          <Version value="1" />
          <YmapFilenames>
            <Item>map1.ymap</Item>
            <Item>maps\sc1_18.ymap</Item>
            <Item>absent.ymap</Item>
          </YmapFilenames>
          <YtypFilenames />
          <YbnFilenames>
            <Item>other\sc1_18.ymap</Item>
          </YbnFilenames>
          <YndFilenames />
          <YnvFilenames />
          <TrainsFilenames>
            <Item>trains.xml</Item>
          </TrainsFilenames>
          <ScenarioFilenames />
          <AudioRelFilenames />
          <YdrFilenames>
            <Item>models\chair.ydr</Item>
            <Item>models\chair.ydr</Item>
          </YdrFilenames>
          <YddFilenames />
          <YftFilenames />
          <YtdFilenames />
        </CodeWalkerProject>
        """;

    [Fact]
    public void ListedFiles_AreFoundAndSorted()
    {
        string folder = Path.Combine(Path.GetTempPath(), "nr-cwproj-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (string file in new[] { "map1.ymap", @"maps\sc1_18.ymap", @"other\sc1_18.ymap", "trains.xml", @"models\chair.ydr" })
            {
                string path = Path.Combine(folder, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
            string projectFile = Path.Combine(folder, "terrasse.cwproj");
            File.WriteAllText(projectFile, ProjectXml);

            var project = CodeWalkerProject.Read(projectFile);
            Assert.Equal("Terrasse", project.Name);
            // The model listed twice counts once.
            Assert.Equal(6, project.Files.Count);
            CodeWalkerFileState State(string listed) => project.Files.Single(f => f.Listed == listed).State;
            Assert.Equal(CodeWalkerFileState.Editable, State("map1.ymap"));
            Assert.Equal(CodeWalkerFileState.Editable, State(@"maps\sc1_18.ymap"));
            Assert.Equal(CodeWalkerFileState.Missing, State("absent.ymap"));
            Assert.Equal(CodeWalkerFileState.SameName, State(@"other\sc1_18.ymap"));
            Assert.Equal(CodeWalkerFileState.OutOfScope, State("trains.xml"));
            Assert.Equal(CodeWalkerFileState.CopiedAsIs, State(@"models\chair.ydr"));
            Assert.Equal(Path.Combine(folder, "maps", "sc1_18.ymap"), project.Files.Single(f => f.State == CodeWalkerFileState.SameName).KeptInstead);
            Assert.Equal(3, project.Taken.Count());
            Assert.Contains("absent.ymap", project.Report(s => s.ToString()));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void OtherXml_IsRefused()
    {
        string file = Path.Combine(Path.GetTempPath(), "nr-cwproj-" + Guid.NewGuid().ToString("N") + ".cwproj");
        try
        {
            File.WriteAllText(file, "<Something />");
            Assert.Throws<InvalidDataException>(() => CodeWalkerProject.Read(file));
            File.WriteAllText(file, "<CodeWalkerProject>");
            Assert.Throws<InvalidDataException>(() => CodeWalkerProject.Read(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
