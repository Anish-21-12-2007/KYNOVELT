# Editor and typed project CLI

## Open and edit a workspace

1. In **Projects**, choose **Open read-only project** or **Open read/write project**. A recent project is only a shortcut to the trusted chooser; it grants nothing by itself. Open **Editor** from the sidebar or **Open in editor** from the saved source preview.
2. Expand the bounded file tree and open a file with Enter or double-click. Project search scans authorized content without contacting a provider. Open a match to jump to its line. The source pane supports Ctrl+F, Go to line, syntax coloring for recognized languages, undo and separate open tabs. Opening a file again or selecting **Check disk** checks its identity and digest.
3. **Preview changes** shows the exact bounded diff. **Review & save** requests a HighImpact approval, including in Full Access. A changed draft invalidates its prepared preview. The dispatcher reopens the reviewed version, rechecks the file/parent identities and SHA-256, journals the old file and independently reads back the replacement and backup. Find the verified change and protected recovery in **Projects → Changes**.
4. Dirty tabs are session-only and marked in the tab strip. **Reload** and **Close tab** ask before discarding them; save or discard them before switching workspace or conversation. An external edit, replacement, write failure or canceled review does not replace a draft. If the disk changed, compare your draft separately, then explicitly reload before preparing another save. A normal exit warns about unsaved drafts; OS termination or power loss does not restore them.

The editor handles up to eight open documents, each at most 256 KiB on disk. It preserves UTF-8 (with or without BOM) and BOM-marked UTF-16, plus uniform LF, CRLF or CR. Unsupported binaries/encodings, protected files, hard links, alternate streams and suspected credentials are withheld. Mixed line endings are view-only. A change too large to review without truncation does not save. The editor is for bounded source changes, not a language server, merge engine, IDE or general-purpose binary viewer.

## Preview a saved page

Open a saved `.html` or `.htm` entry in Editor and choose **Website preview**. A read-only project grant is sufficient. Save or discard pending edits first. If the entry changed on disk, use **Check disk** and reload before opening the preview.

The pane lists the reachable saved pages and reports local link, fragment and asset findings for the entry folder. Use the **Page** selector to switch the browser view, **Refresh** to check and render the saved files again, or **Open in a separate window** for a larger preview and full read-back. On narrow windows, close the preview to return to the source. **Emergency stop** revokes the preview and stops the workspace.

The private WebView2 renderer shows a bounded static copy, including eligible linked stylesheets and raster images. The site report and the browser read-back are separate. The preview omits scripts, forms, frames and external navigation. Interactive pages, external destinations and deployment need their own verification. Preview requires the installed Microsoft Edge WebView2 Runtime. [Workflow evidence](WEBSITE_WORKFLOW_VERIFICATION.md)

## Work with a model

Use **Ask in Work** with a tool-capable profile to describe a coding objective. This does not turn on Computer Use, grant a window, or give the provider the contents of local tabs. Model-driven reads and patches use the existing Work registry, project digest/identity checks, journal, permission modes and verified outcomes. Where the policy requires review, the in-scope patch must fit the complete diff review. The new `editor.save` tool is local-only and is never declared to a model.

Select one or more saved lines in Editor, then **Select lines for context**. In **Projects → Git & context**, inspect the selected ranges and enable sharing for the next objective. The host reads bounded saved source, not editor drafts, and asks to share the actual attributed snapshot with the selected HTTPS destination. Declining does not send the selected project snapshot. The existing limits, per-objective opt-in, filtering and provider restrictions still apply.

## Typed CLI

Open **Editor → Typed CLI**. It uses the current trusted project root, one exact typed operation per task, the same dispatcher/policy and execution inspector, and no provider. Commands are not shell strings. An argument is a literal search query or workspace-relative path, not an expression, option list or script.

| Command | Output |
| --- | --- |
| `overview` | Project markers, bounded indexed-file count and disabled build/test policy. |
| `search <literal text>` | Bounded scrubbed file/line/preview results and scan limits. |
| `git-status` | Read-only local status, supported branch/inventory and bounded recent history. |
| `git-diff [path]` | Audited working-tree diff, optionally for a supported workspace-relative path. |
| `git-diff-staged [path]` | Audited staged diff, without modifying the index. |
| `validate <path>` | Static local JSON or supported MSBuild XML syntax validation. It does not evaluate MSBuild or run targets. |

Use the shared Cancel and Emergency Stop controls. Search and diff keep their existing HighImpact classification even for local CLI output. Results and recent commands stay in memory under the current workspace; the task history retains status/evidence, not CLI output or drafts. Git output is bounded and scrubbed by the existing service. Its Job Object manages process lifetime only. No shell, arbitrary process launch, project build/test, package manager, remote Git or native Codex turns are enabled by Editor or CLI. [Architecture and containment](CODING_WORKSPACE.md)
