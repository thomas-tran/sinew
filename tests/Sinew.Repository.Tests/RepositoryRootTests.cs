namespace Sinew.Repository.Tests;

public class RepositoryRootTests
{
    [Theory]
    [InlineData("src/Sinew/Sinew.csproj")]
    [InlineData("build/Packaging.props")]
    [InlineData(".github/workflows/ci.yml")]
    public void A_file_of_this_checkout_is_source(string relative) => Assert.True(RepositoryRoot.IsSource(relative));

    [Theory]
    [InlineData("src/Sinew/obj/project.props")]
    [InlineData("src/Sinew/bin/Release/Sinew.props")]
    [InlineData("artifacts/packages.lock.json")]
    [InlineData(".claude/worktrees/feature/build/Packaging.props")]
    public void Build_output_and_other_checkouts_are_not_source(string relative) => Assert.False(RepositoryRoot.IsSource(relative));
}
