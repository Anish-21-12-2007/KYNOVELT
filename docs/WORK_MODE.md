# Work Mode

Enable **Computer Use**, connect a model in Settings, and allow that model to propose local actions. Select **Work Mode** in the sidebar. Chat leaves native execution tools unavailable for ordinary replies. Work can ask for a sequence of authorized local actions, report progress and produce a final summary from the verified results. File and app permissions come from the workspace controls. The model cannot create or expand a grant.

## Floating window and background operation

Open **Floating Work window** to use the same task from a compact window. It displays the active model, permission mode, task progress and review status. It provides pause, resume, cancel, emergency stop and a link to the full review. The existing tray and the configurable Open shortcut use the floating window when Work Mode is preferred. A pending approval opens the full workspace. KYNOVELT preserves the Computer Use and Work Mode preferences and the optional extended budget across restarts. Target grants, receipts and in-flight jobs expire at shutdown. Pause stops at the next safe boundary, and the deadline still runs.

## Actions and limits

- Work can create, search, copy, move and edit bounded files in one explicitly selected workspace. Text sharing and recoverable removal retain their existing reviews. A task without a selected root gets an isolated writable scratch folder.
- ZIP tools create, inspect and extract archives with up to 128 entries, five levels and 8 MiB of archive or expanded data. They verify path safety, entry integrity and resulting bytes. Existing destinations, links, ambiguous paths and protected names are rejected.
- Windows app discovery finds direct executables and installed package identities. A launch needs the application session grant, approval of the exact catalog entry and any review required by the permission mode. Native Codex and Claude Code can launch in a visible console without model-selected arguments. The user operates these consoles. KYNOVELT closes owned processes when the session ends. The Windows Job Object supervises process lifetime and provides no filesystem or network isolation.
- Semantic graphical operations cover supported Standard Calculator arithmetic and the KYNOVELT practice window. Arbitrary desktop input, browser control, WhatsApp composition and sending, and unattended sharing are unavailable.
- A coding task can use approved workspace files, inspected project context and journaled edits. General project builds, tests, dependency installation, local servers and executable packaging remain unavailable to the model.

Standard Work budgets allow up to 14 provider turns, 16 actions and eight minutes. The extended option allows up to 24 turns, 32 actions and 15 minutes. Denied actions cannot execute. Repeated failures, cancellation or deadline exhaustion stop work. The controls and execution inspector show each approved action and its outcome.
