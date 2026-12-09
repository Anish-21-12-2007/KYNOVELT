using System.Text.Json;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void DiscoveryIndexesEveryPackageAndFindsAUniqueOrdinaryName()
    {
        var catalog = WindowsAppDiscovery.Discover(default, (add, _) =>
        {
            for (int index = 0; index < 300; index++)
                add($"Discovery fixture {index:D3}", $"Discovery.Fixture{index}_123456789abcd!App");
        });

        Assert.Equal(300, catalog.Entries.Count(a => a.DisplayName.StartsWith("Discovery fixture ")));
        Assert.Equal("Discovery.Fixture299_123456789abcd!App", catalog.Find("fixture 299")!.AppUserModelId);
        Assert.Equal("Discovery.Fixture299_123456789abcd!App", catalog.Find("discovrey fixture 299")!.AppUserModelId);
        Assert.Throws<RejectedRequest>(() => catalog.Find("Discovery fixture"));
        Assert.Equal(300, catalog.Search("discovery-fixture").Count);
    }

    [Fact]
    public Task RegularChatDeclaresApplicationsAndPromptsForExactLaunchWithoutPreapproval() => OnDesktop(async () =>
    {
        const string aumid = "Discovery.ChatFixture_123456789abcd!App";
        var catalog = new ApplicationCatalog([new("fixture-app", "Fixture Desk", "", "", false, "Offline fixture", true,
            Kind: ApplicationKind.Packaged, AppUserModelId: aumid)]);
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count != 0)
                return Task.FromResult(new AgentReply("The fixture received a decision.", []));
            Assert.Contains(request.Tools, t => t.Name == "application.list");
            Assert.Contains(request.Tools, t => t.Name == "application.launch");
            Assert.Contains(request.Tools, t => t.Name == "desktop.list_windows");
            Assert.Contains(request.Tools, t => t.Name == "desktop.focus_window");
            Assert.Contains(request.Tools, t => t.Name == "window.enter_text");
            Assert.DoesNotContain(request.Tools, t => t.Name == "terminal.run");
            return Task.FromResult(new AgentReply("", [new("open", "application.launch", """{"appId":"Fixture Desk"}""")]));
        });
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider,
            automaticAppDiscovery: _ => catalog);
        FillProfile(vm, ProviderKind.Gemini, "Offline desktop launch fixture");
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        vm.Input = "Open Fixture Desk";
        var task = vm.SubmitComposerAsync();
        await WaitForReview(vm);
        var review = Assert.IsType<ApprovalRequest>(vm.Pending);
        Assert.Equal("application.launch", review.Action.Tool);
        Assert.Equal(aumid, review.Action.Details.Target);
        Assert.Contains("Fixture Desk", review.Action.Details.ReviewPreview);
        Assert.True(vm.CanAlwaysAllowApplication);
        Assert.True(vm.Decide(review, false));
        await task;
        Assert.Empty(vm.TrackedProcesses);
        Assert.Equal("Denied", Assert.Single(vm.Inspected!.Steps).State);
    });

    [Fact]
    public void AlwaysAllowBindsOnlyTheReviewedRoutineLaunchAndStillRequiresAScopeGrant()
    {
        var remembered = new SessionApplicationApprovals();
        const string scope = "applications://fixture";
        var grant = new ScopeGrant("application.launch", scope);
        var owner = new UserAuthority([grant], applicationApprovals: remembered);
        var launch = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), grant.Tool, Risk.Routine,
            new(scope, "actual AUMID", "validated launch plan"));
        var review = owner.Policy.Evaluate(launch, TimeSpan.FromMinutes(1));
        Assert.Equal(PolicyDecision.Review, review.Decision);
        Assert.True(owner.Policy.Consume(review, launch, owner.ApproveApplicationForSession(review)));

        var later = new UserAuthority([grant], applicationApprovals: remembered);
        var repeat = launch with { TaskId = Guid.NewGuid(), ActionId = Guid.NewGuid() };
        Assert.Equal(PolicyDecision.Permit, later.Policy.Evaluate(repeat, TimeSpan.FromMinutes(1)).Decision);
        Assert.Equal(PolicyDecision.Review, later.Policy.Evaluate(repeat with
        {
            Details = repeat.Details with { Payload = "different executable digest" }
        }, TimeSpan.FromMinutes(1)).Decision);
        later.ChangeMode(PermissionMode.FullAccess);
        Assert.Equal(PolicyDecision.Review, later.Policy.Evaluate(repeat with { Risk = Risk.HighImpact }, TimeSpan.FromMinutes(1)).Decision);
        later.Revoke(grant);
        Assert.Equal(PolicyDecision.Deny, later.Policy.Evaluate(repeat, TimeSpan.FromMinutes(1)).Decision);
    }

    [Fact]
    public async Task LaunchHandoffIndependentlyVerifiesTheOwnedFixtureWindowAndRejectsMissingWindows()
    {
        using var scope = new TerminalFixtureScope();
        using var registry = new ProcessSessionRegistry();
        var catalog = scope.CreateApplicationCatalog(approved: true);
        var app = catalog.Find("fixture-app")!;
        var worker = new GraphicalWorker();
        var desktop = new DesktopOperations([], worker, "https://fixture.invalid/", _ => false, automaticTargets: true);
        var navigation = new DesktopWindowNavigation(desktop, worker, catalog, _ => false);
        var service = new ProcessExecutionService(registry);
        var details = new ActionDetails("applications://fixture", app.Id, "{}");
        string title = "KYNOVELT launch verification " + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var launched = await navigation.LaunchAsync(details, app, async ct =>
            {
                var activated = await service.LaunchApplicationAsync(app, ["--window", title], null, null, ct);
                return new(activated.ProcessId, activated.AuraProcessId, activated.InJobObject, null);
            }, deadline.Token);
            Assert.Equal(ExecutionStatus.Verified, launched.Status);
            var evidence = Assert.IsType<ApplicationLaunchEvidence>(launched.Evidence);
            Assert.Contains(evidence.Outcome, new[] { "LaunchedAndFocused", "LaunchedBackground" });
            Assert.Equal(title, evidence.WindowTitle);
            var target = Assert.Single(desktop.Targets);
            Assert.Equal(target.Identity.Handle.ToInt64(), evidence.WindowHandle);
            Assert.Equal(target.Identity.Pid, evidence.ProcessId);
            using var handoff = JsonDocument.Parse(launched.ModelData!);
            Assert.Equal(target.Id, handoff.RootElement.GetProperty("target").GetString());

            var missing = app with { ExecutablePath = app.ExecutablePath + ".missing.exe" };
            var unverified = await navigation.LaunchAsync(details, missing, _ =>
                Task.FromResult(new ApplicationActivation(evidence.ProcessId, null, false, null)), deadline.Token);
            Assert.Equal(ExecutionStatus.Unverified, unverified.Status);
            Assert.Equal("Failed", Assert.IsType<ApplicationLaunchEvidence>(unverified.Evidence).Outcome);
            Assert.Single(desktop.Targets);
        }
        finally { desktop.Revoke(); }
    }
}
