using Microsoft.Extensions.Configuration;

namespace NodeGraph.Runtime.Tests;

public class LegacyNamesTests
{
    [Fact]
    public void Settings_under_the_old_name_are_read_as_NodeGraph_settings()
    {
        var given = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Nodecraft:DataPath"] = "/data",
            ["Nodecraft:Listeners:cortex.results:Enabled"] = "true",
            ["NodeGraph:PluginsPath"] = "/plugins",
        }).Build();

        var legacy = LegacyNames.Settings(given);

        Assert.Equal(2, legacy.Count);
        Assert.Equal("/data", legacy["NodeGraph:DataPath"]);
        Assert.Equal("true", legacy["NodeGraph:Listeners:cortex.results:Enabled"]);
    }

    [Fact]
    public void A_folder_from_before_the_rename_is_renamed_once_and_a_new_one_is_left_alone()
    {
        var parent = Directory.CreateTempSubdirectory("nodegraph-legacy-").FullName;
        try
        {
            Assert.Equal(Path.Combine(parent, "NodeGraph"), LegacyNames.Folder(parent));
            Assert.False(Directory.Exists(Path.Combine(parent, "NodeGraph")));

            Directory.CreateDirectory(Path.Combine(parent, "Nodecraft"));
            File.WriteAllText(Path.Combine(parent, "Nodecraft", "desktop.json"), "{}");

            Assert.Equal(Path.Combine(parent, "NodeGraph"), LegacyNames.Folder(parent));
            Assert.True(File.Exists(Path.Combine(parent, "NodeGraph", "desktop.json")));
            Assert.False(Directory.Exists(Path.Combine(parent, "Nodecraft")));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }
}
