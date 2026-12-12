using System.IO;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    // Explicit slash commands are local user input. They never enter a provider request.
    private Task SubmitLocalCommand(string instruction, bool fromBar = false)
    {
        ui.VerifyAccess();
        if (!InWorkMode || !CanRunWork(instruction, fromBar)) return Task.CompletedTask;
        if (ContainsSessionSecret(instruction))
        {
            if (Input == instruction) Input = "";
            Feedback = "Input contained a session credential and was discarded.";
            return Task.CompletedTask;
        }
        try
        {
            var steps = PlanLocalCommand(instruction.Trim(), out var tools, out var grant);
            if (!fromBar) Input = "";
            return operation = RunLocalStepsAsync(instruction.Trim(), steps, tools, grant);
        }
        catch (RejectedRequest ex) { Feedback = ex.Message; return Task.CompletedTask; }
    }

    private List<ToolRequest> PlanLocalCommand(string instruction, out IToolRegistry tools, out string grant)
    {
        var parts = instruction.Split(' ', 2, StringSplitOptions.TrimEntries);
        var verb = parts[0].ToLowerInvariant();
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]) || instruction.Length > 256 ||
            instruction.Any(char.IsControl))
            throw new RejectedRequest("Use /starter web Name, /zip folder, /inspect archive.zip, /validate file, /calc 7 * 6, /open app or /check command-id.");

        var argument = parts[1];
        var steps = new List<ToolRequest>();
        void Add(string name, object args) => steps.Add(new($"local-{steps.Count + 1}", name, JsonSerializer.Serialize(args)));
        if (verb == "/calc")
        {
            if (!ForegroundGraphics || !calculatorAuthorized || calculator is not { IsDisposed: false } target)
                throw new RejectedRequest("Authorize Standard Calculator in the foreground Computer Use panel first.");
            var expression = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (expression.Length != 3 || !int.TryParse(expression[0], out var left) || !int.TryParse(expression[2], out var right))
                throw new RejectedRequest("Use /calc 7 * 6 with two integers from 0 through 99.");
            var operation = expression[1] switch { "+" => "add", "-" => "subtract", "*" => "multiply", "/" => "divide",
                _ => throw new RejectedRequest("Use +, -, * or / for Calculator.") };
            grant = target.Scope;
            tools = new RegisteredTools((CalculatorTool.Definition, () => new CalculatorTool(target, graphicalWorker)));
            Add("ui.calculate", new { left, operation, right });
            return steps;
        }
        if (verb == "/check" && argument is "project" or "git-status")
        {
            var projectRoot = ActiveWorkspace ?? throw new RejectedRequest("Choose a workspace to check its project.");
            grant = projectRoot.Root;
            tools = ProjectTool.Register(projectRoot, recoveryJournal, processRegistry, commandCatalog, knownCredential: ContainsSessionSecret);
            Add(argument == "project" ? "project.overview" : "project.git_status", new { });
            return steps;
        }
        if (verb is "/open" or "/check")
        {
            bool app = verb == "/open";
            bool fullLaunch = app && mode == PermissionMode.FullAccess && ComputerUseEnabled &&
                CurrentComputerUseCapabilities.CanMutate && CompanionDesktopAvailable;
            if (app && !fullLaunch && !AllowApplicationControl || !app && !AllowTerminalExecution)
                throw new RejectedRequest(app ? "Enable application control and approve an app in Terminal & Apps." :
                    "Enable terminal execution in Terminal & Apps first.");
            // Each supported command or application already pins its installation directory.
            string terminal = ActiveWorkspace?.Root ?? "terminal://catalog";
            grant = app ? "applications://approved" : terminal;
            var catalog = applicationCatalog;
            if (fullLaunch)
            {
                catalog.IncludePathApplication(argument);
                if (catalog.Find(argument) is { } requested && TerminalTool.IsRoutineLaunch(requested, fullAccess: true))
                    catalog = new ApplicationCatalog([requested with { ApprovedByUser = true, AllowArguments = false }]);
            }
            tools = TerminalTool.Register(processRegistry, commandCatalog, catalog, terminal, "applications://approved",
                ActiveWorkspace?.Root, knownCredential: ContainsSessionSecret, includeTerminalTools: !app, includeApplicationTools: app);
            if (app)
            {
                var entry = catalog.Find(argument);
                if (entry is not { Available: true, ApprovedByUser: true })
                    throw new RejectedRequest("Enable application control, discover installed apps and approve the exact target in Terminal & Apps.");
                var running = TrackedProcesses.FirstOrDefault(p => p.IsApplication && p.CommandOrAppId == entry.Id &&
                    p.LifecycleState == "Running" && p.ExecutableSha256 == entry.Sha256);
                if (running != null)
                    Add("application.focus", new { auraProcessId = running.AuraProcessId.ToString() });
                else Add("application.launch", new { appId = entry.Id });
            }
            else Add("terminal.run", new { commandId = argument });
            return steps;
        }

        if (verb is not ("/starter" or "/zip" or "/inspect" or "/validate"))
            throw new RejectedRequest("Unknown local command. Use /starter, /zip, /inspect, /validate, /calc, /open or /check.");
        var scope = ActiveWorkspace ?? throw new RejectedRequest("Choose a workspace folder for this local command.");
        if (verb is not ("/inspect" or "/validate") && !scope.Writable) throw new RejectedRequest("Choose a writable workspace for this command.");
        tools = FilesystemTool.Register(scope, knownCredential: ContainsSessionSecret, includeArchives: true, includeManifestValidation: true);
        grant = scope.Root;
        if (verb is "/inspect" or "/validate")
        {
            Add(verb == "/inspect" ? "archive.inspect" : "file.validate_manifest", new { path = argument });
            return steps;
        }
        if (verb == "/starter")
        {
            var project = argument.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (project.Length != 2 || project[0] is not ("web" or "dotnet" or "python" or "javascript" or "typescript") ||
                project[1].Length is < 1 or > 48 || !char.IsAsciiLetter(project[1][0]) ||
                !project[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new RejectedRequest("Use /starter <web|dotnet|python|javascript|typescript> <name>. Start the name with a letter and use letters, numbers, hyphens or underscores.");
            argument = project[1];
            Add("directory.create", new { path = argument });
            foreach (var file in ProjectDetector.BuildStarterFiles(argument, project[0]))
                Add("file.create", new { fileName = Path.Combine(argument, file.Leaf), content = file.Content });
        }
        scope.Resolve(argument);
        Add("archive.create", new { path = argument, destination = argument + ".zip" });
        Add("archive.inspect", new { path = argument + ".zip" });
        return steps;
    }

    private async Task<ToolResult?> RunLocalStepsAsync(string instruction, IReadOnlyList<ToolRequest> steps, IToolRegistry tools,
        string grant, bool refreshProject = true, bool recordConversation = true)
    {
        var owner = new UserAuthority(steps.Select(s => new ScopeGrant(s.Name, grant)).Distinct());
        owner.ChangeMode(mode);
        using var task = new ExecutionTask(tools, new ObservedPolicy(owner.Policy, ObserveProposal), this, WorkExecutionBudget);
        using var deadline = new CancellationTokenSource(WorkExecutionBudget.Duration);
        activeGraphicalWork = dedicatedGraphicalWork = steps[0].Name == CalculatorTool.Definition.Name;
        Begin("Starting local task");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel!.Token, deadline.Token);
        authority = owner;
        execution = task;
        if (recordConversation)
        {
            if (Empty) thread.Title = instruction.Length <= 32 ? instruction : instruction[..32] + "…";
            thread.Messages.Add(new("You", instruction));
        }
        var run = new RunItem(instruction, "Local command", task.Id) { State = "Running", Plan = string.Join(" → ", steps.Select(s => s.Name)) };
        thread.Session.Start(run, acceptsRevisions: false);
        inspected = run;
        Runs.Insert(0, run);
        thread.Runs.Add(run);
        Feedback = "";
        pulse.Start();
        Refresh();
        int verified = 0;
        ToolResult? last = null;
        bool trackProject = recordConversation || steps.Any(step => step.Name == ProjectEditorSave.Definition.Name);
        try
        {
            foreach (var step in steps)
            {
                await WaitForWorkAvailabilityAsync(linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                run.Progress = $"Step {verified + 1} of {steps.Count} · {step.Name}";
                var result = await Task.Run(() => task.DispatchAsync(step, linked.Token));
                last = result;
                ReadEvents();
                var action = new AgentAction(step.Name, result);
                ApplyAction(run, action);
                if (result.Status == ExecutionStatus.Verified && step.Name == "archive.inspect" && result.ModelData != null)
                    run.Step(action.Id, action.Name).Detail += "\nEntries: " + string.Join(", ", JsonSerializer.Deserialize<string[]>(result.ModelData) ?? []);
                if (ActiveWorkspace is { } ws && trackProject)
                    RecordSessionProjectAction(ws.Root, action);
                run.State = result.Status.ToString();
                run.Detail = result.Message;
                if (result.Status != ExecutionStatus.Verified) break;
                verified++;
            }
            if (verified == steps.Count && task.State == TaskState.Active) task.Complete();
        }
        catch (OperationCanceledException)
        {
            var status = deadline.IsCancellationRequested ? ExecutionStatus.LimitReached : ExecutionStatus.Cancelled;
            last = new(status, "Local task interrupted.");
            run.State = status.ToString(); run.Detail = last.Message;
        }
        catch (Exception)
        {
            last = new(ExecutionStatus.Unverified, "The local task ended unexpectedly. Inspect its steps before retrying.");
            run.State = "Unverified"; run.Detail = last.Message;
        }
        finally
        {
            pulse.Stop();
            activeGraphicalWork = dedicatedGraphicalWork = false;
            run.Progress = $"{verified} of {steps.Count} steps verified";
            run.Finished = DateTimeOffset.UtcNow;
            if (recordConversation) thread.Messages.Add(new("Execution · " + run.DisplayState, run.Progress + ". " + run.Detail));
            else
            {
                run.Proposal = "";
                foreach (var step in run.Steps) step.Preview = "";
            }
            pending = null; answer = null; authority = null; execution = null;
            if (ActiveWorkspace is { } ws && trackProject)
            {
                RecordSessionProjectEvents(ws.Root, task.Events);
                if (refreshProject) LoadProjectSnapshotCore(ws);
                else RefreshProjectChanges();
            }
            thread.Session.Finish(run);
            WriteLocal(Snapshot());
            End();
        }
        return last;
    }
}
