using System.Collections.Frozen;
using KYNOVELT.Core;

namespace KYNOVELT.Security;

public sealed record ScopeGrant(string Tool, string ResourceScope);

// Shared by the trusted host's task authorities for this desktop session only.
public sealed class SessionApplicationApprovals
{
    private readonly object gate = new();
    private readonly HashSet<(string Scope, string Target, string Payload)> launches = [];

    internal static bool CanRemember(ActionBinding action) =>
        action.Tool == "application.launch" && action.Risk == Risk.Routine;

    internal bool Contains(ActionBinding action)
    {
        lock (gate) return launches.Contains(Key(action));
    }

    internal void Add(ActionBinding action)
    {
        lock (gate) launches.Add(Key(action));
    }

    public void Clear()
    {
        lock (gate) launches.Clear();
    }

    private static (string, string, string) Key(ActionBinding action) =>
        (action.Details.ResourceScope, action.Details.Target, action.Details.Payload);
}

public sealed record SessionCapabilityFlags(
    bool AllowTerminalExecution = false,
    bool ShareTerminalOutput = false,
    bool AllowApplicationControl = false,
    bool AllowDeveloperToolchain = false,
    bool AllowBuildAndTest = false,
    bool AllowBrowserAutomation = false);

// The composition root keeps this capability on the trusted interaction side.
// The dispatcher only receives Policy. Provider adapters receive neither object.
public sealed class UserAuthority
{
    private readonly SessionPolicy policy;
    public IActionPolicy Policy => policy;
    public PermissionMode CurrentMode => policy.CurrentMode;
    public SessionCapabilityFlags Capabilities => policy.Capabilities;

    public UserAuthority(IEnumerable<ScopeGrant> grants, TimeProvider? clock = null,
        SessionApplicationApprovals? applicationApprovals = null)
    {
        var snapshot = grants.ToFrozenSet();
        policy = new SessionPolicy(new(() => snapshot), clock ?? TimeProvider.System, applicationApprovals);
    }

    // Defer opening a host-selected temporary workspace until a real tool needs it.
    public UserAuthority(Func<ScopeGrant> openWorkspaceGrant, TimeProvider? clock = null)
        => policy = new SessionPolicy(new(() => new[] { openWorkspaceGrant() }.ToFrozenSet()), clock ?? TimeProvider.System);

    public void ChangeMode(PermissionMode mode, bool ownerOverride = false) => policy.ChangeMode(mode, ownerOverride);
    public ApprovalResponse? Approve(ApprovalRequest request) => policy.Approve(request);
    public bool CanRememberApplication(ActionBinding action) => SessionApplicationApprovals.CanRemember(action);
    public ApprovalResponse? ApproveApplicationForSession(ApprovalRequest request) =>
        policy.Approve(request, rememberApplication: true);
    public void UpdateCapabilities(SessionCapabilityFlags capabilities) => policy.UpdateCapabilities(capabilities);
    public void Grant(ScopeGrant grant) => policy.Grant(grant);
    public void Revoke(ScopeGrant grant) => policy.Revoke(grant);
    public void ReplaceGrants(IEnumerable<ScopeGrant> grants) => policy.ReplaceGrants(grants);

    private sealed class SessionPolicy(Lazy<FrozenSet<ScopeGrant>> initialGrants, TimeProvider clock,
        SessionApplicationApprovals? applicationApprovals = null) : IActionPolicy
    {
        private readonly object gate = new();
        private PermissionMode mode = PermissionMode.AskMe;
        private SessionCapabilityFlags capabilities = new();
        private HashSet<ScopeGrant>? mutableGrants;
        private readonly Dictionary<Guid, (ApprovalRequest Request, ApprovalResponse? Response)> pending = [];

        public PermissionMode CurrentMode { get { lock (gate) return mode; } }
        public SessionCapabilityFlags Capabilities { get { lock (gate) return capabilities; } }

        private HashSet<ScopeGrant> EnsureGrantsLocked() =>
            mutableGrants ??= [.. initialGrants.Value];

        public void UpdateCapabilities(SessionCapabilityFlags next)
        {
            ArgumentNullException.ThrowIfNull(next);
            lock (gate) capabilities = next;
        }

        public void Grant(ScopeGrant grant)
        {
            ArgumentNullException.ThrowIfNull(grant);
            lock (gate) EnsureGrantsLocked().Add(grant);
        }

        public void Revoke(ScopeGrant grant)
        {
            ArgumentNullException.ThrowIfNull(grant);
            lock (gate) EnsureGrantsLocked().Remove(grant);
        }

        public void ReplaceGrants(IEnumerable<ScopeGrant> next)
        {
            ArgumentNullException.ThrowIfNull(next);
            var copy = next.ToHashSet();
            lock (gate) mutableGrants = copy;
        }

        private bool owner;
        public void ChangeMode(PermissionMode next, bool ownerOverride)
        {
            if (!Enum.IsDefined(next)) throw new ArgumentOutOfRangeException(nameof(next));
            lock (gate) { mode = next; owner = next == PermissionMode.FullAccess && ownerOverride; pending.Clear(); }
        }

        public ApprovalRequest Evaluate(ActionBinding action, TimeSpan lifetime)
        {
            lock (gate)
            {
                var decision = PolicyDecision.Deny;
                var activeGrants = mutableGrants ?? (IReadOnlySet<ScopeGrant>)initialGrants.Value;
                if (lifetime > TimeSpan.Zero && Enum.IsDefined(action.Risk) &&
                    activeGrants.Contains(new ScopeGrant(action.Tool, action.Details.ResourceScope)))
                {
                    decision = (mode, action.Risk) switch
                    {
                        (PermissionMode.FullAccess, Risk.HighImpact) when owner &&
                            (action.Tool is "application.launch" or "application.close" or "keyboard.act" or "pointer.act" ||
                             action.Tool.StartsWith("desktop.", StringComparison.Ordinal) ||
                             action.Tool.StartsWith("window.", StringComparison.Ordinal) ||
                             action.Tool.StartsWith("cli.", StringComparison.Ordinal) ||
                             action.Tool.StartsWith("fs.", StringComparison.Ordinal)) => PolicyDecision.Permit,
                        (PermissionMode.ApproveForMe, Risk.Routine) => PolicyDecision.Permit,
                        (PermissionMode.FullAccess, Risk.Routine or Risk.Sensitive) => PolicyDecision.Permit,
                        _ => PolicyDecision.Review
                    };
                    if (SessionApplicationApprovals.CanRemember(action) && applicationApprovals?.Contains(action) == true)
                        decision = PolicyDecision.Permit;
                }
                var request = new ApprovalRequest(Guid.NewGuid(), action, clock.GetUtcNow() + lifetime, decision, mode);
                if (decision != PolicyDecision.Deny) pending.Add(request.Challenge, (request, null));
                return request;
            }
        }

        public ApprovalResponse? Approve(ApprovalRequest request, bool rememberApplication = false)
        {
            lock (gate)
            {
                if (request.Decision != PolicyDecision.Review || request.ExpiresAt <= clock.GetUtcNow() ||
                    !pending.TryGetValue(request.Challenge, out var entry) || entry.Request != request || entry.Response != null ||
                    rememberApplication && (applicationApprovals == null || !SessionApplicationApprovals.CanRemember(request.Action)))
                    return null;
                var proof = new ApprovalResponse(Guid.NewGuid());
                pending[request.Challenge] = (request, proof);
                if (rememberApplication) applicationApprovals!.Add(request.Action);
                return proof;
            }
        }

        public bool Consume(ApprovalRequest request, ActionBinding action, ApprovalResponse? response)
        {
            lock (gate)
            {
                if (!pending.Remove(request.Challenge, out var entry) || entry.Request != request ||
                    request.Action != action || request.ExpiresAt <= clock.GetUtcNow()) return false;
                var activeGrants = mutableGrants ?? (IReadOnlySet<ScopeGrant>)initialGrants.Value;
                if (!activeGrants.Contains(new ScopeGrant(action.Tool, action.Details.ResourceScope))) return false;
                return request.Decision switch
                {
                    PolicyDecision.Permit => response is null,
                    PolicyDecision.Review => response != null && response == entry.Response,
                    _ => false
                };
            }
        }

        public void Close(ApprovalRequest request) { lock (gate) pending.Remove(request.Challenge); }
    }
}
