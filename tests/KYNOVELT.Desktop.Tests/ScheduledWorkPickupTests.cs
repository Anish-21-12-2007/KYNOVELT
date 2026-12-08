using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private static SavedScheduledJob DueSchedule(string goal, bool pending = false) =>
        new(Guid.NewGuid(), "Private fixture reminder", "Every 1h", 3600, goal, true,
            NextDueUtc: DateTimeOffset.UtcNow.AddMinutes(-135), AwaitingPickup: pending);

    private static SavedScheduledJob[] ReadScheduleLedger(string root)
    {
        using var archive = ZipFile.OpenRead(Path.Combine(root, "workspace.kynovelt"));
        using var metadata = archive.GetEntry("state.json")!.Open();
        using var json = JsonDocument.Parse(metadata);
        var rows = json.RootElement.GetProperty("ScheduledJobs");
        foreach (var row in rows.EnumerateArray()) Assert.False(row.TryGetProperty("AutoExecute", out _));
        return rows.Deserialize<SavedScheduledJob[]>()!;
    }

    [Theory]
    [InlineData("/overview")]
    [InlineData("Prepare the private fixture report")]
    public Task ScheduledPickupLegacyAutoExecuteOnlyQueuesOnceAcrossRestarts(string goal) => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-legacy-");
        try
        {
            var job = DueSchedule(goal);
            var metadata = JsonSerializer.SerializeToNode(LocalState.Empty with { ScheduledJobs = [job] })!;
            metadata["ScheduledJobs"]![0]!["AutoExecute"] = true;
            using (var archive = ZipFile.Open(Path.Combine(root.FullName, "workspace.kynovelt"), ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("state.json").Open())) writer.Write(metadata.ToJsonString());

            var tray = new FakeTrayHost();
            var services = new BackgroundServices(() => tray, () => new FakeGlobalShortcutHost(), new InMemoryStartupRegistration(), () => new FakeSessionLifecycleSource());
            var provider = new AgentDesktopFixture((_, _) => Task.FromResult(new AgentReply("Offline fixture.", [])));
            using (var store = new LocalStore(root.FullName))
            await using (var vm = BackgroundDesktop(provider, store, services))
            {
                Assert.False(Assert.Single(store.State.ScheduledJobs!).AutoExecute);
                vm.ComputerUseEnabled = true;
                vm.SetPresentationState(WindowPresentationState.HiddenInTray);
                var row = Assert.Single(vm.ScheduledJobs);
                await AwaitScheduledPickup(row);
                string archivePath = Path.Combine(root.FullName, "workspace.kynovelt");
                var queuedBytes = File.ReadAllBytes(archivePath);
                await vm.Scheduler!.TriggerNowAsync(job.Id);
                Assert.Equal(queuedBytes, File.ReadAllBytes(archivePath));
                var persisted = Assert.Single(ReadScheduleLedger(root.FullName));
                Assert.True(persisted.AwaitingPickup);
                Assert.Equal(job.NextDueUtc, persisted.NextDueUtc);
                Assert.Equal(("Scheduled work is due", "Open Agents to review scheduled work."), Assert.Single(tray.Notifications));
                Assert.Empty(vm.Runs);
                Assert.Empty(vm.Input);
                Assert.Equal(0, provider.Calls);
            }

            using (var store = new LocalStore(root.FullName))
            await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store))
            {
                var row = Assert.Single(vm.ScheduledJobs);
                Assert.True(row.AwaitingPickup);
                Assert.Empty(vm.Input);
                Assert.Empty(vm.Runs);
                Assert.Equal("Ask Me", vm.ModeLabel);
                Assert.Null(vm.ActiveWorkspace);
                Assert.False(vm.AllowTerminalExecution);
                await vm.Scheduler!.TriggerNowAsync(row.FullId);
                Assert.DoesNotContain(vm.Notifications, note => note.Title == "Scheduled work is due");
                Assert.True(vm.DismissScheduledWork(row));
                Assert.False(vm.DismissScheduledWork(row));
                Assert.False(Assert.Single(ReadScheduleLedger(root.FullName)).AwaitingPickup);
            }
        }
        finally { root.Delete(true); }
    });

    private static async Task AwaitScheduledPickup(HudScheduledJobView row)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!row.AwaitingPickup) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public Task ScheduledPickupStagesExactlyOnceAndOnlyExplicitWorkSubmissionCanCreateTheFile() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-stage-");
        using var workspace = KYNOVELT.Tools.Workspace.Create();
        try
        {
            var job = DueSchedule("Create pickup-proof.txt", pending: true);
            var second = DueSchedule("A separate waiting objective", pending: true);
            var session = new FakeSessionLifecycleSource();
            var services = new BackgroundServices(() => new FakeTrayHost(), () => new FakeGlobalShortcutHost(), new InMemoryStartupRegistration(), () => session);
            int turns = 0;
            var provider = new AgentDesktopFixture((_, _) => Task.FromResult(++turns == 1
                ? new AgentReply("Offline file proposal", [new ToolRequest("pickup-create", "file.create", """{"fileName":"pickup-proof.txt","content":"Offline pickup proof."}""")])
                : new AgentReply("Offline fixture finished.", [])));
            using (var store = new LocalStore(root.FullName))
            {
                store.Save(LocalState.Empty with { ScheduledJobs = [job, second] });
                await using var vm = BackgroundDesktop(provider, store, services);
                vm.AgentsPage.Execute(null);
                var row = vm.ScheduledJobs.Single(item => item.FullId == job.Id);
                Assert.False(vm.PickUpScheduledWork(row, _ => throw new InvalidOperationException("No Work scope")));
                Assert.True(vm.GrantWorkspace(workspace.Root, writable: true));
                vm.Input = "Unsent fixture draft";
                Assert.False(vm.PickUpScheduledWork(row, _ => true));
                Assert.Equal("Unsent fixture draft", vm.Input);
                vm.Input = "";
                vm.BarInput = "Other composer draft";
                vm.SetPresentationState(WindowPresentationState.Minimized);
                Assert.False(vm.PickUpScheduledWork(row, _ => true));
                vm.SetPresentationState(WindowPresentationState.Foreground);
                session.RaiseLock();
                Assert.False(vm.PickUpScheduledWork(row, _ => true));
                session.RaiseUnlock();
                vm.TogglePause();
                Assert.False(vm.PickUpScheduledWork(row, _ => true));
                vm.TogglePause();
                Assert.False(vm.PickUpScheduledWork(row, _ => false));
                Assert.True(row.AwaitingPickup);
                Assert.True(vm.PickUpScheduledWork(row, reviewed => reviewed == job));
                Assert.True(vm.InWorkMode);
                Assert.Equal(job.Goal, vm.Input);
                Assert.Equal("Other composer draft", vm.BarInput);
                var persisted = ReadScheduleLedger(root.FullName).Single(item => item.Id == job.Id);
                Assert.False(persisted.AwaitingPickup);
                Assert.True(persisted.NextDueUtc > DateTimeOffset.UtcNow);
                Assert.Empty(vm.Runs);
                Assert.Equal(0, provider.Calls);

                var file = Path.Combine(workspace.Root, "pickup-proof.txt");
                var work = vm.SubmitComposerAsync();
                await WaitForReview(vm);
                Assert.False(vm.PickUpScheduledWork(vm.ScheduledJobs.Single(item => item.FullId == second.Id), _ => true));
                Assert.Single(vm.Runs);
                Assert.False(File.Exists(file));
                Assert.True(vm.Decide(vm.Pending, true));
                await work;
                Assert.Equal("Offline pickup proof.", File.ReadAllText(file));
                Assert.Equal("Verified", vm.Inspected!.State);
            }
            using var reopened = new LocalStore(root.FullName);
            await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: reopened);
            var consumed = restarted.ScheduledJobs.Single(item => item.FullId == job.Id);
            await restarted.Scheduler!.TriggerNowAsync(consumed.FullId);
            Assert.False(consumed.AwaitingPickup);
            Assert.Empty(restarted.Input);
            Assert.Empty(restarted.BarInput);
            Assert.Null(restarted.ActiveWorkspace);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task ScheduledPickupMissedWakeWhilePausedAndLegacyCursorMigrationAreDurable() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-wake-");
        try
        {
            using var store = new LocalStore(root.FullName);
            var missed = DueSchedule("Missed while away");
            var legacy = DueSchedule("Legacy interval") with { NextDueUtc = null };
            store.Save(LocalState.Empty with { ScheduledJobs = [missed, legacy] });
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store);
            var anchored = ReadScheduleLedger(root.FullName).Single(item => item.Id == legacy.Id);
            Assert.True(anchored.NextDueUtc > DateTimeOffset.UtcNow);
            vm.ComputerUseEnabled = true;
            vm.AgentsPage.Execute(null);
            vm.TogglePause();
            var row = vm.ScheduledJobs.Single(item => item.FullId == missed.Id);
            await AwaitScheduledPickup(row);
            Assert.Equal(ExecutionLifecycleState.Paused, vm.ExecutionState);
            Assert.False(vm.PickUpScheduledWork(row, _ => true));
            Assert.Empty(vm.Runs);
            var disk = ReadScheduleLedger(root.FullName);
            Assert.Equal(anchored, disk.Single(item => item.Id == legacy.Id));
            Assert.True(disk.Single(item => item.Id == missed.Id).AwaitingPickup);
            vm.TogglePause();
            vm.EmergencyStop();
            Assert.False(vm.PickUpScheduledWork(row, _ => true));
            Assert.True(row.AwaitingPickup);
            Assert.Empty(vm.Input);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task ScheduledPickupCrashAfterClaimRestoresNeitherDraftNorAuthority() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-crash-");
        using var workspace = KYNOVELT.Tools.Workspace.Create();
        try
        {
            string saved = Directory.CreateDirectory(Path.Combine(root.FullName, "saved")).FullName;
            string crashImage = Directory.CreateDirectory(Path.Combine(root.FullName, "committed-only")).FullName;
            using var store = new LocalStore(saved);
            var job = DueSchedule("Do not restore this draft", pending: true);
            store.Save(LocalState.Empty with { ScheduledJobs = [job] });
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store);
            Assert.True(vm.GrantWorkspace(workspace.Root, writable: true));
            vm.AgentsPage.Execute(null);
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            Assert.True(vm.PickUpScheduledWork(Assert.Single(vm.ScheduledJobs), _ => true));
            Assert.Equal(job.Goal, vm.Input);
            File.Copy(Path.Combine(saved, "workspace.kynovelt"), Path.Combine(crashImage, "workspace.kynovelt"));
            using var reopened = new LocalStore(crashImage);
            await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: reopened);
            var row = Assert.Single(restarted.ScheduledJobs);
            await restarted.Scheduler!.TriggerNowAsync(row.FullId);
            Assert.False(row.AwaitingPickup);
            Assert.Empty(restarted.Input);
            Assert.Empty(restarted.Runs);
            Assert.Equal("Ask Me", restarted.ModeLabel);
            Assert.Null(restarted.ActiveWorkspace);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task ScheduledPickupStorageFailureStaleReviewAndRemovalFailClosed() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-cancel-");
        try
        {
            var job = DueSchedule("Offline draft", pending: true);
            using var store = new LocalStore(root.FullName);
            store.Save(LocalState.Empty with { ScheduledJobs = [job] });
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store);
            vm.ComputerUseEnabled = true;
            vm.AgentsPage.Execute(null);
            var row = Assert.Single(vm.ScheduledJobs);
            using (File.Open(Path.Combine(root.FullName, "workspace.kynovelt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(vm.PickUpScheduledWork(row, _ => true));
                Assert.True(row.AwaitingPickup);
                Assert.True(vm.InAgents);
                Assert.Empty(vm.Input);
                vm.RemoveScheduledJob(row);
                Assert.Single(vm.ScheduledJobs);
            }
            Assert.False(vm.PickUpScheduledWork(row, _ => { row.Enabled = false; return true; }));
            Assert.False(row.AwaitingPickup);
            Assert.False(Assert.Single(ReadScheduleLedger(root.FullName)).Enabled);
            row.Enabled = true;
            await vm.Scheduler!.TriggerNowAsync(job.Id);
            Assert.False(row.AwaitingPickup);
            Assert.Empty(vm.Input);
            vm.EmergencyStop();
            Assert.False(vm.PickUpScheduledWork(row, _ => true));
            vm.RemoveScheduledJob(row);
            Assert.Empty(ReadScheduleLedger(root.FullName));
            Assert.Equal(ScheduledTaskStatus.Cancelled, vm.Scheduler.GetState(job.Id)!.Status);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task ScheduledPickupRejectsSessionAndPatternSecretsInAllScheduleMetadata() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-reminder-secrets-");
        try
        {
            using var store = new LocalStore(root.FullName);
            var provider = new AgentDesktopFixture((_, _) => throw new InvalidOperationException("No provider request expected."));
            string fixtureKey = Guid.NewGuid().ToString("N");
            await using var vm = BackgroundDesktop(provider, store, BackgroundServices.Headless(), fixtureKey);
            foreach (var value in new[] { fixtureKey, "Bearer abcdefghijklmnopqrstuvwxyz123456" })
            {
                foreach (var fields in new[] { (value, "Every 1h", "Draft"), ("Name", value, "Draft"), ("Name", "Every 1h", value) })
                {
                    (vm.NewJobName, vm.NewJobSchedule, vm.NewJobGoal) = fields;
                    vm.AddScheduledJobCommand.Execute(null);
                    Assert.Empty(vm.ScheduledJobs);
                    Assert.Empty(ReadScheduleLedger(root.FullName));
                }
            }
            Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
            { ScheduledJobs = [DueSchedule("Safe draft") with { ScheduleText = "Bearer abcdefghijklmnopqrstuvwxyz123456" }] }));
        }
        finally { root.Delete(true); }
    });
}
