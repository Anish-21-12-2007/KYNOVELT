using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed record CodexProbe(CodexAppServer? Session, string Status, string? Path, string? Version);

internal sealed partial class WorkspaceViewModel
{
    private readonly Func<CancellationToken, Task<CodexProbe>> probeCodex;
    private CodexAppServer? codexSession;
    private Task codexShutdown = Task.CompletedTask;
    private string codexStatus = "Check for a supported Windows installation and start an isolated app-server session.";
    private string? codexPath, codexVersion, codexDeviceCode, codexUsage;
    private CodexAccount codexAccount = new(false, null);
    private IReadOnlyList<CodexModel> codexModels = [];
    private CodexModel? selectedCodexModel;
    private string? selectedCodexEffort;

    public string CodexStatus => codexStatus;
    public string? CodexPath => codexPath;
    public string? CodexVersion => codexVersion;
    public bool HasCodexPath => codexPath != null;
    public bool HasCodexVersion => codexVersion != null;
    public string? CodexUsage => codexUsage;
    public string? CodexDeviceCode => codexDeviceCode;
    public bool HasCodexDeviceCode => codexDeviceCode != null && !stopped;
    public string CodexAccountStatus => codexAccount.Connected && codexSession is { Closed: false }
        ? $"ChatGPT connected{(codexAccount.Plan is { } plan ? $" · {plan}" : "")} · session only"
        : "ChatGPT disconnected";
    public bool CanProbeCodex => Editable && !stopped && codexShutdown.IsCompleted && codexSession is not { Closed: false };
    public bool CanConnectCodex => Editable && !stopped && !codexAccount.Connected && codexSession is { Closed: false };
    public bool CanCheckCodexUsage => Editable && !stopped && codexAccount.Connected && codexSession is { Closed: false };
    public bool CanDisconnectCodex => Editable && codexSession != null;
    public bool HasCodexModels => codexModels.Count != 0;
    public IReadOnlyList<CodexModel> CodexModels => codexModels;
    public IReadOnlyList<string> CodexEfforts => selectedCodexModel?.Efforts ?? [];
    public CodexModel? SelectedCodexModel
    {
        get => selectedCodexModel;
        set
        {
            if (value == null || !codexModels.Contains(value) || !Set(ref selectedCodexModel, value)) return;
            selectedCodexEffort = value.DefaultEffort;
            Changed(nameof(CodexEfforts));
            Changed(nameof(SelectedCodexEffort));
        }
    }
    public string? SelectedCodexEffort
    {
        get => selectedCodexEffort;
        set
        {
            if (value != null && CodexEfforts.Contains(value)) Set(ref selectedCodexEffort, value);
        }
    }

    internal Task InspectCodexAsync()
    {
        ui.VerifyAccess();
        if (!CanProbeCodex) return Task.CompletedTask;
        return operation = RunCodexAsync("Checking Codex app-server", async token =>
        {
            if (codexSession != null) await CloseCodexAsync();
            var probe = await probeCodex(token);
            codexPath = probe.Path;
            codexVersion = probe.Version;
            codexStatus = probe.Status;
            codexSession = probe.Session;
            token.ThrowIfCancellationRequested();
            if (probe.Session == null) return;
            codexAccount = await probe.Session.ReadAccountAsync(token);
            if (codexAccount.Connected)
                throw new IOException("A new Codex session must start disconnected.");
            codexModels = await probe.Session.ListModelsAsync(token);
            _ = ObserveCodexExitAsync(probe.Session);
        });
    }

    private async Task<CodexProbe> ProbeInstalledCodexAsync(CancellationToken token)
    {
        if (store == null) return new(null, "KYNOVELT’s local data directory is unavailable.", null, null);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var found = await Task.Run(() => CodexInstallation.Discover(roaming), token);
        token.ThrowIfCancellationRequested();
        if (found.Executable == null)
            return new(null, found.RejectedPath == null ? "Supported Codex executable unavailable." :
                "Codex executable found. Its identity does not match the supported release.", found.RejectedPath, null);
        codexPath = found.Executable.Path;
        codexVersion = CodexInstallation.SupportedVersion;
        Refresh();
        var session = await Task.Run(() => CodexAppServer.StartAsync(found.Executable, store.RootDirectory, token), token);
        return new(session, "App-server initialized over local stdio.", found.Executable.Path, CodexInstallation.SupportedVersion);
    }

    internal Task ConnectCodexAsync()
    {
        ui.VerifyAccess();
        if (!CanConnectCodex) return Task.CompletedTask;
        var session = codexSession!;
        return operation = RunCodexAsync("Connecting Codex account", async token =>
        {
            CodexDeviceLogin? login = null;
            try
            {
                login = await session.StartLoginAsync(token);
                token.ThrowIfCancellationRequested();
                codexStatus = "Waiting for browser authorization.";
                codexDeviceCode = login.UserCode;
                Refresh();
                bool completed = await session.WaitForLoginAsync(login, token);
                token.ThrowIfCancellationRequested();
                codexAccount = await session.ReadAccountAsync(token);
                codexStatus = completed && codexAccount.Connected ? "Codex reported a connected account." :
                    "Codex sign-in did not complete. Check account and device sign-in eligibility with OpenAI.";
                if (!completed || !codexAccount.Connected) await CloseCodexAsync();
            }
            catch (OperationCanceledException) when (login != null && !session.Closed)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await session.CancelLoginAsync(login, deadline.Token); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
                throw;
            }
            finally { codexDeviceCode = null; }
        });
    }

    internal void OpenCodexVerificationPage()
    {
        ui.VerifyAccess();
        if (!HasCodexDeviceCode) return;
        OpenCodexPage(CodexAppServer.DeviceVerificationUrl);
    }

    internal void OpenCodexInstallGuide() => OpenCodexPage("https://learn.chatgpt.com/docs/cli");

    private void OpenCodexPage(string officialUrl)
    {
        ui.VerifyAccess();
        try { using var browser = Process.Start(new ProcessStartInfo(officialUrl) { UseShellExecute = true }); }
        catch (Win32Exception) { codexStatus = "The default browser could not be opened. Visit the displayed OpenAI address."; Refresh(); }
    }

    internal Task CheckCodexUsageAsync()
    {
        ui.VerifyAccess();
        if (!CanCheckCodexUsage) return Task.CompletedTask;
        var session = codexSession!;
        return operation = RunCodexAsync("Checking Codex usage", async token =>
        {
            var result = await session.ReadUsageAsync(token);
            codexUsage = result.LimitReached ? "Codex reports a usage limit." : result.OrdinaryUsageAllowed == false ?
                "Codex reports ordinary usage is unavailable for this account." : "Codex usage snapshot received.";
            if (result.PrimaryPercent is int primary) codexUsage += $" Primary window used {primary}%.";
            if (result.SecondaryPercent is int secondary) codexUsage += $" Secondary window used {secondary}%.";
        });
    }

    internal Task DisconnectCodexAsync()
    {
        ui.VerifyAccess();
        if (!CanDisconnectCodex) return Task.CompletedTask;
        var session = codexSession!;
        return operation = RunCodexAsync("Disconnecting Codex", async token =>
        {
            if (codexAccount.Connected && !session.Closed) await session.LogoutAsync(token);
            await CloseCodexAsync();
            codexStatus = "Codex session closed.";
        });
    }

    private async Task RunCodexAsync(string activityLabel, Func<CancellationToken, Task> body)
    {
        Begin(activityLabel);
        var token = cancel!.Token;
        try { await body(token); }
        catch (OperationCanceledException)
        {
            await CloseCodexAsync();
            codexStatus = "Codex operation cancelled. Session closed.";
        }
        catch (CodexRpcException e)
        {
            await CloseCodexAsync();
            codexStatus = e.Message;
        }
        catch (CodexRpcRejectedException e)
        {
            await CloseCodexAsync();
            codexStatus = e.Message;
        }
        catch (Exception e) when (e is IOException or RejectedRequest or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            await CloseCodexAsync();
            codexStatus = "Codex operation unavailable. The isolated session was closed.";
        }
        finally { End(); }
    }

    private async Task ObserveCodexExitAsync(CodexAppServer session)
    {
        await session.TransportCompletion;
        if (codexSession != session || closing) return;
        codexStatus = "Codex app-server disconnected.";
        codexShutdown = CloseCodexAsync();
        Refresh();
        await codexShutdown;
        Refresh();
    }

    private async Task CloseCodexAsync()
    {
        var session = codexSession;
        codexSession = null;
        codexAccount = new(false, null);
        codexModels = [];
        selectedCodexModel = null;
        selectedCodexEffort = null;
        codexUsage = codexDeviceCode = null;
        if (session != null) await session.DisposeAsync();
    }

    private void StopCodex()
    {
        if (codexSession == null) return;
        codexStatus = "Codex session stopped.";
        codexSession.StopImmediately();
        codexShutdown = CloseCodexAsync();
    }
}
