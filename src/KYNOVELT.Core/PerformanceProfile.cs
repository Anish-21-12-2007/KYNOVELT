namespace KYNOVELT.Core;

public enum PerformanceProfileKind
{
    Lite = 0,
    Balanced = 1,
    Ultra = 2
}

public sealed record PerformanceBudget(
    PerformanceProfileKind Profile,
    int MaxConcurrentObjectives,
    int CaptureMaxWidth,
    int CaptureMaxHeight,
    int CaptureFps,
    int UiOrOrbFps,
    TimeSpan MetricsPollInterval,
    TimeSpan SchedulerPollInterval,
    int MaxContextBytes,
    int MaxOutputBytes,
    int MaxAgentTurns,
    int MaxAgentActions,
    bool EnableWebGlOrb)
{
    public static PerformanceBudget Lite { get; } = new(
        Profile: PerformanceProfileKind.Lite,
        MaxConcurrentObjectives: 1,
        CaptureMaxWidth: 800,
        CaptureMaxHeight: 600,
        CaptureFps: 2,
        UiOrOrbFps: 15,
        MetricsPollInterval: TimeSpan.FromMilliseconds(3000),
        SchedulerPollInterval: TimeSpan.FromMilliseconds(5000),
        MaxContextBytes: 64 * 1024,
        MaxOutputBytes: 32 * 1024,
        MaxAgentTurns: 6,
        MaxAgentActions: 8,
        EnableWebGlOrb: false);

    public static PerformanceBudget Balanced { get; } = new(
        Profile: PerformanceProfileKind.Balanced,
        MaxConcurrentObjectives: 3,
        CaptureMaxWidth: 1200,
        CaptureMaxHeight: 800,
        CaptureFps: 5,
        UiOrOrbFps: 30,
        MetricsPollInterval: TimeSpan.FromMilliseconds(1500),
        SchedulerPollInterval: TimeSpan.FromMilliseconds(2000),
        MaxContextBytes: 192 * 1024,
        MaxOutputBytes: 96 * 1024,
        MaxAgentTurns: 12,
        MaxAgentActions: 16,
        EnableWebGlOrb: true);

    public static PerformanceBudget Ultra { get; } = new(
        Profile: PerformanceProfileKind.Ultra,
        MaxConcurrentObjectives: 5,
        CaptureMaxWidth: 1920,
        CaptureMaxHeight: 1080,
        CaptureFps: 12,
        UiOrOrbFps: 60,
        MetricsPollInterval: TimeSpan.FromMilliseconds(750),
        SchedulerPollInterval: TimeSpan.FromMilliseconds(1000),
        MaxContextBytes: 384 * 1024,
        MaxOutputBytes: 192 * 1024,
        MaxAgentTurns: 20,
        MaxAgentActions: 32,
        EnableWebGlOrb: true);

    public static PerformanceBudget For(PerformanceProfileKind kind) => kind switch
    {
        PerformanceProfileKind.Lite => Lite,
        PerformanceProfileKind.Balanced => Balanced,
        PerformanceProfileKind.Ultra => Ultra,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public AgentLimits ToAgentLimits(int maxFailures = 2) =>
        new(MaxAgentTurns, MaxAgentActions, maxFailures, MaxContextBytes, MaxOutputBytes);
}

public sealed class PerformanceProfileController
{
    private readonly object gate = new();
    private PerformanceBudget budget;

    public PerformanceProfileController(PerformanceProfileKind initial = PerformanceProfileKind.Balanced)
    {
        budget = PerformanceBudget.For(initial);
    }

    public PerformanceProfileKind Current
    {
        get { lock (gate) return budget.Profile; }
    }

    public PerformanceBudget Budget
    {
        get { lock (gate) return budget; }
    }

    public event Action<PerformanceBudget>? ProfileChanged;

    public void SetProfile(PerformanceProfileKind kind)
    {
        var next = PerformanceBudget.For(kind);
        lock (gate)
        {
            if (budget.Profile == kind) return;
            budget = next;
        }
        ProfileChanged?.Invoke(next);
    }
}
