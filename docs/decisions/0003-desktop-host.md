# 0003. Use the WPF desktop as a second execution host

Accepted for Task 04 on 2026-11-30.

The x64 desktop executable composes the four production libraries. MainWindow owns one workspace view model. WPF views handle focus, keyboard input, the masked credential field, theme resources and trusted confirmation dialogs. The view model owns transient presentation state, provider connections, task lifetimes and the user side of the approval channel. Both hosts enter Core through ExecutionTask. The console remains usable independently.

A displayed conversation groups local messages, drafts and task history. Each submission sends the current instruction and opens a fresh bounded execution task. A workspace and its directory handles are opened lazily when the dispatcher resolves the file tool. The window admits one operation at a time. Provider work runs off the UI thread. A dispatcher timer reads immutable event snapshots during active execution, with a final read on completion. Only the tool's read-back evidence populates the evidence field.

The desktop starts in Ask Me. The mode menu requires a local click or keyboard action, and the Full Access confirmation defaults to No. Mode and provider changes are disabled during a request. The inspector renders the challenge's exact validated target, escaped arguments, risk, scope and decision. Approve issues a receipt for the challenge carried by that button. Security consumes the bound authorization once. Emergency stop cancels current work and latches admission closed. Starting a new conversation after the operation finishes clears the latch and restores Ask Me. Closing the window waits for cancellation and session disposal.

Provider profiles hold process-local connections and credential references. Settings clears the PasswordBox after Apply, on destination edits and when leaving the page. The active route is visible in the composer and settings. Applying a profile leaves it untested. Test connection uses the selected adapter's tool-free request. Replacing a profile revokes its previous credential reference and testing status. Managed secret strings are subject to garbage collection.

Local history, theme and profiles last for the process. Persistent credentials, background operation, global shortcuts, voice, projects, terminal and graphical tools require separate milestones. The desktop uses WPF's built-in Fluent controls, two resource palettes and original vector artwork. It adds no application NuGet dependencies. The single evaluation-marked WPF theme switch is isolated in App and covered by the desktop test.

For navigation and pane behavior, the design uses a persistent left workspace rail, a distinct settings destination and a collapsible execution pane. [Microsoft navigation guidance](https://learn.microsoft.com/en-us/windows/apps/design/controls/navigationview) · [Windows Terminal panes](https://learn.microsoft.com/en-us/windows/terminal/panes)

The [verification record](../PROJECT_STATE.md) includes build results, screenshots and instructions for the deferred live demonstration.
