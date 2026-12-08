# Work Mode

## Continuing and correcting a task

Work can pause and ask you for a missing detail through the execution inspector. The **Waiting for your answer** card shows the question and the selected provider’s HTTPS destination. **Send answer** continues the same task. **End task**, Cancel and Emergency Stop clear the pending answer. Use **Answer in workspace** if the request appears in the floating Work bar.

The answer is task input. When Work proposes an action after receiving it, the application still evaluates that action against the current grant and permission mode. The inspector records that you answered. The answer form and model question are transient. Use it for task details and leave passwords or keys in their official sign-in fields.

During a model-driven task, **Progress** shows the current phase and the number of independently verified actions. **Revise task** in either composer queues a correction in the same conversation. It cancels the prior execution and its review, waits for it to settle, and starts the revised instruction with a fresh task identity. Already executed actions remain in the inspector. A revision cannot undo a completed effect. Use **Pause** to hold the next provider turn or action and **Cancel** to end the task. Exact approvals remain in the foreground workspace.

When the model proposes completion checks, compare every requested outcome with the displayed list. A text check compares exact UTF-8 bytes. An archive check compares its entries with its source folder. Review unsupported requirements as part of the same list. If the model omits a requirement, deny that review and submit a correction. Work shows the host's objective result alongside the action history. Use **Send recent chat context** for conversational follow-ups within the same thread. Select an authorized workspace to revisit files in a separately submitted task.

## Create and check a static site

Open a writable project and ask in Work for a static site with an entry page and a matching ZIP. Work can check the saved local references and propose repairs before packaging. In **Ask Me**, approve each file or archive action you want to run. The website check asks for an exact destination-bound diagnostics review in every permission mode. Confirm that the final review covers the site's local references and the archive comparison. In Editor, open the resulting entry and choose **Website preview** to inspect the saved pages. [Website verification](WEBSITE_WORKFLOW_VERIFICATION.md) · [Editor guide](EDITOR_AND_TYPED_CLI.md#preview-a-saved-page)

Turn on **Computer Use** to open the floating Work bar. From a conversation this also opens Work Mode in the main window. Type a natural-language job for a connected model with native functions enabled, or pick a local command from **Commands**. The bar and the main composer keep separate drafts. The same dispatcher enforces the current session grants, permission mode, immutable reviews and independent verification on both routes.

## Using the bar

The bar opens without taking keyboard focus. It stays above ordinary windows while the workspace is minimized or in the tray. Restoring the workspace returns the bar to normal window stacking. Drag its heading to move it. **Hide** dismisses it until you minimize the workspace, choose **Show work bar**, open KYNOVELT from the tray, or use its registered Open shortcut. Explicitly reopening the bar focuses its input. **Run task** and **Ctrl+Enter** submit from the bar, including while the main window is minimized or showing Settings.

**Review pending action in workspace** (alongside a concise pending action summary on the bar) opens the full review with the target and arguments. A hidden or minimized workspace cannot approve an action. The bar shows the current step, verified count, outcome, permission mode and model. Pause takes effect between steps; an action already admitted can finish. Cancel interrupts the current task. Emergency stop also blocks new requests until a new conversation. Turning Computer Use off hides the bar. The Computer Use preference survives restart. Workspace, terminal, app and graphical grants expire on exit.

If the Work bar or inspector says **Waiting for window focus**, bring the named enrolled application forward and leave it active. The task pauses for up to 30 seconds. Once Windows confirms the target, KYNOVELT discards the old input and asks the model to observe again. Review the new action when prompted. Cancel and Emergency Stop are available throughout. [Foreground verification](TASK_18C2_VERIFICATION.md)

## Local commands

Local commands can run without a configured account and use no model allowance. Choose a specific workspace for file operations. Ask Me reviews each step of a multi-step command. A failure or denial stops the remaining steps; verified files from previous steps are retained.

| Example | Operation |
| --- | --- |
| `/starter web Meridian` | Create a folder and native starter files, create its ZIP, then decompress and verify the archive. Templates are web, dotnet, python, javascript and typescript. |
| `/zip Meridian` | Create and verify a new sibling ZIP, then inspect its entries. |
| `/inspect Meridian.zip` | Verify the archive. Bounded entry names are available in the execution inspector. |
| `/validate package.json` | Check local JSON syntax. A .csproj, .props or .targets file gets an XML syntax and root check with DTDs and external resolution disabled. Files are capped at 256 KiB. |
| `/check project` or `/check git-status` | Inspect the selected project or run its hardened read-only Git status operation. |
| `/check dotnet-sdks` | Run an enabled, pinned catalog command. Inspect captured output in Terminal. Node version is available when the supported native installation is present. |
| `/open Character Map` | Open a session-approved catalog app or focus its matching tracked process. Use the exact app ID for ambiguous names. |
| `/calc 7 * 6` | Enter an expression on the authorized Standard Calculator window and verify the displayed result. The supported operators are +, -, *, and / (exact integer division) with integer operands from 0 through 99. |

## Actions and limits

- Work can create, search, copy, move and edit bounded files in one explicitly selected workspace. Text sharing and recoverable removal retain their existing reviews. A task without a selected root gets an isolated writable scratch folder.
- ZIP tools create, inspect and extract archives with up to 128 entries, five levels and 8 MiB of archive or expanded data. They verify path safety, entry integrity and resulting bytes. Existing destinations, links, ambiguous paths and protected names are rejected.
- Windows app discovery finds direct executables and installed package identities. A launch needs the application session grant, approval of the exact catalog entry and any review required by the permission mode. Native Codex and Claude Code can launch in a visible console without model-selected arguments. The user operates these consoles. KYNOVELT closes owned processes when the session ends. The Windows Job Object supervises process lifetime and provides no filesystem or network isolation.
- Semantic graphical operations cover supported Standard Calculator arithmetic and the KYNOVELT practice window. Arbitrary desktop input, browser control, WhatsApp composition and sending, and unattended sharing are unavailable.
- A coding task can use approved workspace files, inspected project context and journaled edits. General project builds, tests, dependency installation, local servers and executable packaging remain unavailable to the model.

Standard Work budgets allow up to 14 provider turns, 16 actions and eight minutes. The extended option allows up to 24 turns, 32 actions and 15 minutes. Denied actions cannot execute. Repeated failures, cancellation or deadline exhaustion stop work. The controls and execution inspector show each approved action and its outcome.
