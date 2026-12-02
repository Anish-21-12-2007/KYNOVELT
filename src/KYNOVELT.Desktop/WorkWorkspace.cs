using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private volatile TaskCompletionSource? workPause;

    public Command Work { get; }
    public Command OpenFloatingWork { get; }
    public Command SubmitWork { get; }
    public Command OpenFullWorkspace { get; }
    public event Action? FloatingWorkRequested;
    public bool InWorkMode => page == "Work" && ComputerUseEnabled;
    public bool WorkProviderReady => profile?.Config.Capabilities.NativeFunctions == true && profile.Connection is IAgentProvider;
    public string WorkModel => profile?.Label ?? "Select a model in Settings";
    public string ComposerPlaceholder => InWorkMode ? "Describe a task for KYNOVELT…" : "Message KYNOVELT…";
    public string WorkPauseLabel => paused ? "Resume" : "Pause";
    public bool ExtendedWorkBudget
    {
        get => behavior.ExtendedWorkBudget;
        set
        {
            if (Editable && behavior.ExtendedWorkBudget != value)
                UpdateBehavior(behavior with { ExtendedWorkBudget = value });
        }
    }

    private ExecutionBudget WorkExecutionBudget => ExtendedWorkBudget
        ? new(40, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(2))
        : new(24, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(2));

    private AgentLimits WorkAgentLimits => ExtendedWorkBudget
        ? new(MaxTurns: 24, MaxActions: 32, MaxFailures: 4)
        : new(MaxTurns: 14, MaxActions: 16, MaxFailures: 3);

    private void SelectWorkMode(bool work)
    {
        if (!Editable || (work && !ComputerUseEnabled)) return;
        if (behavior.PreferWorkMode != work && !UpdateBehavior(behavior with { PreferWorkMode = work })) return;
        if (InWorkMode != work) visionIntent = graphicalIntent = calculatorIntent = false;
        Navigate(work ? "Work" : "Conversation");
    }

    private void RequestFloatingWork()
    {
        if (!ComputerUseEnabled || closing) return;
        if (Editable) SelectWorkMode(true);
        FloatingWorkRequested?.Invoke();
    }

    private async Task WaitForWorkAvailabilityAsync(CancellationToken cancellation)
    {
        while (workPause is { } gate)
            await gate.Task.WaitAsync(cancellation).ConfigureAwait(false);
    }
}
