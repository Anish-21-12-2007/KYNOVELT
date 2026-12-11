using KYNOVELT.Core;
using KYNOVELT.Security;

namespace KYNOVELT.Desktop.Tests;

public sealed class DesktopHotkeyPermissionTests
{
    [Theory]
    [InlineData("Win+Alt+R", 0x5B, 0x12, 'R')]
    [InlineData("Win+Shift+R", 0x5B, 0x10, 'R')]
    [InlineData("Win+Shift+S", 0x5B, 0x10, 'S')]
    [InlineData("Alt+Tab", 0x12, 0, '\t')]
    [InlineData("Win+D", 0x5B, 0, 'D')]
    public async Task FullAccessDispatchesAllowlistedGlobalShortcutWithoutAWindow(string keys, int first, int second, char trigger)
    {
        var authority = new UserAuthority([new ScopeGrant(DesktopGlobalHotkey.Name, DesktopGlobalHotkey.Scope)]);
        authority.ChangeMode(PermissionMode.FullAccess);
        int calls = 0;
        bool active = true;
        var tool = new DesktopGlobalHotkey(() => active, (modifiers, key, recheck, before, token) =>
        {
            recheck();
            token.ThrowIfCancellationRequested();
            before();
            calls++;
            Assert.Equal(second == 0 ? [(ushort)first] : new ushort[] { (ushort)first, (ushort)second }, modifiers);
            Assert.Equal((ushort)trigger, key);
        });
        var details = tool.Validate($$"""{"keys":"{{keys}}"}""");
        var binding = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), tool.Schema.Name, tool.Risk, details);
        var decision = authority.Policy.Evaluate(binding, TimeSpan.FromMinutes(1));
        Assert.Equal(PolicyDecision.Permit, decision.Decision);
        Assert.True(authority.Policy.Consume(decision, binding, null));
        var context = new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddSeconds(10), default);
        var result = await tool.ExecuteAsync(details, context);
        Assert.Equal(ExecutionStatus.Verified, result.Status);
        Assert.Equal($"Sent {keys}.", result.Message);
        Assert.Contains("\"appEffectVerified\":false", result.ModelData);
        Assert.Equal(1, calls);

        var reviewed = tool.Validate($$"""{"keys":"{{keys}}"}""");
        active = false;
        await Assert.ThrowsAsync<RejectedRequest>(async () => await tool.ExecuteAsync(reviewed, context));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("""{"keys":"Win+L"}""")]
    [InlineData("""{"keys":"Ctrl+Alt+Del"}""")]
    [InlineData("""{"keys":"Win+R"}""")]
    [InlineData("""{"keys":"Win+Alt+R","target":"app"}""")]
    [InlineData("""{"keys":"Win+Alt+R","keys":"Win+D"}""")]
    public void UnsupportedGlobalInputNeverReachesWindows(string arguments)
    {
        var tool = new DesktopGlobalHotkey(() => true, (_, _, _, _, _) => throw new InvalidOperationException());
        Assert.Throws<RejectedRequest>(() => tool.Validate(arguments));
        var noFullAccess = new DesktopGlobalHotkey(() => false, (_, _, _, _, _) => throw new InvalidOperationException());
        Assert.Throws<RejectedRequest>(() => noFullAccess.Validate("""{"keys":"Win+D"}"""));
    }
}
