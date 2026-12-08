using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop.Tests;

public sealed class MemoryToolsAndSchedulerTests
{
    private const string ReviewDestination = "https://fixture.invalid/v1/responses";

    private sealed class AutoApproveChannel(UserAuthority authority, bool allow = true, Action<ApprovalRequest>? onReview = null) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            onReview?.Invoke(request);
            return Task.FromResult(allow ? authority.Approve(request) : null);
        }
    }

    private static ScopeGrant[] AllMemoryAndSkillGrants() =>
    [
        new("memory.search", MemorySkillTools.MemoryScope),
        new("memory.save", MemorySkillTools.MemoryScope),
        new("memory.delete", MemorySkillTools.MemoryScope),
        new("skill.search", MemorySkillTools.MemoryScope),
        new("skill.save", MemorySkillTools.MemoryScope)
    ];

    [Fact]
    public async Task MemorySkillToolsSupportSearchSaveUpsertDeleteAndSecretRejection()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-mem-tools-");
        try
        {
            var memory = new MemoryStore(Path.Combine(root.FullName, "memory"));
            var skills = new SkillStore(Path.Combine(root.FullName, "skills"));

            foreach (var invalid in new string?[] { null, "", "Current model session", "http://fixture.invalid", "https://user@fixture.invalid" })
            {
                var unavailable = new MemorySkillTools(memory, skills, approvedDestination: invalid, allowWrites: true);
                Assert.Empty(unavailable.Declarations);
                Assert.Throws<RejectedRequest>(() => unavailable.Resolve("memory.search"));
            }
            var readOnlyRegistry = new MemorySkillTools(memory, approvedDestination: ReviewDestination);
            Assert.Equal(["memory.search"], readOnlyRegistry.Declarations.Select(d => d.Name).ToArray());

            var tools = new MemorySkillTools(
                memory,
                skills,
                containsSecret: text => text.Contains("SECRET_MARKER_99", StringComparison.Ordinal),
                approvedDestination: ReviewDestination,
                allowWrites: true);

            Assert.Equal(
                ["memory.search", "memory.save", "memory.delete", "skill.search", "skill.save"],
                tools.Declarations.Select(d => d.Name).ToArray());

            var auth = new UserAuthority(AllMemoryAndSkillGrants());
            auth.ChangeMode(PermissionMode.ApproveForMe);
            var reviews = new List<ApprovalRequest>();
            using var task = new ExecutionTask(tools, auth.Policy, new AutoApproveChannel(auth, onReview: reviews.Add), ExecutionBudget.Default);

            // Save memory (HighImpact)
            var save1 = await task.DispatchAsync(new ToolRequest(
                "m1",
                "memory.save",
                """{"category":"ProjectFact","key":"FrontendStack","value":"Vite + TypeScript","scope":"project:web","tags":["ui"]}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, save1.Status);
            Assert.IsType<MemorySkillEvidence>(save1.Evidence);
            Assert.Null(save1.ModelData);
            Assert.Contains("project:web", reviews[^1].Action.Details.ReviewPreview);
            Assert.Contains("ui", reviews[^1].Action.Details.ReviewPreview);

            // Upsert same key/category/scope updates without creating duplicates
            var save2 = await task.DispatchAsync(new ToolRequest(
                "m2",
                "memory.save",
                """{"category":"ProjectFact","key":"FrontendStack","value":"Vite + React 19","scope":"project:web"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, save2.Status);
            Assert.Single(memory.ListAll());
            Assert.Equal(2, memory.ListAll()[0].Version);
            Assert.Equal("Vite + React 19", memory.ListAll()[0].Value);

            var search = await task.DispatchAsync(new ToolRequest(
                "m3",
                "memory.search",
                """{"query":"React","category":"ProjectFact","limit":5}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, search.Status);
            using (var doc = JsonDocument.Parse(search.ModelData!))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
                Assert.Equal("FrontendStack", doc.RootElement.GetProperty("entries")[0].GetProperty("key").GetString());
            }

            // Secret rejection on save and search
            var rejectedToken = await task.DispatchAsync(new ToolRequest(
                "m4",
                "memory.save",
                """{"category":"MistakeNote","key":"Leak","value":"sk-proj-1234567890abcdef1234567890"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Rejected, rejectedToken.Status);

            var rejectedDelegate = await task.DispatchAsync(new ToolRequest(
                "m5",
                "memory.save",
                """{"category":"MistakeNote","key":"Leak2","value":"Contains SECRET_MARKER_99 value"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Rejected, rejectedDelegate.Status);

            var rejectedSearch = await task.DispatchAsync(new ToolRequest(
                "m6",
                "memory.search",
                """{"query":"Bearer abcdefghijklmnopqrstuvwxyz123456"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Rejected, rejectedSearch.Status);

            // Save and search skill
            var skillSave = await task.DispatchAsync(new ToolRequest(
                "s1",
                "skill.save",
                """{"name":"BuildPreview","description":"Build and verify static site","triggerPattern":"/preview","steps":["Write index.html","Run browser.serve_workspace"],"requiredTools":["file.create","browser.serve_workspace"]}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, skillSave.Status);
            Assert.Null(skillSave.ModelData);
            var definition = reviews[^1].Action.Details.ReviewPreview;
            Assert.Contains("Build and verify static site", definition);
            Assert.Contains("Write index.html", definition);
            Assert.Contains("Run browser.serve_workspace", definition);
            Assert.Contains("file.create", definition);

            var skillSearch = await task.DispatchAsync(new ToolRequest(
                "s2",
                "skill.search",
                """{"query":"static","limit":5}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, skillSearch.Status);
            using (var doc = JsonDocument.Parse(skillSearch.ModelData!))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
                Assert.Equal("BuildPreview", doc.RootElement.GetProperty("skills")[0].GetProperty("name").GetString());
            }

            // Delete memory by key
            var deleteRes = await task.DispatchAsync(new ToolRequest(
                "m7",
                "memory.delete",
                """{"key":"FrontendStack","category":"ProjectFact"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Verified, deleteRes.Status);
            Assert.Empty(memory.ListAll());

            // Denied HighImpact approval prevents save
            using var deniedTask = new ExecutionTask(tools, auth.Policy, new AutoApproveChannel(auth, allow: false), ExecutionBudget.Default);
            var denied = await deniedTask.DispatchAsync(new ToolRequest(
                "m8",
                "memory.save",
                """{"category":"UserPreference","key":"Font","value":"Cascadia Code"}"""),
                CancellationToken.None);
            Assert.Equal(ExecutionStatus.Denied, denied.Status);
            Assert.Empty(memory.ListAll());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("memory.search", PermissionMode.AskMe)]
    [InlineData("memory.search", PermissionMode.ApproveForMe)]
    [InlineData("memory.search", PermissionMode.FullAccess)]
    [InlineData("skill.search", PermissionMode.AskMe)]
    [InlineData("skill.search", PermissionMode.ApproveForMe)]
    [InlineData("skill.search", PermissionMode.FullAccess)]
    public async Task MemorySearchReviewsExactMatchesAndRejectsChanges(string tool, PermissionMode mode)
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reviewed-search-");
        try
        {
            var memory = new MemoryStore(Path.Combine(root.FullName, "memory"));
            var skills = new SkillStore(Path.Combine(root.FullName, "skills"));
            const string before = "Reviewed fixture text";
            const string after = "Changed while awaiting review";
            var memoryEntry = memory.Add(MemoryCategory.ProjectFact, "needle", before);
            var skill = skills.Add("needle", "fixture", "/needle", [before]);
            memory.Add(MemoryCategory.ProjectFact, "unrelated", "Not a match");
            skills.Add("unrelated", "Not a match", "/other", ["Other step"]);
            memory.Add(MemoryCategory.MistakeNote, "needle secret", "withheld", tags: ["fixture credential marker"]);
            skills.Add("needle secret", "withheld", "/other", ["Other step"], scope: "fixture credential marker");
            skills.Add("needle disabled", "disabled skill", "/disabled", ["Disabled"], enabled: false);

            var registry = new MemorySkillTools(memory, skills, text => text.Contains("fixture credential marker"), ReviewDestination);
            var owner = new UserAuthority(AllMemoryAndSkillGrants());
            owner.ChangeMode(mode);
            var reviews = new List<ApprovalRequest>();
            var channel = new AutoApproveChannel(owner, onReview: request =>
            {
                reviews.Add(request);
                if (reviews.Count != 2) return;
                if (tool == "memory.search") memory.Update(memoryEntry.Id, after);
                else skills.Update(skill.Id, steps: [after]);
            });
            using var task = new ExecutionTask(registry, owner.Policy, channel, ExecutionBudget.Default);
            var call = new ToolRequest("first", tool, """{"query":"needle"}""");
            var initial = await task.DispatchAsync(call, CancellationToken.None);
            var review = Assert.Single(reviews);
            Assert.Equal(mode, review.Mode);
            Assert.Equal(Risk.HighImpact, review.Action.Risk);
            Assert.Equal(PolicyDecision.Review, review.Decision);
            Assert.Equal(ExecutionStatus.Verified, initial.Status);
            Assert.Contains(ReviewDestination, review.Action.Details.ReviewPreview);
            Assert.EndsWith(initial.ModelData!, review.Action.Details.ReviewPreview);
            Assert.Contains(before, initial.ModelData);
            Assert.Contains("Untrusted reference data", initial.ModelData);
            Assert.DoesNotContain("unrelated", initial.ModelData);
            Assert.DoesNotContain("withheld", initial.ModelData);
            Assert.DoesNotContain("disabled skill", initial.ModelData);

            var changed = await task.DispatchAsync(call with { Id = "second" }, CancellationToken.None);
            Assert.Equal(2, reviews.Count);
            Assert.Equal(ExecutionStatus.Rejected, changed.Status);
            Assert.Null(changed.ModelData);
            Assert.DoesNotContain(after, reviews[^1].Action.Details.ReviewPreview);
            var empty = await task.DispatchAsync(call with { Id = "missing", Arguments = """{"query":"absent"}""" }, CancellationToken.None);
            using var emptyData = JsonDocument.Parse(empty.ModelData!);
            Assert.Equal(0, emptyData.RootElement.GetProperty("count").GetInt32());
            Assert.DoesNotContain(before, empty.ModelData);
            Assert.DoesNotContain(after, empty.ModelData);
            Assert.Equal(3, reviews.Count);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void MemorySearchRejectsBlankAndOversizeResultsBeforeReview()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-search-budget-");
        try
        {
            var memory = new MemoryStore(root.FullName);
            memory.Add(MemoryCategory.ProjectFact, "large", new string('界', 3000));
            var search = new MemorySkillTools(memory, approvedDestination: ReviewDestination).Resolve("memory.search");
            Assert.Throws<RejectedRequest>(() => search.Validate("{}"));
            Assert.Throws<RejectedRequest>(() => search.Validate("""{"query":"  "}"""));
            Assert.Throws<RejectedRequest>(() => search.Validate("""{"query":"large"}"""));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void LocalStorePersistsExtendedPreferencesAndScheduledJobsWithLegacyCompatibility()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-localstate-jobs-");
        try
        {
            var settings = ApplicationSettings.Default with
            {
                IncludeMemoryAndSkillContext = true,
                PerformanceProfile = "Ultra",
                SelectedVoiceEngine = "Sherpa-ONNX",
                VoiceSpeed = 1.25,
                VoiceVolume = 72.5,
                AutoSpeakReplies = true
            };
            var jobId = Guid.NewGuid();
            var jobs = new[]
            {
                new SavedScheduledJob(jobId, "HealthSweep", "Every 15m", 900, "Summarize workspace status", Enabled: true, AutoExecute: false)
            };

            using (var store = new LocalStore(root.FullName))
            {
                store.Save(LocalState.Empty with { Behavior = settings, ScheduledJobs = jobs });
            }

            using (var reopened = new LocalStore(root.FullName))
            {
                Assert.False(reopened.NeedsReset);
                Assert.Equal(settings, reopened.State.Behavior);
                var restoredJob = Assert.Single(reopened.State.ScheduledJobs!);
                Assert.Equal(jobId, restoredJob.Id);
                Assert.Equal("HealthSweep", restoredJob.Name);
                Assert.Equal(900, restoredJob.IntervalSeconds);
                Assert.False(restoredJob.AutoExecute);
            }

            // Secret in ScheduledJob goal is rejected by validation
            using (var store = new LocalStore(root.FullName))
            {
                Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
                {
                    ScheduledJobs =
                    [
                        new SavedScheduledJob(Guid.NewGuid(), "BadJob", "Every 5m", 300, "Use Bearer abcdefghijklmnopqrstuvwxyz123456", true)
                    ]
                }));
                Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
                {
                    Behavior = ApplicationSettings.Default with { VoiceSpeed = 9.0 }
                }));
                store.Clear();
            }

            // Legacy JSON without new Behavior fields or ScheduledJobs loads with safe defaults
            const string legacyJson = """
                {"Version":1,"Profiles":[],"ActiveProfile":null,"Dark":true,"Conversations":[],
                 "Behavior":{"CloseToTray":false,"LaunchAtStartup":false,"StartHiddenInTray":false,
                 "EnableGlobalShortcuts":true,"OpenShortcut":"Ctrl+Alt+Space","EmergencyStopShortcut":"Ctrl+Alt+Shift+F12",
                 "EnableApprovalNotifications":true,"TrayHideExplained":false,"ComputerUseEnabled":false}}
                """;
            string snapshot = Path.Combine(root.FullName, "workspace.kynovelt");
            using (var output = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
            using (var entry = archive.CreateEntry("state.json").Open())
            using (var writer = new StreamWriter(entry, Encoding.UTF8))
                writer.Write(legacyJson);

            using var legacyStore = new LocalStore(root.FullName);
            Assert.False(legacyStore.NeedsReset);
            Assert.False(legacyStore.State.Behavior!.IncludeMemoryAndSkillContext);
            Assert.Equal("Balanced", legacyStore.State.Behavior.PerformanceProfile);
            Assert.Equal("Windows SAPI", legacyStore.State.Behavior.SelectedVoiceEngine);
            Assert.Equal(1.0, legacyStore.State.Behavior.VoiceSpeed);
            Assert.Equal(85.0, legacyStore.State.Behavior.VoiceVolume);
            Assert.False(legacyStore.State.Behavior.AutoSpeakReplies);
            Assert.Null(legacyStore.State.ScheduledJobs);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BackgroundSchedulerSupportsScheduleOnceTriggerNowHistoryTaskDuePauseAndStop()
    {
        var profiles = new PerformanceProfileController(PerformanceProfileKind.Ultra);
        using var scheduler = new BackgroundScheduler(profiles);
        Assert.Equal(0, scheduler.AiTokenCallsDuringIdle);

        var dueTasks = new List<ScheduledTaskState>();
        var completedTasks = new List<ScheduledTaskState>();
        scheduler.TaskDue += s => { lock (dueTasks) dueTasks.Add(s); };
        scheduler.TaskCompleted += s => { lock (completedTasks) completedTasks.Add(s); };

        var oneShotId = scheduler.ScheduleOnce(
            "DelayedGreeting",
            TimeSpan.FromMilliseconds(20),
            _ => Task.FromResult<string?>("One-shot complete output"),
            objectivePrompt: "Greet user");

        scheduler.Start();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (scheduler.GetState(oneShotId)?.Status == ScheduledTaskStatus.Completed) break;
            await Task.Delay(25);
        }

        var oneShotState = scheduler.GetState(oneShotId);
        Assert.NotNull(oneShotState);
        Assert.Equal(ScheduledTaskStatus.Completed, oneShotState!.Status);
        Assert.Equal("One-shot complete output", oneShotState.LastOutput);
        Assert.Contains(dueTasks, d => d.Definition.Id == oneShotId);
        Assert.Contains(completedTasks, c => c.Definition.Id == oneShotId && c.LastOutput == "One-shot complete output");
        Assert.Single(scheduler.GetRunHistory(oneShotId));

        // Recurring task: pause, trigger manually via TriggerNowAsync, verify stays paused, then resume
        int runs = 0;
        var recurringId = scheduler.ScheduleRecurring(
            "PeriodicCheck",
            TimeSpan.FromHours(1),
            _ =>
            {
                int count = Interlocked.Increment(ref runs);
                return Task.FromResult<string?>($"Run #{count}");
            },
            objectivePrompt: "Check system");

        Assert.True(scheduler.Pause(recurringId));
        var manualState = await scheduler.TriggerNowAsync(recurringId);
        Assert.NotNull(manualState);
        Assert.Equal(ScheduledTaskStatus.Paused, manualState!.Status);
        Assert.False(manualState.Definition.Enabled);
        Assert.Equal("Run #1", manualState.LastOutput);
        Assert.Equal(2, scheduler.RunHistory.Count);

        Assert.True(scheduler.Resume(recurringId));
        Assert.Equal(ScheduledTaskStatus.Pending, scheduler.GetState(recurringId)!.Status);

        scheduler.Stop();
        Assert.True(scheduler.IsEmergencyStopped);
        await Assert.ThrowsAsync<RejectedRequest>(() => scheduler.TriggerNowAsync(recurringId));
    }

    [Fact]
    public void ObjectiveHubMapsRealToolPrefixesToAgentRolesAndTracksActiveAndQueuedObjectives()
    {
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.MapToolToRole("filesystem.write"));
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.MapToolToRole("file.create"));
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.MapToolToRole("project.patch"));
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.MapToolToRole("terminal.run"));
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.MapToolToRole("process.status"));
        Assert.Equal(AgentRoleKind.Browser, ObjectiveHub.MapToolToRole("browser.navigate"));
        Assert.Equal(AgentRoleKind.ComputerUse, ObjectiveHub.MapToolToRole("window.observe"));
        Assert.Equal(AgentRoleKind.ComputerUse, ObjectiveHub.MapToolToRole("ui.act"));
        Assert.Equal(AgentRoleKind.ComputerUse, ObjectiveHub.MapToolToRole("screen.observe"));
        Assert.Equal(AgentRoleKind.ComputerUse, ObjectiveHub.MapToolToRole("pointer.act"));
        Assert.Equal(AgentRoleKind.ComputerUse, ObjectiveHub.MapToolToRole("keyboard.act"));
        Assert.Equal(AgentRoleKind.Orchestrator, ObjectiveHub.MapToolToRole("memory.search"));
        Assert.Equal(AgentRoleKind.Orchestrator, ObjectiveHub.MapToolToRole("skill.save"));
        Assert.Equal(AgentRoleKind.Orchestrator, ObjectiveHub.MapToolToRole(null));

        using var hub = new ObjectiveHub(new PerformanceProfileController(PerformanceProfileKind.Lite));
        var emittedRoles = new List<AgentRoleKind>();
        hub.RoleActivityChanged += snap => emittedRoles.Add(snap.Role);

        var objId = Guid.NewGuid();
        hub.ReportTaskProgress(objId, "Test multi-role", new AgentProgress(1, null) { ActiveTool = "project.overview" });
        hub.ReportTaskProgress(objId, "Test multi-role", new AgentProgress(2, null) { ActiveTool = "ui.act" });
        hub.ReportTaskProgress(objId, "Test multi-role", new AgentProgress(3, null) { ActiveTool = "browser.inspect" });

        Assert.Contains(AgentRoleKind.Code, emittedRoles);
        Assert.Contains(AgentRoleKind.ComputerUse, emittedRoles);
        Assert.Contains(AgentRoleKind.Browser, emittedRoles);
        Assert.NotEmpty(hub.GetRoleActivitySnapshots());

        hub.ReportTaskCompleted(objId, "Test multi-role", new AgentOutcome(ExecutionStatus.ConversationalReply, "Done", "Done", []));
        Assert.Empty(hub.GetRoleActivitySnapshots());
        Assert.Equal(0, hub.ActiveCount);
        Assert.Equal(0, hub.QueuedCount);
        Assert.Empty(hub.GetActiveSnapshots());
        Assert.Equal(0, hub.ClearCompleted());
    }
}
