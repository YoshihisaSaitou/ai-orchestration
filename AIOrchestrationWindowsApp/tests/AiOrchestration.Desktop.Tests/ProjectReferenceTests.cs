using System.Text.Json;
using System.Xml.Linq;

namespace AiOrchestration.Desktop.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void DesktopPresentationAndClientBoundariesAreLoadableWithoutUiRuntime()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Client.AssemblyMarker).Assembly);
        Assert.NotNull(typeof(global::AiOrchestration.Presentation.ChatViewModel).Assembly);
    }

    [Fact]
    public void DesktopDebugProfileIsSelfContainedAndUnpackaged()
    {
        var solutionDirectory = FindSolutionDirectory();
        var desktopDirectory = Path.Combine(solutionDirectory, "src", "AiOrchestration.Desktop");
        var project = XDocument.Load(Path.Combine(desktopDirectory, "AiOrchestration.Desktop.csproj"));
        var properties = project
            .Descendants()
            .Where(element => element.Parent?.Name.LocalName == "PropertyGroup")
            .ToArray();

        Assert.Contains(properties, element =>
            element.Name.LocalName == "WindowsPackageType" &&
            element.Value == "None" &&
            element.Attribute("Condition")?.Value.Contains("'$(Configuration)' == 'Debug'", StringComparison.Ordinal) == true);
        Assert.Contains(properties, element =>
            element.Name.LocalName == "WindowsPackageType" &&
            element.Value == "MSIX" &&
            element.Attribute("Condition")?.Value.Contains("'$(Configuration)' != 'Debug'", StringComparison.Ordinal) == true);
        Assert.Contains(properties, element =>
            element.Name.LocalName == "WindowsAppSDKSelfContained" && element.Value == "true");
        Assert.Contains(properties, element =>
            element.Name.LocalName == "SelfContained" && element.Value == "true");

        using var launchSettings = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(desktopDirectory, "Properties", "launchSettings.json")));
        var debugProfile = launchSettings.RootElement
            .GetProperty("profiles")
            .GetProperty("Desktop (Unpackaged Debug)");

        Assert.Equal("Project", debugProfile.GetProperty("commandName").GetString());
    }

    [Fact]
    public void DesktopIconContainsMatchingShellImages()
    {
        var desktop = Path.Combine(FindSolutionDirectory(), "src", "AiOrchestration.Desktop");
        var project = XDocument.Load(Path.Combine(desktop, "AiOrchestration.Desktop.csproj"));
        var icon = project.Descendants("ApplicationIcon").Single().Value.Replace('\\', '/');
        var manifest = XDocument.Load(Path.Combine(desktop, "Package.appxmanifest"));
        var logo = manifest.Descendants().Single(e => e.Name.LocalName == "VisualElements")
            .Attribute("Square44x44Logo")!.Value.Replace('\\', '/');
        var stem = Path.Combine(desktop, Path.ChangeExtension(logo, null));

        using var reader = new BinaryReader(File.OpenRead(Path.Combine(desktop, icon)));
        Assert.Equal(0, reader.ReadUInt16());
        Assert.Equal(1, reader.ReadUInt16());
        int count = reader.ReadUInt16();
        var sizes = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            reader.BaseStream.Position = 6 + 16 * i;
            int size = reader.ReadByte();
            Assert.Equal(size, reader.ReadByte());
            if (size == 0) size = 256;
            sizes.Add(size);
            reader.BaseStream.Position += 6;
            int length = reader.ReadInt32();
            reader.BaseStream.Position = reader.ReadUInt32();
            var png = File.ReadAllBytes($"{stem}.targetsize-{size}_altform-unplated.png");
            Assert.Equal(png, reader.ReadBytes(length));
        }
        Assert.True(sizes.IsSupersetOf([16, 24, 32, 48, 256]));
    }

    private static string FindSolutionDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AIOrchestrationWindowsApp.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate AIOrchestrationWindowsApp.slnx.");
    }
}
