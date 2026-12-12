using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private readonly ChatGptOAuth chatGptOAuth;
    private readonly ChatGptPlanClient chatGptPlan;
    private ChatGptRegistration? chatGptSelected;
    private ChatGptModel? chatGptModel;
    private Guid chatGptHost;
    private bool chatGptStoreError;
    private bool rememberChatGpt;
    private bool enableChatGptTools = true;
    private bool isSigningInChatGpt;
    private string? pendingChatGptSignInUrl;
    private string copyChatGptSignInLinkLabel = "Copy sign-in link";
    private DataObject? copiedChatGptSignInLink;
    private DispatcherTimer? copyChatGptSignInLinkTimer;
    private Command? copyChatGptSignInLinkCommand;

    private string chatGptNotice = "";
    private SessionProfile? chatGptProfile;
    private Command? quickContinueChatGptCommand;
    private Command? manageChatGptUsageCommand;
    private Command? refreshChatGptModelsCommand;
    private Command? useChatGptCommand;

    public event Action? ChatGptWelcomeRequested;
    public ObservableCollection<ChatGptRegistration> ChatGptAccounts { get; } = [];
    public ObservableCollection<ChatGptModel> ChatGptModels { get; } = [];
    public Command QuickContinueChatGptCommand => quickContinueChatGptCommand ??= new(QuickContinueChatGpt, () => CanConnectChatGpt);
    public Command ManageChatGptUsageCommand => manageChatGptUsageCommand ??= new(OpenChatGptUsage);
    public Command RefreshChatGptModelsCommand => refreshChatGptModelsCommand ??= new(() => _ = RefreshChatGptModelsAsync(), () => CanRefreshChatGpt);
    public Command UseChatGptCommand => useChatGptCommand ??= new(UseChatGpt, () => CanSelectChatGptModel);
    public IEnumerable<SessionProfile> ApiProfiles => Profiles.Where(p => !p.IsChatGpt);
    public SessionProfile? ActiveApiProfile
    {
        get => profile?.IsChatGpt == false ? profile : null;
        set => ActiveProfile = value;
    }
    public ChatGptRegistration? ChatGptSelected
    {
        get => chatGptSelected;
        set
        {
            if (!Editable || chatGptSelected == value) return;
            chatGptSelected = value;
            RememberChatGpt = false;
            ResetPlanModel();
            ChatGptNotice = "";
            Refresh();
        }
    }

    public ChatGptModel? ChatGptSelectedModel
    {
        get => chatGptModel;
        set
        {
            if (!Editable || chatGptModel == value) return;
            chatGptModel = value;
            SyncReasoningEffortFromModel(value?.SupportedEfforts, value?.DefaultEffort);
            Refresh();
        }
    }
    public string ChatGptDiagnosticReport => chatGptOAuth.Diagnostics.Report() +
        $"\nLocal status: registrationSelected={chatGptSelected != null} planGranted={chatGptSelected?.Account.Tokens?.AllowsPlan == true}" +
        $" modelSelected={chatGptModel != null} inferenceVerified={chatGptModel != null && chatGptSelected?.VerifiedModel == chatGptModel.Slug}" +
        $" signInAvailable={CanConnectChatGpt} storageReady={store != null && !store.NeedsReset && !chatGptStoreError}";
    public bool RememberChatGpt { get => rememberChatGpt; set => Set(ref rememberChatGpt, value); }
    public bool EnableChatGptTools { get => enableChatGptTools; set => Set(ref enableChatGptTools, value); }
    public bool IsSigningInChatGpt
    {
        get => isSigningInChatGpt;
        private set
        {
            if (Set(ref isSigningInChatGpt, value))
            {
                Changed(nameof(ChatGptState));
                Changed(nameof(ShowChatConnect));
            }
        }
    }
    public string? PendingChatGptSignInUrl => pendingChatGptSignInUrl;
    public bool HasPendingChatGptSignInUrl => pendingChatGptSignInUrl != null;
    public string CopyChatGptSignInLinkLabel
    {
        get => copyChatGptSignInLinkLabel;
        private set => Set(ref copyChatGptSignInLinkLabel, value);
    }
    public Command CopyChatGptSignInLinkCommand => copyChatGptSignInLinkCommand ??=
        new(CopyChatGptSignInLink, () => HasPendingChatGptSignInUrl);

    private void SetPendingChatGptSignInLink(Uri? url)
    {
        if (!Set(ref pendingChatGptSignInUrl, url?.AbsoluteUri, nameof(PendingChatGptSignInUrl))) return;
        if (url == null)
        {
            ResetChatGptCopyLabel();
            if (copiedChatGptSignInLink is { } data)
            {
                copiedChatGptSignInLink = null;
                try
                {
                    if (Clipboard.IsCurrent(data)) Clipboard.Clear();
                }
                catch (ExternalException) { /* The clipboard can be locked by another process. */ }
                finally { data.SetData(DataFormats.UnicodeText, "", autoConvert: false); }
            }
        }
        Changed(nameof(HasPendingChatGptSignInUrl));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void CopyChatGptSignInLink()
    {
        if (pendingChatGptSignInUrl is not { } url) return;
        try
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, url, autoConvert: false);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[1]), autoConvert: false);
            Clipboard.SetDataObject(data, copy: false);
            copiedChatGptSignInLink = data;
            CopyChatGptSignInLinkLabel = "Copied";
        }
        catch (ExternalException)
        {
            CopyChatGptSignInLinkLabel = "Clipboard busy";
        }
        if (copyChatGptSignInLinkTimer == null)
        {
            copyChatGptSignInLinkTimer = new DispatcherTimer(DispatcherPriority.Normal, ui)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            copyChatGptSignInLinkTimer.Tick += OnChatGptCopyLabelTimeout;
        }
        copyChatGptSignInLinkTimer.Stop();
        copyChatGptSignInLinkTimer.Start();
    }

    private void OnChatGptCopyLabelTimeout(object? sender, EventArgs args) => ResetChatGptCopyLabel();

    private void ResetChatGptCopyLabel()
    {
        copyChatGptSignInLinkTimer?.Stop();
        CopyChatGptSignInLinkLabel = "Copy sign-in link";
    }

    public string ChatGptNotice { get => chatGptNotice; private set => Set(ref chatGptNotice, value); }
    public string ChatGptState => IsSigningInChatGpt ? "Signing in" : chatGptSelected?.StateFor(chatGptModel?.Slug) ?? "Not connected";
    public string ChatGptModelLabel => chatGptModel?.DisplayName ?? chatGptModel?.Slug ?? "Select model";
    public string ChatGptRetention => chatGptSelected?.Account.Tokens == null ? "" :
        chatGptSelected.Remember ? "Sign-in remembered on this PC." : "Session-only credentials.";
    public bool HasChatGptAccount => chatGptSelected != null;
    public bool CanManageChatGptUsage => HasChatGptAccount || UsingChatGpt;
    public bool CanConnectChatGpt => Editable && !stopped && store != null && !store.NeedsReset && !chatGptStoreError;
    public bool CanReconnectChatGpt => CanConnectChatGpt && chatGptSelected != null;
    public bool CanRefreshChatGpt => CanReconnectChatGpt && chatGptSelected?.CanAccess == true;
    public bool CanSelectChatGptModel => CanRefreshChatGpt && chatGptModel != null && ChatGptModels.Contains(chatGptModel);
    public bool CanUseChatGpt => CanSelectChatGptModel && chatGptSelected?.CanGenerate == true;
    public bool CanDisconnectChatGpt => Editable && chatGptSelected != null;
    public bool UsingChatGpt => profile?.IsChatGpt == true;

    private void RestoreChatGpt()
    {
        try
        {
            if (store?.ReadChatGpt() is not { } saved) return;
            chatGptHost = saved.HostId;
            foreach (var account in saved.Accounts) ChatGptAccounts.Add(new(account, account.Tokens != null));
            chatGptSelected = ChatGptAccounts.FirstOrDefault();
        }
        catch (InvalidDataException)
        {
            chatGptStoreError = true;
            ChatGptNotice = "The ChatGPT credential vault is unreadable. Clear stored KYNOVELT data to remove it.";
        }
    }

    private void SaveChatGpt(ChatGptRegistration? previous = null, ChatGptAccount? replacement = null, bool remember = false)
    {
        var accounts = ChatGptAccounts.Where(a => a != previous)
            .Select(a => a.Remember ? a.Account : a.Account with { Tokens = null }).ToList();
        if (replacement != null) accounts.Add(remember ? replacement : replacement with { Tokens = null });
        store!.SaveChatGpt(new(chatGptHost, accounts.ToArray()));
    }

    private async void QuickContinueChatGpt()
    {
        bool reauthorize = chatGptSelected != null;
        bool promptConsent = chatGptSelected?.Status == ChatGptStatus.IdentityOnly;
        await SignInAndDiscoverChatGptAsync(reauthorize, promptConsent, OpenChatGptBrowser, () => ChatGptWelcomeRequested?.Invoke());
    }

    public async Task SignInAndDiscoverChatGptAsync(bool returning, bool consent, Action<Uri> browser, Action welcome)
    {
        var before = chatGptSelected;
        await SignInChatGptAsync(returning, consent, browser, welcome);
        if (!ReferenceEquals(before, chatGptSelected) && CanRefreshChatGpt)
            await RefreshChatGptModelsAsync();
    }

    public Task SignInChatGptAsync(bool reauthorize, bool promptConsent, Action<Uri> browser, Action welcome)
    {
        if (!CanConnectChatGpt || (reauthorize && chatGptSelected == null)) return Task.CompletedTask;
        return operation = SignInCoreAsync(reauthorize ? chatGptSelected : null, promptConsent, browser, welcome);
    }

    private async Task SignInCoreAsync(ChatGptRegistration? selected, bool promptConsent, Action<Uri> browser, Action welcome)
    {
        var diagnostics = chatGptOAuth.Diagnostics;
        diagnostics.Reset();
        bool remember = RememberChatGpt;
        var priorStatus = selected?.Status;
        await ChatGptOperationAsync("Waiting for ChatGPT sign-in", async token =>
        {
            IsSigningInChatGpt = true;
            if (selected != null) selected.Status = ChatGptStatus.SigningIn;
            try
            {
                diagnostics.Run(ChatGptStage.LocalRegistration, () =>
                {
                    if (chatGptHost == Guid.Empty)
                    {
                        chatGptHost = Guid.NewGuid();
                        try { SaveChatGpt(); }
                        catch { chatGptHost = Guid.Empty; throw; }
                    }
                    return true;
                });
                void ReportProgress(string message)
                {
                    if (ui.CheckAccess()) ChatGptNotice = message;
                    else ui.Invoke(() => ChatGptNotice = message);
                }
                void ReportLink(Uri? url)
                {
                    if (ui.CheckAccess()) SetPendingChatGptSignInLink(url);
                    else ui.Invoke(() => SetPendingChatGptSignInLink(url));
                }
                var opened = await chatGptOAuth.SignInAsync(chatGptHost, selected?.Account, promptConsent, browser,
                    ReportProgress, ReportLink, token);
                token.ThrowIfCancellationRequested();
                if (selected == null && ChatGptAccounts.Any(x => x.Account.ClientId == opened.ClientId))
                    throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "This registration already exists. Choose it in the account list.");
                bool first = opened.Tokens?.AllowsPlan == true && !opened.PlanNoticeSeen;
                if (first) opened = opened with { PlanNoticeSeen = true };
                diagnostics.Run(ChatGptStage.AccountStorage, () =>
                {
                    SaveChatGpt(selected, opened, remember);
                    return true;
                });
                RemovePlanProfile(selected);
                var connection = new ChatGptRegistration(opened, remember);
                if (selected != null) ChatGptAccounts.Remove(selected);
                ChatGptAccounts.Add(connection);
                chatGptSelected = connection;
                RememberChatGpt = false;
                ResetPlanModel();
                ChatGptNotice = connection.Status == ChatGptStatus.Connected
                    ? "Signed in to ChatGPT. Loading or refreshing models next."
                    : connection.StateLabel;
                if (first) welcome();
            }
            finally
            {
                if (selected != null && priorStatus is { } prior && selected.Status == ChatGptStatus.SigningIn)
                    selected.Status = prior;
                SetPendingChatGptSignInLink(null);
                IsSigningInChatGpt = false;
            }
        });
    }

    public Task RefreshChatGptModelsAsync()
    {
        if (!CanRefreshChatGpt || chatGptSelected is not { } selected) return Task.CompletedTask;
        return operation = ChatGptOperationAsync("Loading ChatGPT models", async token =>
        {
            ChatGptNotice = "Requesting ChatGPT model catalog from api.openai.com…";
            var models = await ExecuteWithChatGptRefreshAsync(selected, (tokens, ct) => chatGptPlan.ModelsAsync(tokens, ct), token);
            token.ThrowIfCancellationRequested();
            ResetPlanModel();
            foreach (var model in models) ChatGptModels.Add(model);
            chatGptModel = ChatGptModels.FirstOrDefault(model => model.Slug == "gpt-6-luna");
            SyncReasoningEffortFromModel(chatGptModel?.SupportedEfforts, chatGptModel?.DefaultEffort);
            chatGptOAuth.Diagnostics.Picker(ChatGptModels.Count, chatGptModel != null);
            selected.VerifiedModel = null;
            if (ChatGptModels.Count > 0)
            {
                selected.Status = ChatGptStatus.ModelAvailable;
                ChatGptNotice = chatGptModel == null
                    ? "GPT-6 Luna is unavailable on this account. No model was selected."
                    : $"Loaded {ChatGptModels.Count} eligible ChatGPT model(s). Select or test a model.";
            }
            else
            {
                selected.Status = ChatGptStatus.Connected;
                ChatGptNotice = "OpenAI returned no listed models for this account.";
            }
        }, selected);
    }

    public Task TestChatGptAsync()
    {
        if (!CanSelectChatGptModel || chatGptSelected is not { } selected || chatGptModel is not { } model)
            return Task.CompletedTask;
        return operation = ChatGptOperationAsync("Testing ChatGPT inference", async token =>
        {
            using var connection = PlanConnection(selected, model);
            await connection.CheckAsync(token);
            ChatGptNotice = "Completed text inference with the selected ChatGPT plan model.";
        }, selected);
    }

    public void UseChatGpt()
    {
        if (!CanSelectChatGptModel || chatGptSelected is not { CanGenerate: true } selected || chatGptModel is not { } model) return;
        if (!WriteLocal(Snapshot() with { ActiveProfile = null })) return;
        RemovePlanProfile();
        var config = ProviderConfiguration.From("ChatGPT plan", ChatGptOAuth.Resource, model.Slug, 120, ApiProtocol.Responses)
            with { Capabilities = new(true, EnableChatGptTools, []) { Vision = model.SupportsVision } };
        var runtime = new SavedProfile(Guid.NewGuid(), "ChatGPT plan", ProviderKind.Custom, config, false);
        chatGptProfile = new(runtime, null, null, PlanConnection(selected, model, config.ImageRoute));
        chatGptProfile.Status = selected.StateLabel;
        Profiles.Add(chatGptProfile);
        profile = chatGptProfile;
        ChatGptNotice = "This model is active. Eligible requests use your ChatGPT plan.";
        Refresh();
    }

    private ChatGptConnection PlanConnection(ChatGptRegistration selected, ChatGptModel model, ImageRoute? imageRoute = null) =>
        new(selected, model, chatGptPlan,
            (action, token) => ExecuteWithChatGptRefreshAsync(selected, action, token),
            (status, failure) => ui.InvokeAsync(() =>
            {
                if (status is ChatGptStatus.Revoked or ChatGptStatus.Expired && selected.Account.Tokens != null)
                    DiscardPlanTokens(selected, status);
                else
                {
                    selected.VerifiedModel = status == ChatGptStatus.Verified ? model.Slug : null;
                    selected.Status = status;
                }
                if (failure != null) ChatGptNotice = FormatChatGptFailureNotice(failure);
                Changed(nameof(ChatGptState));
                Changed(nameof(ConnectionState));
                Changed(nameof(CanRefreshChatGpt));
                Changed(nameof(CanSelectChatGptModel));
                Changed(nameof(CanUseChatGpt));
            }).Task,
            imageRoute ?? ChatGptPlanClient.CreateImageRoute(model.Slug));

    private async Task<T> ExecuteWithChatGptRefreshAsync<T>(
        ChatGptRegistration selected,
        Func<ChatGptTokens, CancellationToken, Task<T>> action,
        CancellationToken token)
    {
        var (tokens, refreshed) = await AccessChatGptWithOriginAsync(selected, token, forceRefresh: false);
        try
        {
            return await action(tokens, token);
        }
        catch (ChatGptFailure error) when (error.Status == ChatGptStatus.Expired)
        {
            if (refreshed || selected.Account.Tokens?.RefreshToken == null)
            {
                await ui.InvokeAsync(() => DiscardPlanTokens(selected, ChatGptStatus.Expired));
                throw;
            }
            var renewed = await RefreshChatGptAsync(selected, token);
            try
            {
                return await action(renewed, token);
            }
            catch (ChatGptFailure retryError) when (retryError.Status == ChatGptStatus.Expired)
            {
                await ui.InvokeAsync(() => DiscardPlanTokens(selected, ChatGptStatus.Expired));
                throw;
            }
        }
    }

    private async Task<ChatGptTokens> RefreshChatGptAsync(ChatGptRegistration selected, CancellationToken token) =>
        (await AccessChatGptWithOriginAsync(selected, token, forceRefresh: true)).Tokens;

    private async Task<(ChatGptTokens Tokens, bool Refreshed)> AccessChatGptWithOriginAsync(
        ChatGptRegistration selected, CancellationToken token, bool forceRefresh)
    {
        await selected.Renewal.WaitAsync(token);
        try
        {
            var account = selected.Account;
            if (account.Tokens?.AllowsPlan != true)
                throw new ChatGptFailure(ChatGptStatus.IdentityOnly, "ChatGPT plan usage is not authorized.");
            if (!forceRefresh && account.Tokens.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(45))
                return (account.Tokens, false);
            try
            {
                var updated = await chatGptOAuth.RefreshAsync(account, token);
                await ui.InvokeAsync(() =>
                {
                    // Adopt a rotating token even if disk persistence fails; the previous
                    // grant may already be invalidated by the provider.
                    var nextStatus = updated.Tokens?.AllowsPlan == true
                        ? (selected.Status is ChatGptStatus.ModelAvailable or ChatGptStatus.Verified ? selected.Status : ChatGptStatus.Connected)
                        : ChatGptStatus.IdentityOnly;
                    selected.Replace(updated, selected.Remember, nextStatus);
                    try { SaveChatGpt(); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException)
                    { ChatGptNotice = "The renewed session could not be saved. It is available for this run only."; }
                });
                token.ThrowIfCancellationRequested();
                return (updated.Tokens!, true);
            }
            catch (ChatGptFailure failure) when (failure.Status is ChatGptStatus.Revoked or ChatGptStatus.Expired)
            {
                await ui.InvokeAsync(() => DiscardPlanTokens(selected, failure.Status));
                throw;
            }
        }
        finally { selected.Renewal.Release(); }
    }

    public Task DisconnectChatGptAsync(bool forget)
    {
        if (!CanDisconnectChatGpt || chatGptSelected is not { } selected) return Task.CompletedTask;
        return operation = ChatGptOperationAsync("Disconnecting ChatGPT", async token =>
        {
            bool remote = false;
            if (!forget && selected.Account.Tokens?.RefreshToken != null)
            {
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(10));
                    await chatGptOAuth.RevokeAsync(selected.Account, budget.Token);
                    remote = true;
                }
                catch (Exception ex) when (ex is ChatGptFailure or HttpRequestException or IOException or OperationCanceledException) { }
            }
            RemovePlanProfile(selected);
            selected.Replace(selected.Account with { Tokens = null }, false, ChatGptStatus.NotConnected);
            if (forget)
            {
                ChatGptAccounts.Remove(selected);
                chatGptSelected = ChatGptAccounts.FirstOrDefault();
            }
            ResetPlanModel();
            SaveChatGpt();
            ChatGptNotice = remote ? "ChatGPT session ended and local tokens were removed." :
                forget ? "Local registration and credentials removed. Manage remote access in ChatGPT settings." :
                "Local credentials removed. Remote revocation was not confirmed. Review app access in ChatGPT settings.";
        });
    }

    private void DiscardPlanTokens(ChatGptRegistration selected, ChatGptStatus status)
    {
        selected.Replace(selected.Account with { Tokens = null }, false, status);
        try { SaveChatGpt(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException)
        { ChatGptNotice = "The session stopped. The local vault could not be updated."; }
    }

    private void RemovePlanProfile(ChatGptRegistration? selected = null)
    {
        if (chatGptProfile == null) return;
        if (selected != null && chatGptProfile.Connection is ChatGptConnection connection && !connection.IsFor(selected)) return;
        if (profile == chatGptProfile) profile = null;
        Profiles.Remove(chatGptProfile);
        chatGptProfile.Dispose();
        chatGptProfile = null;
    }

    private void ClearChatGpt()
    {
        RemovePlanProfile();
        ChatGptAccounts.Clear();
        chatGptSelected = null;
        chatGptHost = Guid.Empty;
        chatGptStoreError = false;
        RememberChatGpt = false;
        ChatGptNotice = "";
        ResetPlanModel();
    }

    private bool ContainsChatGptSecret(string value) =>
        ChatGptAccounts.Any(a => a.Account.Tokens?.ContainsSecret(value) == true);

    private void ResetPlanModel()
    {
        ChatGptModels.Clear();
        chatGptModel = null;
        EnableChatGptTools = true;
    }

    private static string FormatChatGptFailureNotice(ChatGptFailure error) =>
        error.Status == ChatGptStatus.RateLimited && error.RetryAfterSeconds is int seconds and > 0
            ? (error.Message.Contains($"{seconds}s", StringComparison.Ordinal)
                ? error.Message
                : $"OpenAI rate-limited this request. Try again in {seconds}s.")
            : error.Message;

    private async Task ChatGptOperationAsync(string activity, Func<CancellationToken, Task> action, ChatGptRegistration? selected = null)
    {
        Begin(activity);
        ChatGptNotice = activity + "…";
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancel!.Token);
        time.CancelAfter(activity == "Waiting for ChatGPT sign-in" ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(120));
        try { await action(time.Token); }
        catch (ChatGptFailure error)
        {
            if (selected != null)
            {
                if (error.Status is ChatGptStatus.Revoked or ChatGptStatus.Expired && selected.Account.Tokens != null)
                    DiscardPlanTokens(selected, error.Status);
                else
                    selected.Status = error.Status;
            }
            ChatGptNotice = FormatChatGptFailureNotice(error);
        }
        catch (OperationCanceledException) { ChatGptNotice = "ChatGPT operation cancelled or timed out."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException)
        {
            if (selected != null) selected.Status = ChatGptStatus.ConnectionFailed;
            ChatGptNotice = "Could not connect to ChatGPT. Check your network connection.";
        }
        catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException or
            CryptographicException or System.ComponentModel.Win32Exception)
        { ChatGptNotice = "The ChatGPT operation could not complete. Check browser, network, or local storage access."; }
        finally { End(); }
    }

    public static void OpenChatGptBrowser(Uri destination) =>
        Process.Start(new ProcessStartInfo(destination.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    public void OpenChatGptUsage()
    {
        try { OpenChatGptBrowser(new(ChatGptOAuth.Usage)); }
        catch (System.ComponentModel.Win32Exception)
        { ChatGptNotice = "Could not open ChatGPT usage settings in your browser."; Feedback = ChatGptNotice; }
    }
}
