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
