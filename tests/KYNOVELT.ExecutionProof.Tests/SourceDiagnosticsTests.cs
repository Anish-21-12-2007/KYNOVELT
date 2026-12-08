using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class SourceDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("KYNOVELT-source-check-");
    private const string Destination = "https://fixture.invalid/v1/responses";
    private const string PathName = "Marker.cs";
    private const string Request = """{"path":"Marker.cs"}""";
    private static ActionExecutionContext Context => new(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(2), default);
    public void Dispose() => root.Delete(true);

    [Fact]
    public async Task ReviewedSyntaxDiagnosticsUsePhysicalPositionsAndNoSourceOrMappedPath()
    {
        File.WriteAllText(Path.Combine(root.FullName, PathName), "#line 200 \"sensitive-mapped-file.cs\"\nclass PrivateName { int Number => 42 }");
        var tool = new SourceCheckTool(AuthorizedWorkspace.Open(root.FullName, false), Destination, _ => false);
        var proposal = tool.Validate(Request);
        Assert.Equal(Risk.HighImpact, tool.Risk);
        Assert.Contains(Destination, proposal.ReviewPreview);
        var result = await tool.ExecuteAsync(proposal, Context);
        Assert.Equal(ExecutionStatus.Verified, result.Status);
        Assert.Contains(result.ModelData!, proposal.ReviewPreview);
        Assert.DoesNotContain("PrivateName", result.ModelData);
        Assert.DoesNotContain("mapped-file", proposal.ReviewPreview);
        using var report = JsonDocument.Parse(result.ModelData!);
        Assert.False(report.RootElement.GetProperty("syntaxValid").GetBoolean());
        var first = report.RootElement.GetProperty("issues")[0];
        Assert.Equal("CS1002", first.GetProperty("code").GetString());
        Assert.Equal(2, first.GetProperty("line").GetInt32());
        File.WriteAllText(Path.Combine(root.FullName, PathName), "class PrivateName { int Number => 42; }");
        Assert.Throws<RejectedRequest>(() => { _ = tool.ExecuteAsync(proposal, Context); });
        var repaired = await tool.ExecuteAsync(tool.Validate(Request), Context);
        Assert.True(Assert.IsType<SourceCheckEvidence>(repaired.Evidence).SyntaxValid);
    }

    [Fact]
    public async Task DenialBlocksDiagnosticsEvenInFullAccess()
    {
        File.WriteAllText(Path.Combine(root.FullName, PathName), "class Marker {}");
        var tool = new SourceCheckTool(AuthorizedWorkspace.Open(root.FullName, false), Destination, _ => false);
        var owner = new UserAuthority([new ScopeGrant(tool.Schema.Name, root.FullName)]);
        owner.ChangeMode(PermissionMode.FullAccess);
        using var task = new ExecutionTask(new RegisteredTools((tool.Schema, () => tool)), owner.Policy, new Deny(), ExecutionBudget.Default);
        var result = await task.DispatchAsync(new("source", tool.Schema.Name, Request), default);
        Assert.Equal(ExecutionStatus.Denied, result.Status);
        Assert.Null(result.ModelData);
    }

    private sealed class Deny : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token) => Task.FromResult<ApprovalResponse?>(null);
    }

    [Theory]
    [InlineData("bad.csproj", "<!DOCTYPE Project><Project/>", false)]
    [InlineData("static.targets", "<Project><Import Project='missing.targets'/></Project>", true)]
    [InlineData("pair.json", "{\"value\":1,\"value\":2}", false)]
    [InlineData("plain.cs", "class Example { NotAType Unknown; }", true)]
    public async Task SyntaxIsNotTypeCheckingProjectEvaluationOrExecution(string fileName, string text, bool syntaxValid)
    {
        File.WriteAllText(Path.Combine(root.FullName, fileName), text);
        var tool = new SourceCheckTool(AuthorizedWorkspace.Open(root.FullName, false), Destination, _ => false);
        var result = await tool.ExecuteAsync(tool.Validate(JsonSerializer.Serialize(new { path = fileName })), Context);
        Assert.Equal(syntaxValid, Assert.IsType<SourceCheckEvidence>(result.Evidence).SyntaxValid);
    }

    [Fact]
    public void OutOfScopePrivateAndOversizedInputsAreNotDiagnostics()
    {
        var tool = new SourceCheckTool(AuthorizedWorkspace.Open(root.FullName, false), Destination, value => value.Contains("private-fixture"));
        Assert.Throws<RejectedRequest>(() => tool.Validate("""{"path":"../outside.cs"}"""));
        Assert.Throws<RejectedRequest>(() => tool.Validate("""{"path":"script.ps1"}"""));
        File.WriteAllText(Path.Combine(root.FullName, PathName), "//private-fixture");
        Assert.Throws<RejectedRequest>(() => tool.Validate(Request));
        File.WriteAllText(Path.Combine(root.FullName, PathName), new string(' ', 65537));
        Assert.Throws<RejectedRequest>(() => tool.Validate(Request));
        Assert.Throws<OperationCanceledException>(() => tool.Validate(Request, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("{\"a/b\":{\"~\":[4,7]}}", "/a~1b/~0/1", "7", true)]
    [InlineData("{\"n\":5}", "/n", "\"5\"", false)]
    [InlineData("{\"first\":4,\"next\":5}", "", "{\"next\":5,\"first\":4}", true)]
    [InlineData("[true]", "/00", "true", false)]
    [InlineData("{\"n\":1,\"n\":2}", "/n", "2", false)]
    public async Task ReviewedJsonPredicateUsesTypedValuesAndUnambiguousPointers(string text, string pointer, string expected, bool matches)
    {
        File.WriteAllText(Path.Combine(root.FullName, "data.json"), text);
        var verifier = new FilesystemTool.ObjectiveVerifier(AuthorizedWorkspace.Open(root.FullName, false), "Check the requested data", _ => false);
        var arguments = JsonSerializer.Serialize(new { checks = new[] { new { kind = "jsonValue", path = "data.json", pointer, expected } } });
        var plan = verifier.Validate(arguments);
        Assert.Contains("JSON Pointer", plan.ReviewPreview);
        var result = await verifier.ExecuteAsync(plan, Context);
        Assert.Equal(matches ? RequirementState.Verified : RequirementState.Failed,
            Assert.Single(Assert.IsType<ObjectiveEvidence>(result.Evidence).Requirements).State);
        Assert.DoesNotContain(text, result.ModelData);
        Assert.Throws<RejectedRequest>(() => verifier.Validate("""{"checks":[{"kind":"jsonValue","path":"data.json","pointer":"/bad~2","expected":"2"}]}"""));
    }
}
