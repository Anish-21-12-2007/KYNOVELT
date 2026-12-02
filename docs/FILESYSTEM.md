# Workspace tools and recovery

## Choose an authorized workspace

Open **Workspaces** and use the Windows folder picker for a read-only or read/write grant. The selected physical NTFS directory applies to new objectives. You can keep up to 12 roots in memory and remove or switch the selection. An objective uses one root. A grant, the share setting, approval receipts and active tasks do not resume after restart. With no selected root, Work Mode uses a new isolated, writable scratch workspace for the objective. Earlier create-only tools retain their original behavior. The Windows picker starts at the known Desktop or Documents folder. Moving files between independently granted roots is unavailable. Read-only excludes all write tool declarations.

The folder panel lists permitted local entries. It shows selected entry size and timestamp and opens supported text locally. Opening a preview does not contact the model. Enable the share option to let a model propose **file.read**. KYNOVELT then asks for approval of the exact file and line range and shows the provider's HTTPS destination. Each approval covers one page. Verified listing and metadata feedback can include relative filenames, sizes, timestamps and an eligible file hash. Only the selected provider receives feedback for the current objective. A model can quote an approved page in its reply, which becomes part of the local conversation.

## Registered tools

Native function names replace the dot with an underscore in provider requests. Every path is relative to the active workspace. Use a slash or backslash between plain components. The single argument path "." applies only to listing and search. Fields marked optional have defaults. Unknown and duplicate fields fail validation.

| Tool | Arguments | Risk | Independent check |
| --- | --- | --- | --- |
| file.create | fileName, content | Routine | Reopen exclusive creation and compare bytes |
| file.read | path, startLine and lineCount optional | High impact | Check reviewed object, encoding, line range and byte bound |
| file.metadata | path | Routine | Read identity, size and timestamp by handle, hash up to 8 MiB |
| file.search | path, optional name substring, extension, depth, limit, minBytes, maxBytes, modifiedAfter | Routine | Open each observed result by handle and verify the scoped entry |
| file.edit | path, sha256, mode (append or replace), content | Sensitive | Compare reviewed hash and identity, retain previous object, reopen replacement and compare bytes |
| file.copy | path, destination | Sensitive | Reopen destination and compare a fresh source fingerprint |
| file.move, file.rename | path, destination | Sensitive | Reopen destination, match source identity and fingerprint, check original absence |
| file.trash | path | High impact | Check original absence and verified object in recovery |
| directory.create | path | Routine | Reopen created identity and confirm an empty directory |
| directory.list | path, limit optional | Routine | Validate position and enumerate bounded observed entries |
| directory.copy | path, destination | Sensitive | Compare independently observed relative trees and file hashes |
| directory.move, directory.rename | path, destination | Sensitive | Match moved identity and subtree fingerprint and check original absence |
| directory.trash | path | High impact | Check original absence and validate the stored tree and journal |
| archive.create | path, destination | Sensitive | Create a bounded ZIP, reopen it and match the independent decompressed manifest against the source |
| archive.inspect | path | Sensitive | Verify entry paths and CRCs. Return bounded filenames only |
| archive.extract | path, destination | Sensitive | Reopen the new directory tree and verify ZIP paths and file hashes |
| filesystem.recover | recoveryId | High impact | Match the record's workspace and current state, reopen the result and match the original fingerprint |

Rename stays in the same parent and rejects case-only changes. Parents must already exist. Copies and moves reject occupied destinations and copies into descendants. Tree copies copy names and ordinary file bytes. ACLs, ownership, timestamps and special filesystem metadata are outside the copy guarantee. KYNOVELT never exposes permanent deletion as a tool.

### Bounds and unsupported objects

- Fixed local NTFS volumes, at most 240 characters per absolute tool path, 12 workspace-relative components, ASCII child name rules inherited from the original create tool. UNC, mounted reparse volumes, device paths, aliases, traversal, ADS syntax, case-sensitive directories, reparse points, multiply linked files, offline and encrypted objects are excluded. The allowlist is deliberately conservative.
- New text and edit input are limited to 16 KiB UTF-8. Existing text is limited to 256 KiB and must be strict UTF-8 or BOM-marked UTF-16 LE/BE. A page returns at most 100 lines and about 3,000 characters. Binary or suspected credentials are withheld. Secret detection is heuristic and cannot recognize every format or transformed value. Hidden or authentication-like names and known credential stores are excluded.
- Search examines at most 1,000 entries, up to five levels and 30 results. Provider feedback may contain fewer entries to stay within its serialized result limit. These are verified observations, with inaccessible and unsupported entries skipped. Local browsing shows up to 80 immediate entries.
- File copy and directory transfer/storage are bounded to 8 MiB of ordinary file data. Directory operations support at most 128 entries and five levels below the source. Links, protected names and additional streams cause tree mutations to fail closed. The default agent budget remains 8 turns, 8 actions and 5 minutes. Validation and operation cancellation deadlines are 10 and 15 seconds. Native filesystem calls can finish after cancellation. No later actions are admitted after stop. A partially created or moved object remains in place for the user to inspect.
- The original console continues to expose one create-only tool. Providers use the existing dynamic native function declarations and correlated continuation. KYNOVELT's live provider tests remain deferred.

## Restore and retain records

KYNOVELT uses an app-managed area instead of the Windows Recycle Bin. This keeps a stable recovery ID, verified object location and explicit conflict checks. Records are under the per-user KYNOVELT directory in the recovery subdirectory. Edit and trash require the recovery area's volume. Moves and renames within the active root record the verified new location. Availability is checked against the physical workspace identity, stored fingerprint, current object and name collision. To request restoration without a provider, select an available record and choose **Review restoration**. That dispatches the same high-impact action and asks for a separate approval. Task 09's `project.patch` commits exclusively through the same shared `FilesystemExecution.CommitJournaledFileEdit` path (`RecoveryJournal` + `WindowsEntries.Rename` + independent verification) and preserves `RecoveryId` in `ToolFeedback.From` for `ProjectChangeTracker` and `filesystem.recover`. [Coding workspace](CODING_WORKSPACE.md)

Edit uses two no-overwrite renames. The existing object goes to the recovery area, then the already flushed staged file takes the original name if still vacant. Windows rejected atomic replacement while the target was held without delete sharing. Releasing that protection would allow another application to substitute a different file just before replacement. KYNOVELT instead preserves the prior object and refuses to overwrite a competing entry. This sequence has a short name gap and can leave a pending record after interruption. Each rename is atomic. The two-step edit is not atomic as a whole. Recovery of an edit retains a displaced copy until trusted cleanup.

The journal persists intent, verified availability and restored status through flushed, separately published marker files. It stores task and operation IDs, paths, object identities, hashes and timestamps. It has 32 slots and rejects new journaled actions when full. Clear restored history to release those slots and retired edit copies. This confirmed UI action leaves pending and available records intact. Clear stored app data leaves recovery files intact. KYNOVELT does not automatically reverse operations, resolve pending effects or discard recoverable data. Same-user and administrator access remains possible. Recovery contents can contain user data and have the underlying Windows permissions of their objects.

A pending record can be reviewed for restoration if the original path is vacant and the saved object still matches its initial identity and fingerprint. An interrupted restoration is marked separately and needs manual inspection. A tree can change concurrently in child entries that Windows allows other applications to open. KYNOVELT compares the pre-approved fingerprint before committing and independently reopens the destination afterward. It reports partial or changed results as unverified. [Handle-relative open](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntcreatefile) · [Handle-relative rename](https://learn.microsoft.com/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_rename_information)
