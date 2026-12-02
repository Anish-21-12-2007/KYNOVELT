# 0002. Share one execution foundation with the console

Accepted in Task 03.

Move the existing provider adapters, reserved audio contracts and Windows file implementation into production libraries. Keep the original console and regression suite as normal clients of these libraries. Core owns dispatch and lifecycle, Security owns policy and user-issued receipts, Providers owns protocol/credential handling, and Tools owns the single reviewed Windows action.

The host grants a tool/resource pair through a trusted capability. Per-action authorization covers immutable validated details. A policy decision must be consumed before execution even when deterministic policy permits the action automatically. An in-memory task owns duplicate claims, limits and audit events. Independent read-back is the only current source of verified file evidence.

This keeps the console usable while a future WPF host can supply its own review channel and emergency-stop control. Windows interop stays beside the one tool that needs it. Create separate storage, Windows automation and desktop projects when there is implementation to own. Durable approvals, arbitrary commands, graphical automation, live provider evidence and voice remain outside this checkpoint.

[Project boundaries](../ARCHITECTURE.md) · [Permission matrix](../PERMISSIONS.md) · [Threat model](../THREAT_MODEL.md)
