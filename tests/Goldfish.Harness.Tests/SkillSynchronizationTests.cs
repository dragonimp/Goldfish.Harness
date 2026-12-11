using Goldfish.Harness;
using Xunit;

namespace Goldfish.Harness.Tests;

public sealed class SkillSynchronizationTests
{
    [Fact]
    public async Task EachTurnReadsCurrentStudioSkillsAtTheSamePath()
    {
        var root = Directory.CreateTempSubdirectory("goldfish-skill-sync-");
        try
        {
            await using var scope = new HostRuntimeScope(
                Path.Combine(root.FullName, "state"), new HarnessStateOptions());
            var skillsRoot = Path.Combine(root.FullName, "skills");
            var beforeSync = Assert.IsAssignableFrom<ISkillRegistry>(scope.GetSkills(skillsRoot));
            Assert.Empty(beforeSync.Search(""));

            var bundle = Directory.CreateDirectory(Path.Combine(skillsRoot, "example"));
            var path = Path.Combine(bundle.FullName, "SKILL.md");
            await File.WriteAllTextAsync(path, "---\nname: example\ndescription: Test skill\n---\nFirst version.",
                TestContext.Current.CancellationToken);
            var afterSync = Assert.IsAssignableFrom<ISkillRegistry>(scope.GetSkills(skillsRoot));
            var metadata = Assert.Single(afterSync.Search(""));
            Assert.Contains("First version.", afterSync.Load(metadata.Name)!.Instructions);

            await File.WriteAllTextAsync(path, "---\nname: example\ndescription: Test skill\n---\nSecond version.",
                TestContext.Current.CancellationToken);
            Assert.Contains("Second version.", scope.GetSkills(skillsRoot)!.Load("example")!.Instructions);
            Assert.Contains("First version.", afterSync.Load("example")!.Instructions);

            File.Delete(path);
            Assert.Empty(scope.GetSkills(skillsRoot)!.Search(""));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
