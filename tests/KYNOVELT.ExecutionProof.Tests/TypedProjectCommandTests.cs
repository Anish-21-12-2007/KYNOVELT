using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class TypedProjectCommandTests
{
    [Theory]
    [InlineData("cmd /c echo hello")]
    [InlineData("powershell -NoProfile")]
    [InlineData("dotnet test")]
    [InlineData("npm install")]
    [InlineData("git-status && other")]
    [InlineData("git-diff\nother")]
    public void TypedGrammarRejectsUnsupportedCommandsBeforeAdmission(string input) =>
        Assert.Throws<RejectedRequest>(() => ProjectCommandRouter.Parse(input));

    [Fact]
    public void TypedGrammarAcceptsLiteralArgumentsButRejectsCredentialInput()
    {
        Assert.Equal(new ProjectCommand(ProjectCommandKind.Search, "value || unchanged"),
            ProjectCommandRouter.Parse("search value || unchanged"));
        Assert.Equal(new ProjectCommand(ProjectCommandKind.GitDiffStaged, "src/file with spaces.cs"),
            ProjectCommandRouter.Parse("git-diff-staged src/file with spaces.cs"));
        Assert.Throws<RejectedRequest>(() => ProjectCommandRouter.Parse("search fixture-sensitive-value",
            text => text.Contains("fixture-sensitive-value", StringComparison.Ordinal)));
    }
}
