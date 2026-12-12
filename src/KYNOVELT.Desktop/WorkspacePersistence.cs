using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private readonly LocalStore? store;
    private readonly Func<ProviderKind, string, int, CancellationToken, Task<IReadOnlyList<CatalogModel>>> listModels;
    private SessionProfile? editing;
    private bool dark;
    public bool Dark => dark;
    public string StorageStatus { get; private set; } = "";
    public string FormTitle => editing == null ? "New API-key profile" : $"Edit saved profile “{editing.Label}”";
    public string SaveProfileLabel => editing == null ? "Save new profile" : "Save changes";
    public ObservableCollection<CatalogModel> ModelChoices { get; } = [];
    public ObservableCollection<SavedProject> RecentProjects { get; } = [];
    public bool HasRecentProjects => RecentProjects.Count > 0;
    public bool NoRecentProjects => RecentProjects.Count == 0;
    public string CatalogStatus { get; private set; } = "Choose a listed model or enter its exact identifier.";
    public bool CanManageData => Editable && store != null;
    public bool CanEditProfile => Editable && profile?.IsChatGpt == false;
    public string UnsupportedProfilesNotice =>
        store?.State.Profiles.Any(p => !ProviderPreset.IsSupported(p.Kind)) == true
            ? "Profiles from providers outside this release are kept inactive." : "";
    public void ReportStorageUnavailable() =>
        StorageStatus = "Local storage is unavailable. Changes apply to this session only. Close any other KYNOVELT window and restart to try again.";

    private void RestoreLocalState()
    {
        var state = store?.State ?? LocalState.Empty;
        if (store?.NeedsReset == true) StorageStatus = "Stored data is unreadable. Clear stored app data to start again.";
        dark = state.Dark;
        foreach (var saved in state.Profiles.Where(p => ProviderPreset.IsSupported(p.Kind)))
        {
            var key = store?.ReadCredential(saved);
            // Older profiles used the same false value for the default and for a manual choice.
            var current = saved with
            {
                NativeFunctionsConfigured = true,
                VisionConfigured = true,
                Config = saved.Config with
                {
                    Capabilities = saved.Config.Capabilities with
                    {
                        NativeFunctions = !saved.NativeFunctionsConfigured || saved.Config.Capabilities.NativeFunctions,
                        Vision = saved.Config.Capabilities.Vision ||
                            !saved.VisionConfigured && ModelCatalog.SupportsImageByDefault(saved.Kind, saved.Config.Model)
                    }
                }
            };
            try { Profiles.Add(OpenProfile(current, key)); }
            catch (Exception) { Profiles.Add(OpenProfile(current, null)); }
        }
        profile = Profiles.FirstOrDefault(p => p.Saved.Id == state.ActiveProfile);
        foreach (var saved in state.Conversations)
        {
            var restored = new ThreadItem { Title = saved.Title, Session = new AgentSession { Id = saved.Id ?? Guid.NewGuid() } };
            foreach (var item in saved.Runs.Where(r => Enum.TryParse<ExecutionStatus>(r.State, out var status) && Enum.IsDefined(status)))
            {
                var run = new RunItem(item.Title, item.Model, item.Id)
                {
                    ObjectiveStatus = item.ObjectiveStatus,
                    State = item.State,
                    Time = item.Time,
                    Started = item.Started,
                    Finished = item.Finished,
                    Detail = item.Summary ?? "Saved outcome from an earlier session."
                };
                foreach (var action in item.Actions ?? [])
                    run.Steps.Add(new(action.Id, action.Name)
                    {
                        State = action.State, Target = action.Target, Detail = action.Detail,
                        Evidence = action.Evidence, At = action.At
                    });
                restored.Runs.Add(run);
                Runs.Insert(0, run);
            }
            foreach (var item in saved.Messages)
                restored.Messages.Add(new(item.Author, item.Text)
                {
                    Time = item.Time, ContextRole = item.ContextRole, ContextSummary = item.ContextSummary,
                    Run = item.RunId is { } runId ? restored.Runs.FirstOrDefault(r => r.Id == runId) : null
                });
            Threads.Add(restored);
        }
        if (Threads.Count == 0) Threads.Add(thread);
        else { thread = Threads[0]; inspected = thread.Runs.LastOrDefault(); }
        foreach (var recent in state.RecentProjects ?? [])
            RecentProjects.Add(recent);
        pendingRestoredJobs = state.ScheduledJobs ?? [];
        RestoreBehaviorSettings(state.Behavior);
    }

    private LocalState Snapshot(IEnumerable<ThreadItem>? history = null)
    {
        return new(1, SavedProfiles(ApiProfiles.Select(p => p.Saved)), profile?.IsChatGpt == false ? profile.Saved.Id : null, dark,
            (history ?? Threads).Where(t => t.Messages.Count != 0).Select(t => new SavedThread(t.Title,
                t.Messages.Select(m => new SavedMessage(m.Author, m.Text, m.Time, m.ContextRole, m.ContextSummary, m.Run?.Id)).ToArray(),
                t.Runs.Where(r => (r.Finished != null || r.Started == null) && Enum.TryParse<ExecutionStatus>(r.State, out _))
                    .Select(r => new SavedRun(r.Id, r.Title, r.Model, r.State, r.Time, r.Detail, r.Started, r.Finished,
                        r.Steps.Select(a => new SavedAction(a.Id, a.Name, a.State,
                            a.Name.StartsWith("cli.", StringComparison.Ordinal) ? "" : a.Target, a.Detail, a.Evidence, a.At)).ToArray(), r.ObjectiveStatus))
                    .ToArray(), t.Session.Id)).ToArray(),
            RecentProjects.Take(24).ToArray(),
            SnapshotBehaviorSettings(),
            SnapshotScheduledJobs());
    }

    private SavedProfile[] SavedProfiles(IEnumerable<SavedProfile> activeProfiles) =>
        activeProfiles.Concat(store?.State.Profiles.Where(p => !ProviderPreset.IsSupported(p.Kind)) ?? []).ToArray();

    internal bool RemoveRecentProject(SavedProject? item)
    {
        ui.VerifyAccess();
        if (!Editable || item == null || !RecentProjects.Contains(item)) return false;
        var remaining = RecentProjects.Where(p => p != item && p.Id != item.Id).Take(24).ToArray();
        if (!WriteLocal(Snapshot() with { RecentProjects = remaining })) return false;
        RecentProjects.Remove(item);
        Refresh();
        return true;
    }

    internal void UpsertRecentProject(AuthorizedWorkspace scope, ProjectDetectionResult detection)
    {
        ui.VerifyAccess();
        if (string.IsNullOrWhiteSpace(scope.Root) || scope.Root.Length > 240 || scope.Root.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(scope.Root) || ContainsSessionSecret(scope.Root))
            return;

        string rawName = Path.GetFileName(scope.Root);
        if (string.IsNullOrWhiteSpace(rawName)) rawName = scope.Root;
        string name = rawName.Trim();
        if (name.Length > 120) name = name[..120];
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || ContainsSessionSecret(name))
            name = "Project";

        string kind = string.IsNullOrWhiteSpace(detection.PrimaryKind) ? "Unknown" : detection.PrimaryKind.Trim();
        if (kind.Length > 64) kind = kind[..64];
        if (kind.Any(char.IsControl) || ContainsSessionSecret(kind)) kind = "Unknown";

        var existing = RecentProjects.FirstOrDefault(p => p.RootPath.Equals(scope.Root, StringComparison.OrdinalIgnoreCase));
        var entry = new SavedProject(existing?.Id ?? Guid.NewGuid(), name, scope.Root, kind, DateTimeOffset.UtcNow);
        if (existing != null) RecentProjects.Remove(existing);
        RecentProjects.Insert(0, entry);
        while (RecentProjects.Count > 24)
            RecentProjects.RemoveAt(RecentProjects.Count - 1);

        WriteLocal(Snapshot());
        Changed(nameof(HasRecentProjects));
        Changed(nameof(NoRecentProjects));
    }

    private bool WriteLocal(LocalState next, Guid? changedCredential = null, string? key = null)
    {
        if (store == null) return true;
        try { store.Save(next, changedCredential, key); StorageStatus = ""; return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            StorageStatus = store.NeedsReset ? "Stored data is unreadable. Clear stored app data to start again." :
                "Local storage could not be updated. The previous saved data is intact. Check disk access and available space.";
            Changed(nameof(StorageStatus));
            return false;
        }
    }

    public bool SetTheme(bool value)
    {
        if (!WriteLocal(Snapshot() with { Dark = value })) return false;
        dark = value;
        Changed(nameof(Dark));
        return true;
    }

    public void NewProfile()
    {
        if (!Editable) return;
        editing = null;
        Form.Reset();
        ClearCatalog();
        Feedback = "";
        Refresh();
    }

    public void EditActive()
    {
        if (!CanEditProfile || profile == null) return;
        editing = profile;
        Form.Load(profile.Saved);
        ClearCatalog();
        Feedback = "Leave the key blank to retain it for this model and destination.";
        Refresh();
    }

    private SessionProfile OpenProfile(SavedProfile saved, string? key)
    {
        if (key == null) return new(saved, null, null, null);
        var credential = new SessionCredential(saved.Config, key);
        try { return new(saved, key, credential, connect(saved.Config, credential)); }
        catch { credential.Dispose(); throw; }
    }

    private static bool SameBinding(ProviderConfiguration old, ProviderConfiguration next) =>
        old.ProviderId == next.ProviderId && old.ApiBaseUrl.AbsoluteUri == next.ApiBaseUrl.AbsoluteUri &&
        old.Model == next.Model && old.Protocol == next.Protocol && old.Destination.AbsoluteUri == next.Destination.AbsoluteUri;

    public bool Configure(string maskedInput)
    {
        ui.VerifyAccess();
        if (!Editable) return false;
        SessionProfile? next = null;
        try
        {
            var config = Form.Build();
            var existing = editing;
            bool retain = existing != null && existing.Saved.Kind == Form.Kind && SameBinding(existing.Config, config);
            bool supplied = maskedInput.Length != 0;
            if (supplied && ContainsChatGptSecret(maskedInput))
                throw new ArgumentException("ChatGPT session credentials cannot be used as API keys.");
            string? key = supplied ? maskedInput : retain ? existing!.KeyForTrustedSettings : null;
            if (supplied && !IsValidProviderKey(key)) throw new ArgumentException("Enter a valid API key without Bearer, quotes or whitespace.");
            if (key == null && (!retain || Form.Remember))
                throw new ArgumentException("Enter a key for this provider, model and endpoint.");
            if (Form.Remember && store == null)
                throw new ArgumentException("Remembering credentials requires accessible local app data.");

            var display = Form.DisplayName.Trim();
            if (display.Length == 0) display = config.ProviderId;
            if (display.Length > 120 || display.Any(char.IsControl)) throw new ArgumentException("Enter a valid profile name.");
            if (new[] { display, config.ProviderId, config.ApiBaseUrl.AbsoluteUri, config.Model }.Any(
                field => key != null && field.Contains(key, StringComparison.Ordinal) || ContainsSessionSecret(field)))
                throw new ArgumentException("An API key belongs only in the masked credential field.");

            if (retain && !supplied) config = config with { Credential = existing!.Config.Credential };
            var saved = new SavedProfile(existing?.Saved.Id ?? Guid.NewGuid(), display, Form.Kind, config, Form.Remember)
                { NativeFunctionsConfigured = true, VisionConfigured = true };
            next = OpenProfile(saved, key);
            if (!supplied && retain && existing!.Config == config && existing.Saved.Remember == saved.Remember)
            {
                next.Status = existing.Status;
                next.ConnectionCheckFeedback = existing.ConnectionCheckFeedback;
            }
            var profiles = SavedProfiles(ApiProfiles.Where(p => p != existing).Select(p => p.Saved).Append(saved));
            bool protect = saved.Remember && (supplied || existing?.Saved.Remember != true);
            if (!WriteLocal(Snapshot() with { Profiles = profiles, ActiveProfile = saved.Id }, protect ? saved.Id : null, key))
            {
                Feedback = $"Profile was not saved. {StorageStatus}";
                return false;
            }

            ReplaceProfile(existing, next);
            editing = next;
            Form.Load(saved);
            next = null;
            string target = $"“{saved.DisplayName}” ({config.Model}) at {config.Destination.AbsoluteUri}";
            string keyStatus = key == null ? "No API key configured." :
                saved.Remember ? "API key remembered on this PC." : "API key kept for this session.";
            if (store == null) Feedback = $"Applied {target} for this session. {keyStatus}";
            else Feedback = $"{(existing == null ? "Created" : "Updated")} and selected {target}. {keyStatus}";
            Refresh();
            return true;
        }
        catch (ArgumentException ex) { Feedback = $"Profile was not saved. {ex.Message}"; return false; }
        catch (Exception) { Feedback = "Profile was not saved. Could not configure this provider."; return false; }
        finally { next?.Dispose(); }
    }

    private void ReplaceProfile(SessionProfile? previous, SessionProfile next)
    {
        profile = next;
        if (previous != null)
        {
            var index = Profiles.IndexOf(previous);
            Profiles[index] = next;
            previous.Dispose();
        }
        else Profiles.Add(next);
    }

    public bool RemoveCredential()
    {
        if (!CanEditProfile || profile == null) return false;
        var saved = profile.Saved.WithoutCredential();
        var profiles = SavedProfiles(ApiProfiles.Select(p => p == profile ? saved : p.Saved));
        if (!WriteLocal(Snapshot() with { Profiles = profiles })) return false;
        ReplaceProfile(profile, OpenProfile(saved, null));
        EditActive();
        Feedback = "API key removed from local storage and this session.";
        Refresh();
        return true;
    }

    public bool DeleteProfile()
    {
        if (!CanEditProfile || profile == null) return false;
        var removed = profile;
        var remaining = ApiProfiles.Where(p => p != removed).ToArray();
        var active = remaining.FirstOrDefault();
        if (!WriteLocal(Snapshot() with { Profiles = SavedProfiles(remaining.Select(p => p.Saved)), ActiveProfile = active?.Saved.Id }))
            return false;
        profile = active;
        Profiles.Remove(removed);
        removed.Dispose();
        NewProfile();
        Feedback = "Profile and its credential deleted.";
        Refresh();
        return true;
    }

    public bool DeleteHistory(bool all)
    {
        if (!all) return DeleteConversation(thread);
        if (!Editable || !GuardEditorDrafts() || !WriteLocal(Snapshot([]))) return false;
        ApplyHistory([]);
        return true;
    }

    internal bool DeleteConversation(ThreadItem target)
    {
        if (!Editable || !Threads.Contains(target) || target == thread && !GuardEditorDrafts()) return false;
        var remaining = Threads.Where(t => t != target).ToArray();
        if (!WriteLocal(Snapshot(remaining))) return false;
        Feedback = "Conversation deleted.";
        if (target == thread)
            ApplyHistory(remaining);
        else
        {
            Threads.Remove(target);
            foreach (var run in target.Runs) Runs.Remove(run);
            Refresh();
        }
        return true;
    }

    public bool ClearLocal()
    {
        if (!CanManageData || !GuardEditorDrafts()) return false;
        try { store!.Clear(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StorageStatus = "Could not clear local app data. Check disk access."; Refresh(); return false;
        }
        foreach (var p in Profiles) p.Dispose();
        profile = null;
        Profiles.Clear();
        ClearChatGpt();
        mode = PermissionMode.AskMe;
        dark = LocalState.Empty.Dark;
        BarInput = "";
        StorageStatus = "";
        RecentProjects.Clear();
        ResetProjectContextConsent();
        ResetBehaviorSettings();
        ApplyHistory([]);
        NewProfile();
        Feedback = "Stored KYNOVELT data cleared."; Refresh();
        return true;
    }

    private void ApplyHistory(ThreadItem[] remaining)
    {
        ReleaseConversationGrants();
        thread = remaining.FirstOrDefault() ?? new ThreadItem();
        BarInput = thread.BarDraft;
        Threads.Clear();
        foreach (var item in remaining) Threads.Add(item);
        if (Threads.Count == 0) Threads.Add(thread);
        Input = thread.Draft;
        var retained = remaining.SelectMany(t => t.Runs).ToHashSet();
        foreach (var run in Runs.Where(r => !retained.Contains(r)).ToArray()) Runs.Remove(run);
        inspected = thread.Runs.LastOrDefault();
        Refresh();
    }

    private void ClearCatalog()
    {
        ModelChoices.Clear();
        CatalogStatus = "Choose a listed model or enter its exact identifier.";
    }
    public void ProviderRouteChanged()
    {
        ClearCatalog();
        Changed(nameof(CatalogStatus));
    }
    public void PickModel(CatalogModel? model)
    {
        if (model == null || !Editable || !ModelChoices.Contains(model)) return;
        Form.Model = model.Id;
        Form.Tools = model.NativeFunctions != false;
        Form.Vision = model.Vision ?? ModelCatalog.SupportsImageByDefault(Form.Kind, model.Id);
    }

    public Task RefreshModelsAsync(string enteredKey)
    {
        if (!Editable || stopped || Form.ModelCatalogDestination is not { } destination) return Task.CompletedTask;
        var preset = ProviderPreset.For(Form.Kind);
        var key = enteredKey.Length != 0 ? enteredKey :
            editing?.Saved.Kind == Form.Kind && editing.Config.Protocol == Form.Protocol &&
            editing.Config.ApiBaseUrl.AbsoluteUri.TrimEnd('/') == preset.BaseUrl
                ? editing.KeyForTrustedSettings : null;
        if (!IsValidProviderKey(key) || ContainsChatGptSecret(key!) ||
            !int.TryParse(Form.Timeout, out var seconds) || seconds is < 1 or > 120)
        {
            Feedback = "Enter the provider API key and a valid timeout to refresh models.";
            return Task.CompletedTask;
        }
        return operation = LoadModelsAsync(Form.Kind, key!, seconds, destination);
    }

    private static bool IsValidProviderKey(string? key) => SessionCredential.IsValid(key) &&
        key![0] is not ('"' or '\'') && key[^1] is not ('"' or '\'');

    private async Task LoadModelsAsync(ProviderKind kind, string key, int seconds, string destination)
    {
        Begin("Refreshing models");
        Feedback = "";
        try
        {
            var result = await Task.Run(() => listModels(kind, key, seconds, cancel!.Token));
            cancel!.Token.ThrowIfCancellationRequested();
            ModelChoices.Clear();
            foreach (var model in result.Where(m => !m.Id.Contains(key, StringComparison.Ordinal) &&
                !ContainsSessionSecret(m.Id))) ModelChoices.Add(model);
            CatalogStatus = $"{ModelChoices.Count} model IDs loaded. Presence in the list does not verify text or tool access.";
        }
        catch (OperationCanceledException) { Feedback = "Model refresh cancelled."; }
        catch (ProviderFailure ex) { Feedback = $"Model refresh at {destination} failed. {ex.Message}"; }
        catch (Exception) { Feedback = "Could not refresh models."; }
        finally { End(); }
    }

    private bool ContainsSessionSecret(string text) => Profiles.Any(p => p.ContainsCredential(text)) || ContainsChatGptSecret(text);

    private sealed class GuardedProvider(IDesktopConnection connection, SessionProfile[] profiles, ChatGptRegistration[] accounts,
        Action? onImageResponse = null) : IAiProvider, IStreamingAgentProvider
    {
        private bool ContainsKey(string? text) => text != null && (profiles.Any(p => p.ContainsCredential(text)) ||
            accounts.Any(a => a.Account.Tokens?.ContainsSecret(text) == true));
        private bool ContainsSecret(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => ContainsKey(element.GetString()),
            JsonValueKind.Object => element.EnumerateObject().Any(p => ContainsKey(p.Name) || ContainsSecret(p.Value)),
            JsonValueKind.Array => element.EnumerateArray().Any(ContainsSecret),
            _ => false
        };
        private void CheckCall(ToolRequest call, bool legacy)
        {
            if (ContainsKey(call.Id) || ContainsKey(call.Name) || ContainsKey(call.Arguments))
                throw new ProviderFailure("Provider proposal contained session authentication material and was discarded.");
            try
            {
                using var args = JsonDocument.Parse(call.Arguments, FileCreationSchema.JsonOptions);
                if (ContainsSecret(args.RootElement))
                    throw new ProviderFailure("Provider proposal contained session authentication material and was discarded.");
            }
            catch (JsonException) when (legacy) { throw new RejectedRequest("Malformed native tool arguments."); }
            catch (JsonException) { /* The dispatcher owns argument validation. */ }
        }

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) =>
            ExecuteAgentAsync(request, null, token);

        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token) =>
            ExecuteAgentAsync(request, onDelta ?? throw new ArgumentNullException(nameof(onDelta)), token);

        private async Task<AgentReply> ExecuteAgentAsync(AgentRequest request, Action<ProviderTextDelta>? onDelta, CancellationToken token)
        {
            if (ContainsKey(request.Objective) ||
                ContainsKey(request.ReasoningEffort) ||
                request.History.Any(m => ContainsKey(m.Text)) ||
                request.Exchanges.SelectMany(exchange => exchange.Results).Any(result => ContainsKey(result.Data)))
                throw new ProviderFailure("Conversation context contained session authentication material and was discarded.");

            var reply = onDelta != null && connection is IStreamingAgentProvider streaming
                ? await streaming.ContinueStreamingAsync(request, delta =>
                {
                    if (ContainsKey(delta.TextDelta))
                        throw new ProviderFailure("Provider reply contained session authentication material and was discarded.");
                    onDelta(delta);
                }, token)
                : await ((IAgentProvider)connection).ContinueAsync(request, token);

            if (ContainsKey(reply.Text) || reply.Native is { } native && ContainsSecret(native))
                throw new ProviderFailure("Provider reply contained session authentication material and was discarded.");
            foreach (var call in reply.Calls) CheckCall(call, legacy: false);
            if (request.Image != null) onImageResponse?.Invoke();
            return reply;
        }

        public async Task<ProviderReply> RequestAsync(string instruction, CancellationToken token)
        {
            if (ContainsKey(instruction))
                throw new ProviderFailure("Conversation context contained session authentication material and was discarded.");
            var reply = await connection.RequestAsync(instruction, token);
            if (reply is Conversation chat && ContainsKey(chat.Text))
                throw new ProviderFailure("Provider reply contained session authentication material and was discarded.");
            if (reply is ToolRequest call) CheckCall(call, legacy: true);
            return reply;
        }
    }
}
