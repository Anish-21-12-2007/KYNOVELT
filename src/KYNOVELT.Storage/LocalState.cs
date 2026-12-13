using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KYNOVELT.Providers;

namespace KYNOVELT.Storage;

public sealed record SavedProfile(Guid Id, string DisplayName, ProviderKind Kind, ProviderConfiguration Config, bool Remember)
{
    public bool NativeFunctionsConfigured { get; init; }
    public bool VisionConfigured { get; init; }

    public SavedProfile WithoutCredential() =>
        this with { Remember = false, Config = Config with { Credential = new(Guid.NewGuid()) } };
}
public sealed record SavedMessage(string Author, string Text, string Time, KYNOVELT.Core.ConversationRole? ContextRole = null, string? ContextSummary = null, Guid? RunId = null);
public sealed record SavedAction(Guid Id, string Name, string State, string Target, string Detail, string Evidence, DateTimeOffset At);
public sealed record SavedRun(Guid Id, string Title, string Model, string State, string Time, string? Summary = null,
    DateTimeOffset? Started = null, DateTimeOffset? Finished = null, SavedAction[]? Actions = null, KYNOVELT.Core.ObjectiveState? ObjectiveStatus = null);
public sealed record SavedThread(string Title, SavedMessage[] Messages, SavedRun[] Runs, Guid? Id = null);
public sealed record SavedProject(Guid Id, string Name, string RootPath, string Kind, DateTimeOffset LastOpenedUtc);
public sealed record SavedScheduledJob(
    Guid Id,
    string Name,
    string ScheduleText,
    int IntervalSeconds,
    string Goal,
    bool Enabled,
    [property: JsonIgnore] bool AutoExecute = false,
    DateTimeOffset? NextDueUtc = null,
    bool AwaitingPickup = false)
{
    public bool ContainsCredentialPattern() => SecretGuard.ContainsSecretPattern(Name) || SecretGuard.ContainsSecretPattern(ScheduleText) || SecretGuard.ContainsSecretPattern(Goal);
}
public sealed record ApplicationSettings(
    bool CloseToTray = false,
    bool LaunchAtStartup = false,
    bool StartHiddenInTray = false,
    bool EnableGlobalShortcuts = true,
    string OpenShortcut = "Ctrl+Alt+Space",
    string EmergencyStopShortcut = "Ctrl+Alt+Shift+F12",
    bool EnableApprovalNotifications = true,
    bool TrayHideExplained = false,
    bool ComputerUseEnabled = false,
    bool PreferWorkMode = false,
    bool ExtendedWorkBudget = false,
    bool IncludeMemoryAndSkillContext = false,
    string? PerformanceProfile = "Balanced",
    string? SelectedVoiceEngine = "Windows SAPI",
    double? VoiceSpeed = 1.0,
    double? VoiceVolume = 85.0,
    bool AutoSpeakReplies = false,
    bool? DesktopComputerUsePreference = null,
    bool VoiceDraftOnly = false,
    bool? VoiceAutoSpeakPreference = null,
    string RecognitionLanguage = "en",
    bool SendRecentChatContext = true,
    string EnglishVoiceModel = "Auto",
    bool ShowComputerUseAura = true,
    string? VoiceVocabulary = null,
    bool OwnerOverride = false)
{
    public static ApplicationSettings Default { get; } = new();
}
public sealed record LocalState(int Version, SavedProfile[] Profiles, Guid? ActiveProfile, bool Dark, SavedThread[] Conversations,
    SavedProject[]? RecentProjects = null, ApplicationSettings? Behavior = null, SavedScheduledJob[]? ScheduledJobs = null)
{
    public static LocalState Empty => new(1, [], null, true, [], RecentProjects: [], Behavior: ApplicationSettings.Default, ScheduledJobs: []);
}

// A single atomic snapshot holds JSON metadata and separate DPAPI records. The
// JSON never contains a credential, and replacing the snapshot retires old blobs.
public sealed class LocalStore : IDisposable
{
    private const string SnapshotName = "workspace.kynovelt";
    private const string LegacySnapshotName = "workspace.aura";
    private const int MaxMetadata = 24 * 1024 * 1024;
    private const int MaxBlob = 8192;
    private readonly string file, pending;
    private readonly FileStream lease;
    private Dictionary<Guid, byte[]> blobs = [];
    private const string ChatGptEntry = "accounts/chatgpt.dpapi";
    private const int ChatGptLimit = 1024 * 1024;
    // These DPAPI additional-entropy values are part of the existing on-disk format.
    private static readonly byte[] ChatGptEntropy = "AURA ChatGPT account vault v1"u8.ToArray();
    private readonly object writes = new();
    private byte[]? chatGptBlob;
    public LocalState State { get; private set; } = LocalState.Empty;
    public bool NeedsReset { get; private set; }
    public string RootDirectory => Path.GetDirectoryName(file)!;
    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string DefaultRoot => Path.Combine(LocalData, "KYNOVELT");
    public static string LegacyRoot => Path.Combine(LocalData, "AURA");

    public static LocalStore OpenDefault() => OpenWithLegacyRoot(DefaultRoot, LegacyRoot);

    public string GetPreviewBrowserDirectory()
    {
        lock (writes)
        {
            if (NeedsReset) throw new IOException("Local storage must be available for a private preview profile.");
            string root = RootDirectory;
            RejectLink(root);
            string path = Path.Combine(root, "web-preview");
            RejectLink(path);
            Directory.CreateDirectory(path);
            RejectLink(path);
            return path;
        }
    }

    internal static LocalStore OpenWithLegacyRoot(string currentRoot, string legacyRoot)
    {
        if (!Directory.Exists(currentRoot) && Directory.Exists(legacyRoot))
        {
            if ((File.GetAttributes(legacyRoot) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The previous local data directory is a reparse point.");
            var legacyLock = Path.Combine(legacyRoot, "workspace.lock");
            RejectLink(legacyLock);
            RejectLink(Path.Combine(legacyRoot, LegacySnapshotName));

            // A running older desktop holds this lease. Windows requires the handle
            // to close before renaming the directory. The desktop also holds the
            // legacy single-instance mutex until this operation completes.
            using (File.Open(legacyLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            Directory.Move(legacyRoot, currentRoot);
        }

        return new LocalStore(currentRoot);
    }

    public LocalStore(string root)
    {
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The local application-data directory is a reparse point.");
        file = Path.Combine(root, SnapshotName);
        pending = Path.Combine(root, "workspace.pending");
        var lockPath = Path.Combine(root, "workspace.lock");
        RejectLink(lockPath);
        lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            RejectLink(pending);
            File.Delete(pending);
            RejectLink(file);
            string legacy = Path.Combine(root, LegacySnapshotName);
            if (!File.Exists(file))
            {
                RejectLink(legacy);
                if (File.Exists(legacy)) File.Move(legacy, file);
            }
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaxMetadata + 3 * 1024 * 1024) throw new InvalidDataException();
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            var metadata = archive.GetEntry("state.json") ?? throw new InvalidDataException();
            if (metadata.Length > MaxMetadata) throw new InvalidDataException();
            using var json = metadata.Open();
            var loaded = JsonSerializer.Deserialize<LocalState>(json) ?? throw new InvalidDataException();
            Validate(loaded);
            foreach (var profile in loaded.Profiles.Where(p => p.Remember))
            {
                var entry = archive.GetEntry(BlobName(profile.Id));
                if (entry == null || entry.Length is <= 0 or > MaxBlob) continue;
                using var source = entry.Open();
                var data = new byte[(int)entry.Length];
                source.ReadExactly(data);
                blobs.Add(profile.Id, data);
            }
            State = loaded.ActiveProfile is Guid activeId &&
                loaded.Profiles.Any(p => p.Id == activeId && !ProviderPreset.IsSupported(p.Kind))
                ? loaded with { ActiveProfile = null } : loaded;
            if (archive.GetEntry(ChatGptEntry) is { } accountEntry)
            {
                if (accountEntry.Length is <= 0 or > ChatGptLimit) throw new InvalidDataException();
                using var source = accountEntry.Open();
                chatGptBlob = new byte[(int)accountEntry.Length];
                source.ReadExactly(chatGptBlob);
            }
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            NeedsReset = true;
            blobs.Clear();
            chatGptBlob = null;
            State = LocalState.Empty;
        }
    }

    public string? ReadCredential(SavedProfile profile)
    {
        if (!ProviderPreset.IsSupported(profile.Kind) || !profile.Remember || !blobs.TryGetValue(profile.Id, out var data)) return null;
        try
        {
            var clear = ProtectedData.Unprotect(data, Entropy(profile), DataProtectionScope.CurrentUser);
            try
            {
                var value = Encoding.ASCII.GetString(clear);
                return SessionCredential.IsValid(value) ? value : null;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (CryptographicException) { return null; }
    }

    public void Save(LocalState state, Guid? changedCredential = null, string? newKey = null)
    {
        lock (writes) SaveSnapshot(state, changedCredential, newKey, chatGptBlob);
    }

    private void SaveSnapshot(LocalState state, Guid? changedCredential, string? newKey, byte[]? accountBlob)
    {
        ObjectDisposedException.ThrowIf(lease.SafeFileHandle.IsClosed, this);
        if (NeedsReset) throw new IOException("Stored data must be reset explicitly.");
        Validate(state);
        var next = new Dictionary<Guid, byte[]>();
        foreach (var profile in state.Profiles.Where(p => p.Remember))
        {
            if (profile.Id == changedCredential)
            {
                if (!SessionCredential.IsValid(newKey)) throw new ArgumentException("A valid API key is required.");
                var clear = Encoding.ASCII.GetBytes(newKey!);
                try { next.Add(profile.Id, ProtectedData.Protect(clear, Entropy(profile), DataProtectionScope.CurrentUser)); }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            else if (State.Profiles.Any(p => p.Id == profile.Id && p.Remember && Entropy(p).SequenceEqual(Entropy(profile))) &&
                blobs.TryGetValue(profile.Id, out var blob))
                next.Add(profile.Id, blob);
            else if (State.Profiles.All(p => p != profile))
                throw new ArgumentException("A changed credential binding requires a new API key.");
        }

        var metadata = JsonSerializer.SerializeToUtf8Bytes(state);
        if (metadata.Length > MaxMetadata) throw new IOException("Local history exceeds the snapshot size limit.");
        try
        {
            RejectLink(file);
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var json = archive.CreateEntry("state.json").Open()) json.Write(metadata);
                    foreach (var (id, blob) in next)
                    {
                        using var entry = archive.CreateEntry(BlobName(id), CompressionLevel.NoCompression).Open();
                        entry.Write(blob);
                    }
                    if (accountBlob != null)
                    {
                        using var entry = archive.CreateEntry(ChatGptEntry, CompressionLevel.NoCompression).Open();
                        entry.Write(accountBlob);
                    }
                }
                output.Flush(flushToDisk: true);
            }
            File.Move(pending, file, overwrite: true);
        }
        finally { File.Delete(pending); }
        State = state;
        blobs = next;
        chatGptBlob = accountBlob;
    }

    public ChatGptVault? ReadChatGpt()
    {
        lock (writes)
        {
            if (chatGptBlob == null) return null;
            try
            {
                var clear = ProtectedData.Unprotect(chatGptBlob, ChatGptEntropy, DataProtectionScope.CurrentUser);
                try { return ValidateVault(JsonSerializer.Deserialize<ChatGptVault>(clear)); }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException)
            { throw new InvalidDataException("ChatGPT credential storage could not be read."); }
        }
    }

    public void SaveChatGpt(ChatGptVault vault)
    {
        lock (writes)
        {
            ValidateVault(vault);
            var clear = JsonSerializer.SerializeToUtf8Bytes(vault);
            try
            {
                var encrypted = ProtectedData.Protect(clear, ChatGptEntropy, DataProtectionScope.CurrentUser);
                if (encrypted.Length > ChatGptLimit) throw new InvalidDataException("ChatGPT credential storage is full.");
                SaveSnapshot(State, null, null, encrypted);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
    }

    private static ChatGptVault ValidateVault(ChatGptVault? value)
    {
        if (value == null || value.HostId == Guid.Empty || value.Accounts is not { Length: <= 16 } ||
            value.Accounts.Any(a => a == null || a.ClientId is not { Length: > 7 and <= 256 } ||
                !a.ClientId.StartsWith("oaiapp_", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(a.Subject) || a.Tokens is { Scopes: null }) ||
            value.Accounts.Select(a => a.ClientId).Distinct(StringComparer.Ordinal).Count() != value.Accounts.Length)
            throw new InvalidDataException("Invalid ChatGPT credential storage.");
        return value;
    }

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(lease.SafeFileHandle.IsClosed, this);
        RejectLink(pending);
        File.Delete(pending);
        RejectLink(file);
        File.Delete(file);
        State = LocalState.Empty;
        blobs.Clear();
        chatGptBlob = null;
        NeedsReset = false;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected reparse point.");
        }
        catch (FileNotFoundException) { }
    }

    private static void Validate(LocalState state)
    {
        if (state.Version != 1 || state.Profiles.Length > 100 || state.Conversations.Length > 2000 ||
            state.Profiles.Select(p => p.Id).Distinct().Count() != state.Profiles.Length ||
            state.ActiveProfile is Guid id && state.Profiles.All(p => p.Id != id))
            throw new InvalidDataException("Unsupported local data.");
        foreach (var p in state.Profiles)
        {
            if (p.Id == Guid.Empty || string.IsNullOrWhiteSpace(p.DisplayName) || p.DisplayName.Length > 120 ||
                p.DisplayName.Any(char.IsControl) || !Enum.IsDefined(p.Kind)) throw new InvalidDataException("Invalid profile.");
            _ = p.Config.Destination;
            if (ProviderPreset.IsSupported(p.Kind))
            {
                var preset = ProviderPreset.For(p.Kind);
                if (p.Config.ProviderId != preset.Name || p.Config.ApiBaseUrl.AbsoluteUri.TrimEnd('/') != preset.BaseUrl ||
                    !ProviderPreset.Protocols(p.Kind).Contains(p.Config.Protocol))
                    throw new InvalidDataException("Invalid built-in profile.");
            }
        }
        foreach (var thread in state.Conversations)
        {
            if (thread.Title is null || thread.Messages.Any(m => m.Author is null || m.Text is null || m.Time is null || m.ContextSummary is { Length: > 1024 }) ||
                thread.Runs.Any(r => r.Title is null || r.Model is null || r.State is null || r.Time is null ||
                    (r.Actions is { Length: > 100 }) || (r.Actions?.Any(a =>
                        a.Name is null || a.State is null || a.Target is null || a.Detail is null || a.Evidence is null) ?? false)))
                throw new InvalidDataException("Invalid conversation data.");
        }
        if (state.RecentProjects is { } projects)
        {
            if (projects.Length > 24 ||
                projects.Any(p => p is null || p.Id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 120 || p.Name.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(p.RootPath) || p.RootPath.Length > 240 || p.RootPath.Any(char.IsControl) ||
                    !Path.IsPathFullyQualified(p.RootPath) ||
                    string.IsNullOrWhiteSpace(p.Kind) || p.Kind.Length > 64 || p.Kind.Any(char.IsControl)) ||
                projects.Select(p => p.Id).Distinct().Count() != projects.Length ||
                projects.Select(p => p.RootPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length)
                throw new InvalidDataException("Invalid recent project data.");
        }
        if (state.Behavior is { } behavior)
        {
            if (behavior.OpenShortcut is null || behavior.OpenShortcut.Length > 64 || behavior.OpenShortcut.Any(char.IsControl) ||
                behavior.EmergencyStopShortcut is null || behavior.EmergencyStopShortcut.Length > 64 || behavior.EmergencyStopShortcut.Any(char.IsControl) ||
                (behavior.PerformanceProfile is { } perf && (perf.Length > 32 || perf.Any(char.IsControl))) ||
                behavior.VoiceVocabulary is { Length: > 4096 } ||
                (behavior.SelectedVoiceEngine is { } engine && (engine.Length > 64 || engine.Any(char.IsControl))) ||
                (behavior.VoiceSpeed is { } speed && (!double.IsFinite(speed) || speed is < 0.25 or > 4.0)) ||
                (behavior.VoiceVolume is { } volume && (!double.IsFinite(volume) || volume is < 0.0 or > 100.0)))
                throw new InvalidDataException("Invalid application behavior settings.");
        }
        if (state.ScheduledJobs is { } scheduledJobs)
        {
            if (scheduledJobs.Length > 64 ||
                scheduledJobs.Any(j => j is null || j.Id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(j.Name) || j.Name.Length > 120 || j.Name.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(j.ScheduleText) || j.ScheduleText.Length > 64 || j.ScheduleText.Any(char.IsControl) ||
                    j.IntervalSeconds is < 0 or > 30 * 86400 ||
                    j.NextDueUtc is { Offset.Ticks: not 0 } || j.NextDueUtc > DateTimeOffset.MaxValue.AddDays(-30) ||
                    (j.AwaitingPickup && (!j.Enabled || j.NextDueUtc == null)) ||
                    string.IsNullOrWhiteSpace(j.Goal) || j.Goal.Length > 2000 || j.Goal.Any(char.IsControl) ||
                    j.ContainsCredentialPattern()) ||
                scheduledJobs.Select(j => j.Id).Distinct().Count() != scheduledJobs.Length)
                throw new InvalidDataException("Invalid scheduled job data.");
        }
    }

    private static string BlobName(Guid id) => $"credentials/{id:N}.dpapi";
    private static byte[] Entropy(SavedProfile p) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Purpose = "AURA credential v1",
        p.Id,
        p.Kind,
        p.Config.Credential,
        p.Config.ProviderId,
        Base = p.Config.ApiBaseUrl.AbsoluteUri,
        Destination = p.Config.Destination.AbsoluteUri,
        p.Config.Protocol,
        p.Config.Model
    }));

    public void Dispose() => lease.Dispose();
}

public sealed record ChatGptVault(Guid HostId, ChatGptAccount[] Accounts);
