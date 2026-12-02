# 0020. Ship typed Calculator effects and a reviewed second vision observation

Accepted in Task 13A. [Release capability matrix](../RELEASE_READINESS.md)

## Decision

1. Windows Calculator gets one typed, Sensitive arithmetic action using the existing dispatcher and policy. Bind the Microsoft package executable, hosted frame, content HWND and actual Standard-mode UI Automation contract. Scope grants come from the foreground host and never persist. Limit button invocations, revalidate before input and verify the clear and result states independently.
2. Keep semantic interaction for proven controls. The Windows input stream cannot guarantee that a physical input event goes only to the reviewed target. Notepad file and document state lacks a verified effect boundary. Keep physical input, arbitrary controls and other apps outside the supported surface.
3. Default to one vision capture. For an explicitly opted-in objective, permit one second observation only after a verified first effect. Use fresh content, metadata, target references, exact request digest and HighImpact review. Prior image bytes and provider replies do not enter the next request. Keep a single task timeline and shared deadline. Revoke graphical scope when AURA leaves foreground presentation or Windows invalidates the session or display.
4. Keep repository inspection, patch read-back and deterministic terminal diagnostics. Fixed build arguments and Windows Job Objects do not isolate indirect project code. No trusted execution exception is added to the agent or local host in this cutoff. Keep native turns blocked because Codex policy-dependent approvals do not mediate every action already allowed by a native profile.

## Constraints

The Calculator staging sequence can be interrupted by app or user activity. In-flight UI Automation remains cooperative and a completed effect cannot be reversed by stopping. A changed UI layout, packaging model or locale can be unsupported. Neither the second screenshot nor the provider's prose grants action authority. Live provider validation and release packaging stay separately scoped. [Graphical boundary](0016-bounded-graphical-control.md) · [Reviewed observations](0017-reviewed-vision-observations.md) · [Project runtime containment](0013-git-and-build-containment.md)
