using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class ProductionPolicyTests
{
    private static UserAuthority Authority(TimeProvider? clock = null) => new([new ScopeGrant("tool", "scope")], clock);
    private static ActionBinding Action(Risk risk = Risk.Routine) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "tool", risk, new("scope", "target", "exact content"));
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(PermissionMode.AskMe, Risk.Routine, PolicyDecision.Review)]
    [InlineData(PermissionMode.AskMe, Risk.Sensitive, PolicyDecision.Review)]
    [InlineData(PermissionMode.AskMe, Risk.HighImpact, PolicyDecision.Review)]
    [InlineData(PermissionMode.ApproveForMe, Risk.Routine, PolicyDecision.Permit)]
    [InlineData(PermissionMode.ApproveForMe, Risk.Sensitive, PolicyDecision.Review)]
    [InlineData(PermissionMode.ApproveForMe, Risk.HighImpact, PolicyDecision.Review)]
    [InlineData(PermissionMode.FullAccess, Risk.Routine, PolicyDecision.Permit)]
    [InlineData(PermissionMode.FullAccess, Risk.Sensitive, PolicyDecision.Permit)]
    [InlineData(PermissionMode.FullAccess, Risk.HighImpact, PolicyDecision.Review)]
    public void ApplicationRiskDeterminesRequiredReview(PermissionMode mode, Risk risk, PolicyDecision expected)
    {
        var host = Authority();
        host.ChangeMode(mode);
        var action = Action(risk);
        var request = host.Policy.Evaluate(action, Window);
        Assert.Equal(expected, request.Decision);
        var receipt = expected == PolicyDecision.Review ? host.Approve(request) : null;
        Assert.True(host.Policy.Consume(request, action, receipt));
        Assert.False(host.Policy.Consume(request, action, receipt));
    }

    [Theory]
    [InlineData(PermissionMode.AskMe)]
    [InlineData(PermissionMode.ApproveForMe)]
    [InlineData(PermissionMode.FullAccess)]
    public void ScopeAndToolMustBothMatch(PermissionMode mode)
    {
        var host = Authority();
        host.ChangeMode(mode);
        var action = Action();
        foreach (var other in new[] {action with { Tool = "mode.change" },
            action with { Details = action.Details with { ResourceScope = "another" } }, action with { Risk = (Risk)999 }})
        {
            var req = host.Policy.Evaluate(other, Window);
            Assert.Equal(PolicyDecision.Deny, req.Decision);
            Assert.Null(host.Approve(req));
            Assert.False(host.Policy.Consume(req, other, null));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => host.ChangeMode((PermissionMode)999));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("content")]
    [InlineData("task")]
    [InlineData("action")]
    [InlineData("tool")]
    [InlineData("scope")]
    [InlineData("risk")]
    public void ReceiptCannotAuthorizeDifferentDetails(string change)
    {
        var host = Authority();
        var action = Action();
        var req = host.Policy.Evaluate(action, Window);
        var receipt = host.Approve(req);
        var swapped = change switch
        {
            "target" => action with { Details = action.Details with { Target = "another" } },
            "content" => action with { Details = action.Details with { Payload = "replacement" } },
            "task" => action with { TaskId = Guid.NewGuid() },
            "action" => action with { ActionId = Guid.NewGuid() },
            "tool" => action with { Tool = "another" },
            "scope" => action with { Details = action.Details with { ResourceScope = "another" } },
            _ => action with { Risk = Risk.HighImpact }
        };
        Assert.False(host.Policy.Consume(req, swapped, receipt));
        Assert.False(host.Policy.Consume(req, action, receipt));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ExpiryInvalidatesEvenAnIssuedReceipt()
    {
        var clock = new Clock();
        var host = Authority(clock);
        var action = Action();
        var req = host.Policy.Evaluate(action, Window);
        var receipt = host.Approve(req);
        clock.Now += Window;
        Assert.Null(host.Approve(req));
        Assert.False(host.Policy.Consume(req, action, receipt));
    }

    [Fact]
    public void FabricatedReceiptsAndOtherAuthoritiesCannotApprove()
    {
        var host = Authority();
        var action = Action();
        var req = host.Policy.Evaluate(action, Window);
        Assert.Null(Authority().Approve(req));
        Assert.Null(host.Approve(req with { Decision = PolicyDecision.Permit }));
        Assert.False(host.Policy.Consume(req, action, new ApprovalResponse(Guid.NewGuid())));
    }

    [Fact]
    public void TrustedModeChangeRevokesOutstandingManualAndAutomaticAuthorizations()
    {
        var host = Authority();
        var action = Action();
        var manual = host.Policy.Evaluate(action, Window);
        var receipt = host.Approve(manual);
        host.ChangeMode(PermissionMode.FullAccess);
        Assert.False(host.Policy.Consume(manual, action, receipt));
        var automatic = host.Policy.Evaluate(action, Window);
        host.ChangeMode(PermissionMode.AskMe);
        Assert.False(host.Policy.Consume(automatic, action, null));
    }
}
