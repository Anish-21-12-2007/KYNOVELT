# 0015. Restrict native Codex to app-server account and catalog operations

Accepted for Task 09A. [Integration guide and verified protocol](../NATIVE_CODEX.md)

## Context

The official app-server separates process initialization, account, catalog and coding RPCs. Codex emits approval requests for selected operations under its own approval policy. Actions already permitted by its sandbox can execute without an AURA approval. The protocol exposes experimental host tools, yet a host-tool request controls only that invocation. The tested Windows build and official security documentation do not establish a complete per-action interception boundary for native filesystem, shell, network, external tools or child agents. [App-server protocol](https://learn.chatgpt.com/docs/app-server) · [Windows sandbox modes](https://learn.chatgpt.com/docs/windows/windows-sandbox)

## Decision

1. Run the verified native Windows x64 npm executable from Codex `0.172.0` with a fixed digest and direct suspended launch. Use stdio with experimental APIs disabled. Restrict the owned Job Object to one process and close it on failure or emergency stop.
2. Use isolated per-session directories and allowlisted environment variables. Verify effective configuration before offering account controls. Delegate explicit device-flow sign-in to the child and official browser. Require the in-memory credential store and reject conflicting managed configuration. Keep Task 06A OAuth and all BYOK credentials in their existing boundaries.
3. Expose only account, usage and model catalog management. Keep native turns and every project, filesystem, shell and external-tool RPC out of production. Reject server requests without delegating authority. Keep model and effort selection session-only. A catalog entry is evidence of listing.
4. Preserve AURA's workspace dispatcher, recovery journal, immutable approvals and independent read-back. Keep `ICodingTaskRunner` available as a contract until a release can prove read and side-effect mediation for the complete native tool surface. Test lifecycle and patch mapping with a synthetic stdio peer outside production.

## Consequences

This is Level B connectivity. The app can start and stop a verified native app-server and expose the supported account and catalog protocol. Native code generation and execution are gated on additional authorization and isolation evidence. No Windows settings, binaries, provider billing route or execution tools are added by the integration. [Original Task 09A boundary](0014-task09a-coding-agent-boundary.md) · [AURA threat model](../THREAT_MODEL.md)
