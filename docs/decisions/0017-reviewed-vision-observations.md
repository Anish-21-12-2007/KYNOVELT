# 0017. Bind visual observations to reviewed provider requests

Accepted for Task 11. [Vision guide](../VISION_CONTROL.md)

## Context

Task 10 verifies an owned practice window and known semantic effects. Client-area pixels may contain sensitive data or hostile instructions. Multimodal provider support differs by exact route and model. A provider response has no authority over capture, sharing or execution.

## Decision

1. Capture one approved practice client area per explicit vision objective. Record process and window identity, current client geometry, DPI, timestamps, image metadata and a bounded UI Automation snapshot. Assert consistent controls and geometry across capture. Use a bounded PNG and mask the known sample text rectangle locally. Keep image and raw visual response in task memory. Reject capture on protected, changed, unsupported or stale targets.
2. Route a trusted image-sharing action through the shared dispatcher with HighImpact risk. Show the actual final PNG and destination. Bind scope, task, observation, profile, model, destination, exact immutable image and request digest. Mint a one-use image receipt after revalidating current target state. Check it at serialization and transport. The model never receives this tool. Cancellation and expiry invalidate unfinished review and stop subsequent transfers.
3. Keep text requests unchanged. Use the existing BYOK adapters and explicit exact-model image capability. Route inline image inputs locally. Reject unsupported routes and keep ChatGPT plan image input disabled while support remains unverified. Provider selection and billing remain under trusted control.
4. Treat pixel and accessibility content as untrusted. Ground each proposal in a current opaque observation and a known accessibility reference. Enforce registration, policy, approval and independent effect verification as before. Allow one request and one effect. A later observation needs a fresh user submission and another image review.
5. Continue the practice-window boundary. The deterministic mask covers one known control. General visual secret detection, autonomous third-party clicks, physical input and background capture remain outside the verified surface.

## Consequences

The same task, policy and verifier continue to own effects. The vision request contributes bounded image data and a proposal. An identical payload cannot reuse its prior receipt after transport begins. Expiry and state checks reduce stale decisions. A concurrent window change or response lost after transmission can still make delivery or effect uncertain. Native or third-party application scope requires a separately proven effect and privacy contract. [Windows graphical boundary](0016-bounded-graphical-control.md) · [Threat model](../THREAT_MODEL.md)
