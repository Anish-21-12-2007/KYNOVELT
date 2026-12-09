# Attended Work: synthetic field repair

`AttendedWork.dll` prepares three synthetic files and checks the final files directly from disk. The optional window uses the regular WPF workspace, trusted picker and dispatcher; it does not select a grant, sign in, submit the prefilled objective or answer reviews. Neither building the solution nor running xUnit starts this diagnostic.

## Offline setup and expected failure

Use Windows x64, .NET 10, fixed local NTFS, and the **same standard user and temporary directory** for all commands. From the solution root, build Release as usual (`dotnet build KYNOVELT.slnx -c Release`). For a default build, these commands resolve the actual output directories. For a staged build, set the three paths to its actual output directories instead; never mix builds or pass the same directory for both roles.

```powershell
$desktopDir = (Resolve-Path 'src/KYNOVELT.Desktop/bin/Release/net10.0-windows').Path
$testDir = (Resolve-Path 'tests/KYNOVELT.Desktop.Tests/bin/Release/net10.0-windows').Path
$checkerDir = (Resolve-Path 'tests/Fixtures/AttendedWork/bin/Release/net10.0-windows').Path
$runner = Join-Path $testDir 'KYNOVELT.Desktop.Tests.dll'
$checker = Join-Path $checkerDir 'AttendedWork.dll'

dotnet $runner --attended-work pins $desktopDir $testDir
if ($LASTEXITCODE -ne 0) { throw 'Build pins did not match; stop here.' }
$prepared = @(dotnet $checker prepare)
if ($LASTEXITCODE -ne 0 -or $prepared[0] -notmatch '^Session: ([0-9a-f]{32})$') { throw 'Preparation failed.' }
$sessionId = $Matches[1]
$prepared
dotnet $checker check $sessionId
if ($LASTEXITCODE -ne 1) { throw 'The untouched fixture must fail the independent check.' }
```

`pins` compares SHA-256 for the seven first-party libraries in the running host and **both explicit output directories**, plus the test entry assembly against the test output. Missing, mismatched or unsafe files stop the host (exit `3`). This establishes byte equality, not publisher trust or provider access. Use builds you trust. `open` repeats the checks and holds the files read-only for the run. `prepare`, `pins` and `check` need no account, window or network request.

`prepare` prints the **only** folder to grant: `<temp>\KYNOVELT-field-<session>\field`. It contains `observations.json`, `station.css` and an intentionally broken `index.html`. The initial `check` must return `1`: the two inputs are unchanged, but the link and summary are wrong or missing. Never put personal files, a key, or a source checkout into this fixture.

## Separately authorized live attempt

Use an unlocked, dedicated desktop with a **disposable standard Windows and browser profile**. Close other test hosts and do not run foreground tests concurrently. The fixture isolates KYNOVELT state; the official OAuth flow opens the system browser and cannot clear an existing browser's cookies. Do not use a personal browser profile. Live sign-in or inference may consume the selected ChatGPT account's allowance. Destinations are `https://auth.openai.com` for authorization and tokens, `https://api.openai.com/v1/models` for discovery, and `https://api.openai.com/v1/responses` for inference. No API key is needed or accepted for this diagnostic.

Only after the operator agrees, set a future **UTC** deadline (at most one hour). Run this command in the same PowerShell session:

```powershell
$deadline = [DateTime]::UtcNow.AddMinutes(20).ToString("yyyy-MM-ddTHH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
dotnet $runner --attended-work open $desktopDir $testDir $sessionId $deadline
```

1. In **Settings**, use the official ChatGPT browser sign-in, choose the intended eligible model, enable its local actions and select it. Keep **Ask Me**. Do not supply credentials on the command line, in chat, or in a witness. Do not enable other tools, voice, history sharing or other window grants.
2. In **Projects**, use the **read/write** picker for the exact `field` folder printed by `prepare`, not its parent. Choose **Work** and inspect the prefilled objective before submitting it yourself. Mismatched grants or leaving Ask Me trigger an emergency stop; the fixture never approves a replacement.
3. Review each disclosure, destination, path and change in the production inspector. Deny unexpected proposals; use **Emergency Stop** if anything is unclear. The deadline requests a stop and exit; it cannot undo a verified effect or recall a prior transfer. Close the window completely when done.
4. Run `dotnet $checker check $sessionId` again. Exit `0` certifies only that the unchanged input hashes, saved stylesheet link, exact four-file set and independently calculated station/count/total/median match. Exit `1` means the result is missing, wrong, unreadable, or host cleanup is incomplete. A closed window, HTTP 200 or a model's claim is not a passing disk check.

## Evidence and disposal

`witness.txt` is create-new, **outside** `field`, in the session directory. It contains bounded host events: timestamps, fixed destination, model digest, task/action IDs, allowlisted tool/status labels and transport codes/counts. It is an observation, not a transcript or proof of operator identity. It does not contain prompts, replies, OAuth details, credentials, file contents, pixels or account labels. Use a fresh `prepare` for another attempt.

The application store and WebView profile live under that session's `.private`, outside the grant. Credential remembering is disabled. On exit the host removes the isolated store first, then the private directory. If the process or machine is forcibly terminated, do not reuse that session or distribute its directory: after the host exits, discard the disposable profile, or remove **only that session's** `.private` and dispose of its separate browser profile. `check` fails while `.private` exists. Keep only the redacted witness, the offline result and any intended synthetic files; never archive auth or browser state.
