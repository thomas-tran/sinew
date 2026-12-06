namespace Sinew.Repository.Tests;

public class LockFileTests
{
    public static TheoryData<string> Projects()
    {
        var data = new TheoryData<string>();
        foreach (var project in RepositoryRoot.Files("*.csproj"))
        {
            data.Add(RepositoryRoot.Relative(project));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Project_has_a_committed_lock_file(string project)
    {
        var lockFile = Path.Combine(Path.GetDirectoryName(RepositoryRoot.Combine(project))!, "packages.lock.json");

        Assert.True(File.Exists(lockFile), $"{project} has no packages.lock.json next to it. Run 'dotnet restore Sinew.slnx' with the .NET 10 and .NET 11 SDKs installed and commit the file.");
    }

    [Fact]
    public void Lock_files_are_not_ignored_by_git()
    {
        var ignore = File.ReadAllText(RepositoryRoot.Combine(".gitignore"));

        Assert.DoesNotContain("packages.lock.json", ignore, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Lock_file_of_a_multi_targeted_library_covers_net11(string project)
    {
        var text = File.ReadAllText(RepositoryRoot.Combine(project));
        if (!text.Contains("$(SinewTargetFrameworks)", StringComparison.Ordinal))
        {
            return;
        }

        var lockFile = File.ReadAllText(Path.Combine(Path.GetDirectoryName(RepositoryRoot.Combine(project))!, "packages.lock.json"));

        Assert.Contains("\"net11.0\"", lockFile, StringComparison.Ordinal);
        Assert.Contains("\"net10.0\"", lockFile, StringComparison.Ordinal);
    }
}
