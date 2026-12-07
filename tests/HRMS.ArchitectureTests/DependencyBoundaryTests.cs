using System.Xml.Linq;

namespace HRMS.ArchitectureTests;

public sealed class DependencyBoundaryTests
{
    [Fact]
    public void ProjectsDoNotIntroduceForbiddenFrameworksOrWorkerApiReference()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HRMS.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var projects = Directory.GetFiles(Path.Combine(root.FullName, "src"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(projects);
        foreach (var project in projects)
        {
            var document = XDocument.Load(project);
            var packages = document.Descendants("PackageReference").Select(element => (string?)element.Attribute("Include") ?? "");
            Assert.DoesNotContain(packages, name => name.Contains("EntityFramework", StringComparison.OrdinalIgnoreCase) || name.Contains("MediatR", StringComparison.OrdinalIgnoreCase));
            if (Path.GetFileName(project) == "HRMS.Worker.csproj")
            {
                Assert.DoesNotContain(document.Descendants("ProjectReference"), element => ((string?)element.Attribute("Include"))?.Contains("HRMS.Api", StringComparison.Ordinal) == true);
            }
        }
    }
}
