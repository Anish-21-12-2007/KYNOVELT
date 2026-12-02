using System.Collections.Frozen;
using KYNOVELT.Core;

namespace KYNOVELT.Security;

public sealed record ScopeGrant(string Tool, string ResourceScope);

// The composition root keeps this capability on the trusted interaction side.
// The dispatcher only receives Policy. Provider adapters receive neither object.
public sealed class UserAuthority
{
    private readonly SessionPolicy policy;
    public IActionPolicy Policy => policy;
    public UserAuthority(IEnumerable<ScopeGrant> grants, TimeProvider? clock = null)
    {
        var snapshot = grants.ToFrozenSet();
        policy = new SessionPolicy(new(() => snapshot), clock ?? TimeProvider.System);
    }

    // Defer opening a host-selected temporary workspace until a real tool needs it.
    public UserAuthority(Func<ScopeGrant> openWorkspaceGrant, TimeProvider? clock = null)
        => policy = new SessionPolicy(new(() => new[] { openWorkspaceGrant() }.ToFrozenSet()), clock ?? TimeProvider.System);

    public void ChangeMode(PermissionMode mode) => policy.ChangeMode(mode);
    public ApprovalResponse? Approve(ApprovalRequest request) => policy.Approve(request);

    private sealed class SessionPolicy(Lazy<FrozenSet<ScopeGrant>> grants, TimeProvider clock) : IActionPolicy
    {
        private readonly object gate = new();
        private PermissionMode mode = PermissionMode.AskMe;
        private readonly Dictionary<Guid, (ApprovalRequest Request, ApprovalResponse? Response)> pending = [];

        public void ChangeMode(PermissionMode next)
        {
            if (!Enum.IsDefined(next)) throw new ArgumentOutOfRangeException(nameof(next));
            lock (gate) { mode = next; pending.Clear(); }
        }

        public ApprovalRequest Evaluate(ActionBinding action, TimeSpan lifetime)
        {
            lock (gate)
            {
                var decision = PolicyDecision.Deny;
                if (lifetime > TimeSpan.Zero && Enum.IsDefined(action.Risk) &&
                    grants.Value.Contains(new ScopeGrant(action.Tool, action.Details.ResourceScope)))
                {
                    decision = (mode, action.Risk) switch
                    {
                        (PermissionMode.ApproveForMe, Risk.Routine) => PolicyDecision.Permit,
                        (PermissionMode.FullAccess, Risk.Routine or Risk.Sensitive) => PolicyDecision.Permit,
                        _ => PolicyDecision.Review
                    };
                }
                var request = new ApprovalRequest(Guid.NewGuid(), action, clock.GetUtcNow() + lifetime, decision, mode);
                if (decision != PolicyDecision.Deny) pending.Add(request.Challenge, (request, null));
                return request;
            }
        }

        public ApprovalResponse? Approve(ApprovalRequest request)
        {
            lock (gate)
            {
                if (request.Decision != PolicyDecision.Review || request.ExpiresAt <= clock.GetUtcNow() ||
                    !pending.TryGetValue(request.Challenge, out var entry) || entry.Request != request || entry.Response != null)
                    return null;
                var proof = new ApprovalResponse(Guid.NewGuid());
                pending[request.Challenge] = (request, proof);
                return proof;
            }
        }

        public bool Consume(ApprovalRequest request, ActionBinding action, ApprovalResponse? response)
        {
            lock (gate)
            {
                if (!pending.Remove(request.Challenge, out var entry) || entry.Request != request ||
                    request.Action != action || request.ExpiresAt <= clock.GetUtcNow()) return false;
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
