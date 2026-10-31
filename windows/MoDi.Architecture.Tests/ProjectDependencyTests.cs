namespace MoDi.Architecture.Tests;

public sealed class ProjectDependencyTests
{
    [Fact]
    public void Ui_platform_contracts_are_separate_and_host_does_not_construct_page_models()
    {
        var profile = ProjectFile.Load("windows/MoDi.Ui.Avalonia.Contracts/MoDi.Ui.Avalonia.Contracts.csproj");
        Assert.Single(profile.ProjectReferences);
        Assert.Contains("MoDi.App.Contracts", profile.ProjectReferences[0].Include);
        Assert.Equal("12.1.0", profile.PackageVersion("Avalonia"));
        var host = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop/Composition/ProductionComposition.cs"));
        foreach (var type in new[] { "new SettingsPageViewModel", "new AboutPageViewModel", "new NavigationViewModel", "new BridgeStageViewModel" })
            Assert.DoesNotContain(type, host);
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Runtime"), "*.cs"))
            Assert.DoesNotContain("MoDi.Ui.Avalonia", File.ReadAllText(file));
    }
    [Fact]
    public void Solution_contains_non_runtime_test_dependencies_and_their_project_closure()
    {
        var root = RepositoryLayout.Resolve("windows");
        var solution = System.Xml.Linq.XDocument.Load(Path.Combine(root, "MoDi.slnx"));
        var projects = solution.Descendants("Project").Select(item => Path.GetFullPath(Path.Combine(root, (string)item.Attribute("Path")!)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        foreach (var directory in Directory.EnumerateDirectories(root, "*.Tests"))
            foreach (var file in Directory.EnumerateFiles(directory, "*.csproj"))
                foreach (var reference in System.Xml.Linq.XDocument.Load(file).Descendants("ProjectReference")
                    .Where(item => (string?)item.Attribute("ReferenceOutputAssembly") == "false"))
                    pending.Enqueue(Path.GetFullPath(Path.Combine(directory, (string)reference.Attribute("Include")!)));
        Assert.NotEmpty(pending);
        var checkedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var file))
        {
            if (!checkedProjects.Add(file)) continue;
            Assert.Contains(file, projects);
            foreach (var reference in System.Xml.Linq.XDocument.Load(file).Descendants("ProjectReference"))
                pending.Enqueue(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, (string)reference.Attribute("Include")!)));
        }
    }
    [Fact]
    public void Shared_projects_exist_and_use_the_locked_dependency_direction()
    {
        var contracts = ProjectFile.Load("windows/MoDi.App.Contracts/MoDi.App.Contracts.csproj");
        var presentation = ProjectFile.Load("windows/MoDi.Presentation/MoDi.Presentation.csproj");
        var testUi = ProjectFile.Load("test-ui/UITest/UITest.csproj");
        var desktop = ProjectFile.Load("windows/MoDi.Desktop/MoDi.Desktop.csproj");

        Assert.Empty(contracts.PackageReferences);
        Assert.Equal(
            ["../MoDi.App.Contracts/MoDi.App.Contracts.csproj", "../MoDi.Ui.Avalonia.Contracts/MoDi.Ui.Avalonia.Contracts.csproj"],
            presentation.ProjectReferences.Select(reference => reference.Include));
        Assert.DoesNotContain(testUi.ProjectReferences, reference => reference.Include.Contains("MoDi.Desktop"));
        Assert.Contains(testUi.ProjectReferences, reference => reference.Include.Contains("MoDi.Presentation"));
        Assert.Contains(desktop.ProjectReferences, reference => reference.Include.Contains("MoDi.Presentation"));
        Assert.All([presentation, testUi, desktop], project =>
            Assert.Equal("12.1.0", project.PackageVersion("Avalonia")));
    }
}
