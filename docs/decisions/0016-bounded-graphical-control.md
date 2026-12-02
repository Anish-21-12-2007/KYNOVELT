# 0016. Bound graphical control to a window with known effects

Accepted for Task 10. [Graphical tools and verification](../GRAPHICAL_CONTROL.md)

## Context

Windows UI Automation can address a control without moving the pointer or typing into the foreground application. A control pattern and its label do not prove the effect of invoking an arbitrary app control. Coordinate and key injection also introduce a race between identifying the target and Windows delivering input. Opening either surface generally would permit GUI paths around AURA's established filesystem, terminal and account restrictions.

## Decision

1. Admit only one first-party practice window. Launch the installed app in its separate practice mode through AURA's existing pinned process infrastructure. Require an explicit session grant for the identified primary HWND. Hold process identity and match its unique instance marker, class and title. Reject foreign, replaced, hidden and inaccessible windows. Keep the secondary window outside the grant.
2. Limit inspection to an anchored UI Automation tree with bounded work and a fixed control contract. Bind opaque references to runtime identity, condition, position, pattern and observed state. Revalidate after approval. Use the shared dispatcher and policy for all model actions, and verify each known effect by reading resulting state separately. Preserve definite pre-effect rejections and cancellations in the dispatcher and keep in-flight failures unverified.
3. Use semantic patterns exclusively. Physical input, arbitrary focus changes and general application/system interactions stay disabled. Separate graphical objectives from existing file, project, terminal and application tool declarations. Native Codex retains its metadata-only boundary.
4. Expose `PrintWindow` client-area capture to trusted local preview only, with scope, affinity, geometry, DPI and bounded memory checks. Reject unsupported capture and blank frames. Keep pixels in memory. Task 11 requires a separately authorized image pipeline with mandatory exact-image and destination review before external transfer.
5. Use a single bounded MTA worker slot. Revoke and stop through the existing desktop lifecycle. End the owned practice process on emergency stop. An in-flight OS call may leave a completed effect or an uncertain outcome.

## Consequences

The verified production surface is six graphical tools scoped to first-party practice. Wider application support requires effect-specific allowlisting, explicit per-window grants, fresh evidence and testing across relevant Windows and integrity configurations. The architecture does not rely on changing system policy or installing a native helper or third-party dependency. [Permissions](../PERMISSIONS.md) · [Threat model](../THREAT_MODEL.md)
