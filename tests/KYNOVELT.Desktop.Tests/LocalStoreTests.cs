using System.IO;
using System.IO.Compression;
using System.Text;
using KYNOVELT.Providers;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop.Tests;

public sealed class LocalStoreTests
{
    internal sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("KYNOVELT-task05-").FullName;
        public string Snapshot => Path.Combine(Root, "workspace.kynovelt");
        public LocalStore Open() => new(Root);
        public void Dispose()
        {
            foreach (var name in new[] { "workspace.kynovelt", "workspace.pending", "workspace.lock" })
                File.Delete(Path.Combine(Root, name));
            Directory.Delete(Root);
        }
    }

    [Fact]
    public void LegacyRootMigratesAccountProfilesHistoryAndPreferencesWithoutReencrypting()
    {
        using var fixture = new Fixture();
        var legacy = Path.Combine(fixture.Root, "AURA");
        var current = Path.Combine(fixture.Root, "KYNOVELT");
        string profileKey = Guid.NewGuid().ToString("N");
        string accountToken = Guid.NewGuid().ToString("N");
        var profile = Profile();
        var account = new ChatGptAccount("oaiapp_fixture", "fixture-subject", null,
            new(null, accountToken, null, DateTimeOffset.UtcNow.AddHours(1), []), false);
        var vault = new ChatGptVault(Guid.NewGuid(), [account]);
        using (var old = new LocalStore(legacy))
        {
            old.Save(LocalState.Empty with
            {
                Profiles = [profile], ActiveProfile = profile.Id, Dark = true,
                Behavior = new(ComputerUseEnabled: true, CloseToTray: true),
                Conversations = [new("Synthetic chat", [new("You", "A message", "12:00")], [])]
            }, profile.Id, profileKey);
            old.SaveChatGpt(vault);
            Assert.ThrowsAny<IOException>(() => LocalStore.OpenWithLegacyRoot(current, legacy));
            Assert.False(Directory.Exists(current));
        }

        string previous = Path.Combine(legacy, "workspace.aura");
        File.Move(Path.Combine(legacy, "workspace.kynovelt"), previous);
        byte[] original = File.ReadAllBytes(previous);
        var recovery = Directory.CreateDirectory(Path.Combine(legacy, "recovery"));
        File.WriteAllText(Path.Combine(recovery.FullName, "fixture.object"), "synthetic recovery object");
        try
        {
            using var moved = LocalStore.OpenWithLegacyRoot(current, legacy);
            Assert.False(moved.NeedsReset);
            Assert.False(Directory.Exists(legacy));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(current, "workspace.kynovelt")));
            Assert.False(File.Exists(Path.Combine(current, "workspace.aura")));
            Assert.Equal("synthetic recovery object", File.ReadAllText(Path.Combine(current, "recovery", "fixture.object")));
            Assert.True(moved.State.Dark);
            Assert.True(moved.State.Behavior!.ComputerUseEnabled);
            Assert.True(moved.State.Behavior.CloseToTray);
            Assert.Equal("A message", Assert.Single(Assert.Single(moved.State.Conversations).Messages).Text);
            Assert.Equal(profile.Id, moved.State.ActiveProfile);
            Assert.True(moved.ReadCredential(Assert.Single(moved.State.Profiles)) == profileKey);
            var loadedVault = moved.ReadChatGpt();
            Assert.NotNull(loadedVault);
            Assert.Equal(vault.HostId, loadedVault.HostId);
            var loadedAccount = Assert.Single(loadedVault.Accounts);
            Assert.Equal(account.ClientId, loadedAccount.ClientId);
            Assert.True(loadedAccount.Tokens!.AccessToken == accountToken);
        }
        finally
        {
            if (Directory.Exists(current)) Directory.Delete(current, true);
            if (Directory.Exists(legacy)) Directory.Delete(legacy, true);
        }
    }

    [Fact]
    public void LegacyRootDoesNotOverwriteExistingCurrentData()
    {
        using var fixture = new Fixture();
        var legacy = Path.Combine(fixture.Root, "AURA");
        var current = Path.Combine(fixture.Root, "KYNOVELT");
        try
        {
            using (var old = new LocalStore(legacy))
                old.Save(LocalState.Empty with { Dark = true });
            using (var currentStore = new LocalStore(current))
                currentStore.Save(LocalState.Empty with { Dark = false, Behavior = new(ComputerUseEnabled: true) });

            using var reopened = LocalStore.OpenWithLegacyRoot(current, legacy);
            Assert.False(reopened.State.Dark);
            Assert.True(reopened.State.Behavior!.ComputerUseEnabled);
            Assert.True(File.Exists(Path.Combine(legacy, "workspace.kynovelt")));
        }
        finally
        {
            if (Directory.Exists(current)) Directory.Delete(current, true);
            if (Directory.Exists(legacy)) Directory.Delete(legacy, true);
        }
    }

    private static SavedProfile Profile(bool remember = true) => new(Guid.NewGuid(), "Test profile", ProviderKind.OpenAI,
        ProviderConfiguration.From("OpenAI", "https://api.openai.com/v1", "sample", 5, ApiProtocol.ChatCompletions), remember);

    [Fact]
    public void DpapiRoundTripKeepsPlaintextOutOfMetadataAndArchive()
    {
        using var fixture = new Fixture();
        var profile = Profile();
        var marker = Guid.NewGuid().ToString("N");
        using (var store = fixture.Open())
            store.Save(LocalState.Empty with { Profiles = [profile], ActiveProfile = profile.Id }, profile.Id, marker);
        Assert.DoesNotContain(marker, Encoding.UTF8.GetString(File.ReadAllBytes(fixture.Snapshot)));
        using (var archive = ZipFile.OpenRead(fixture.Snapshot))
        {
            Assert.Equal(2, archive.Entries.Count);
            using var reader = new StreamReader(archive.GetEntry("state.json")!.Open());
            Assert.DoesNotContain(marker, reader.ReadToEnd());
        }
        using var restored = fixture.Open();
        Assert.True(restored.ReadCredential(restored.State.Profiles.Single()) == marker);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("path")]
    [InlineData("protocol")]
    [InlineData("kind")]
    [InlineData("model")]
    [InlineData("reference")]
    public void DpapiRejectsChangedBindings(string field)
    {
        using var fixture = new Fixture();
        using var store = fixture.Open();
        var p = Profile();
        var key = Guid.NewGuid().ToString("N");
        store.Save(LocalState.Empty with { Profiles = [p] }, p.Id, key);
        var modified = field switch
        {
            "host" => p with { Config = p.Config with { ApiBaseUrl = new("https://other.invalid/v1") } },
            "path" => p with { Config = p.Config with { ApiBaseUrl = new("https://fixture.invalid/other") } },
            "kind" => p with { Kind = ProviderKind.Anthropic },
            "protocol" => p with { Config = p.Config with { Protocol = ApiProtocol.Responses } },
            "model" => p with { Config = p.Config with { Model = "other" } },
            _ => p with { Config = p.Config with { Credential = new(Guid.NewGuid()) } }
        };
        Assert.Null(store.ReadCredential(modified));
        if (field is "host" or "path" or "kind")
            Assert.Throws<InvalidDataException>(() => store.Save(store.State with { Profiles = [modified] }));
        else
            Assert.Throws<ArgumentException>(() => store.Save(store.State with { Profiles = [modified] }));
        Assert.True(store.ReadCredential(p) == key);
    }

    [Fact]
    public void ReplacementAndDeletionRetirePreviousCredentialRecords()
    {
        using var fixture = new Fixture();
        using var store = fixture.Open();
        var p = Profile();
        var nextKey = Guid.NewGuid().ToString("N");
        store.Save(LocalState.Empty with { Profiles = [p] }, p.Id, Guid.NewGuid().ToString("N"));
        var replaced = p with { Config = p.Config with { Credential = new(Guid.NewGuid()) } };
        store.Save(store.State with { Profiles = [replaced] }, p.Id, nextKey);
        Assert.Null(store.ReadCredential(p));
        Assert.True(store.ReadCredential(replaced) == nextKey);
        store.Save(LocalState.Empty);
        Assert.Null(store.ReadCredential(replaced));
        using var archive = ZipFile.OpenRead(fixture.Snapshot);
        Assert.Equal("state.json", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public void InterruptedOrFailedReplacementKeepsLastCommittedSnapshot()
    {
        using var fixture = new Fixture();
        using (var store = fixture.Open())
        {
            store.Save(LocalState.Empty with { Dark = true });
            using var reader = new FileStream(fixture.Snapshot, FileMode.Open, FileAccess.Read, FileShare.Read);
            var error = Record.Exception(() => store.Save(LocalState.Empty));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.True(store.State.Dark);
            Assert.ThrowsAny<IOException>(() => fixture.Open());
        }
        File.WriteAllText(Path.Combine(fixture.Root, "workspace.pending"), "interrupted");
        using var restored = fixture.Open();
        Assert.True(restored.State.Dark);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "workspace.pending")));
    }

    [Fact]
    public void InvalidStoreRequiresExplicitClearAndRecovers()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Snapshot, "not a snapshot");
        using var store = fixture.Open();
        Assert.True(store.NeedsReset);
        Assert.Throws<IOException>(() => store.Save(LocalState.Empty));
        store.Clear();
        Assert.False(File.Exists(fixture.Snapshot));
        store.Save(LocalState.Empty with { Dark = true });
        Assert.True(store.State.Dark);
    }

    [Fact]
    public void CorruptCredentialIsUnavailableWhileMetadataRemainsAccessible()
    {
        using var fixture = new Fixture();
        var p = Profile();
        using (var store = fixture.Open())
            store.Save(LocalState.Empty with { Profiles = [p] }, p.Id, Guid.NewGuid().ToString("N"));
        using (var archive = ZipFile.Open(fixture.Snapshot, ZipArchiveMode.Update))
        {
            var blob = archive.Entries.Single(e => e.Name.EndsWith(".dpapi"));
            using var stream = blob.Open();
            stream.WriteByte(0xFF);
        }
        using var restored = fixture.Open();
        Assert.False(restored.NeedsReset);
        Assert.Null(restored.ReadCredential(Assert.Single(restored.State.Profiles)));
    }

    [Fact]
    public void RemovingOneDormantCredentialRetiresItsBindingAndPreservesOtherSecrets()
    {
        using var fixture = new Fixture();
        var supported = Profile();
        var temporary = new SavedProfile(Guid.NewGuid(), "Temporary fixture", ProviderKind.LegacyAgentRouter,
            ProviderConfiguration.From("Archived fixture", "https://retired.invalid/v1", "sample", 5, ApiProtocol.ChatCompletions), true);
        var inactive = temporary with { Id = Guid.NewGuid(), Kind = ProviderKind.Custom, DisplayName = "Other archived fixture" };
        var supportedKey = Guid.NewGuid().ToString("N");
        var sessionToken = Guid.NewGuid().ToString("N");
        var vault = new ChatGptVault(Guid.NewGuid(),
            [new("oaiapp_fixture", "fixture-subject", null, new(null, sessionToken, null, DateTimeOffset.UtcNow.AddHours(1), []), false)]);
        using (var store = fixture.Open())
        {
            store.Save(LocalState.Empty with { Profiles = [temporary], ActiveProfile = temporary.Id }, temporary.Id, Guid.NewGuid().ToString("N"));
            store.Save(store.State with { Profiles = [temporary, supported] }, supported.Id, supportedKey);
            store.Save(store.State with { Profiles = [temporary, supported, inactive] }, inactive.Id, Guid.NewGuid().ToString("N"));
            store.SaveChatGpt(vault);
        }

        string archivedEntry = $"credentials/{inactive.Id:N}.dpapi";
        byte[] ReadEncrypted(string name)
        {
            using var zip = ZipFile.OpenRead(fixture.Snapshot);
            using var input = zip.GetEntry(name)!.Open();
            return System.Security.Cryptography.SHA256.HashData(input);
        }
        var archivedHash = ReadEncrypted(archivedEntry);
        var vaultHash = ReadEncrypted("accounts/chatgpt.dpapi");
        var cleared = temporary.WithoutCredential();
        using (var store = fixture.Open())
        {
            Assert.Null(store.State.ActiveProfile);
            Assert.Null(store.ReadCredential(temporary));
            store.Save(store.State with { Profiles = [cleared, supported, inactive] });
        }
        Assert.Equal(archivedHash, ReadEncrypted(archivedEntry));
        Assert.Equal(vaultHash, ReadEncrypted("accounts/chatgpt.dpapi"));

        using var restored = fixture.Open();
        var saved = Assert.Single(restored.State.Profiles, p => p.Id == temporary.Id);
        Assert.False(saved.Remember);
        Assert.NotEqual(temporary.Config.Credential, saved.Config.Credential);
        Assert.Equal(temporary.Config.Destination, saved.Config.Destination);
        Assert.True(restored.ReadCredential(supported) == supportedKey);
        Assert.True(Assert.Single(restored.ReadChatGpt()!.Accounts).Tokens!.AccessToken == sessionToken);
        using var archive = ZipFile.OpenRead(fixture.Snapshot);
        Assert.Null(archive.GetEntry($"credentials/{temporary.Id:N}.dpapi"));
    }

    [Fact]
    public void RecentProjectsRoundTripPreservesNonSecretMetadataWithoutPermissionFlags()
    {
        var properties = typeof(SavedProject).GetProperties();
        Assert.Equal(
            ["Id", "Kind", "LastOpenedUtc", "Name", "RootPath"],
            properties.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(properties, p =>
            p.PropertyType == typeof(bool) ||
            p.Name.Contains("Perm", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains("Grant", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains("Writable", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains("Mode", StringComparison.OrdinalIgnoreCase));

        using var fixture = new Fixture();
        var projectA = new SavedProject(
            Guid.NewGuid(),
            "SampleDotNet",
            @"C:\Work\SampleDotNet",
            "C# / .NET",
            new DateTimeOffset(2026, 11, 30, 8, 15, 0, TimeSpan.Zero));
        var projectB = new SavedProject(
            Guid.NewGuid(),
            "PythonApp",
            @"D:\Projects\PythonApp",
            "Python",
            new DateTimeOffset(2026, 11, 29, 17, 45, 0, TimeSpan.Zero));

        using (var store = fixture.Open())
            store.Save(LocalState.Empty with { RecentProjects = [projectA, projectB] });

        using var restored = fixture.Open();
        Assert.False(restored.NeedsReset);
        Assert.NotNull(restored.State.RecentProjects);
        Assert.Equal([projectA, projectB], restored.State.RecentProjects);
    }

    [Fact]
    public void V1SnapshotOmittingRecentProjectsLoadsCleanly()
    {
        using var fixture = new Fixture();
        const string legacyJson = """{"Version":1,"Profiles":[],"ActiveProfile":null,"Dark":true,"Conversations":[]}""";
        using (var output = new FileStream(fixture.Snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        using (var entry = archive.CreateEntry("state.json").Open())
        using (var writer = new StreamWriter(entry, Encoding.UTF8))
            writer.Write(legacyJson);

        using var restored = fixture.Open();
        Assert.False(restored.NeedsReset);
        Assert.True(restored.State.Dark);
        Assert.Null(restored.State.RecentProjects);
    }

    [Fact]
    public void RecentProjectsValidationRejectsInvalidMetadata()
    {
        using var fixture = new Fixture();
        using var store = fixture.Open();

        SavedProject Valid(int index) => new(
            Guid.NewGuid(),
            $"Project-{index}",
            $@"C:\Projects\Item-{index}",
            "Generic",
            DateTimeOffset.UtcNow);

        // > 24 items
        var tooMany = Enumerable.Range(1, 25).Select(Valid).ToArray();
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with { RecentProjects = tooMany }));

        // Empty GUID
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.Empty, "Bad", @"C:\Projects\Bad", "Generic", DateTimeOffset.UtcNow)]
        }));

        // Empty, overlong, and relative RootPath
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "EmptyPath", "", "Generic", DateTimeOffset.UtcNow)]
        }));
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "OverlongPath", @"C:\" + new string('a', 240), "Generic", DateTimeOffset.UtcNow)]
        }));
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "RelativePath", @"relative\project", "Generic", DateTimeOffset.UtcNow)]
        }));

        // Duplicate Id
        var sharedId = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects =
            [
                new SavedProject(sharedId, "One", @"C:\Projects\One", "Generic", DateTimeOffset.UtcNow),
                new SavedProject(sharedId, "Two", @"C:\Projects\Two", "Generic", DateTimeOffset.UtcNow)
            ]
        }));

        // Duplicate case-insensitive RootPath
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects =
            [
                new SavedProject(Guid.NewGuid(), "Upper", @"C:\Projects\Same", "Generic", DateTimeOffset.UtcNow),
                new SavedProject(Guid.NewGuid(), "Lower", @"c:\projects\same", "Generic", DateTimeOffset.UtcNow)
            ]
        }));

        // Control characters in Name, RootPath, or Kind
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "Bad\nName", @"C:\Projects\Ctrl1", "Generic", DateTimeOffset.UtcNow)]
        }));
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "CtrlPath", "C:\\Projects\\Bad\tPath", "Generic", DateTimeOffset.UtcNow)]
        }));
        Assert.Throws<InvalidDataException>(() => store.Save(LocalState.Empty with
        {
            RecentProjects = [new SavedProject(Guid.NewGuid(), "CtrlKind", @"C:\Projects\Ctrl3", "Gen\0eric", DateTimeOffset.UtcNow)]
        }));
    }

    [Fact]
    public void ApplicationBehaviorSettingsRoundTripAndValidationWork()
    {
        using var fixture = new Fixture();
        var custom = new ApplicationSettings(
            CloseToTray: true,
            LaunchAtStartup: false,
            StartHiddenInTray: true,
            EnableGlobalShortcuts: false,
            OpenShortcut: "Ctrl+Shift+A",
            EmergencyStopShortcut: "Ctrl+Alt+Shift+F10",
            EnableApprovalNotifications: false,
            TrayHideExplained: true);

        using (var store = fixture.Open())
            store.Save(LocalState.Empty with { Behavior = custom });

        using (var restored = fixture.Open())
        {
            Assert.False(restored.NeedsReset);
            Assert.Equal(custom, restored.State.Behavior);
        }

        // Legacy v1 JSON omitting Behavior loads cleanly.
        using (var store2 = fixture.Open())
            store2.Clear();
        const string legacyJson = """{"Version":1,"Profiles":[],"ActiveProfile":null,"Dark":false,"Conversations":[]}""";
        using (var output = new FileStream(fixture.Snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        using (var entry = archive.CreateEntry("state.json").Open())
        using (var writer = new StreamWriter(entry, Encoding.UTF8))
            writer.Write(legacyJson);

        using (var legacyRestored = fixture.Open())
        {
            Assert.False(legacyRestored.NeedsReset);
            Assert.Null(legacyRestored.State.Behavior);
        }

        using var validateStore = fixture.Open();
        Assert.Throws<InvalidDataException>(() => validateStore.Save(LocalState.Empty with
        {
            Behavior = ApplicationSettings.Default with { OpenShortcut = new string('A', 65) }
        }));
        Assert.Throws<InvalidDataException>(() => validateStore.Save(LocalState.Empty with
        {
            Behavior = ApplicationSettings.Default with { EmergencyStopShortcut = "Ctrl+\nF12" }
        }));
    }

    [Fact]
    public void ComputerUsePreferenceRoundTripsAndLegacySnapshotsDefaultFalse()
    {
        Assert.False(ApplicationSettings.Default.ComputerUseEnabled);

        using var fixture = new Fixture();
        using (var store = fixture.Open())
            store.Save(LocalState.Empty with { Behavior = ApplicationSettings.Default with { ComputerUseEnabled = true } });

        using (var restored = fixture.Open())
        {
            Assert.False(restored.NeedsReset);
            Assert.True(restored.State.Behavior!.ComputerUseEnabled);
        }

        // Legacy Task 12 Behavior JSON omitting ComputerUseEnabled must default it to false.
        using (var store2 = fixture.Open())
            store2.Clear();
        const string task12Json = """
            {"Version":1,"Profiles":[],"ActiveProfile":null,"Dark":false,"Conversations":[],"RecentProjects":[],
             "Behavior":{"CloseToTray":true,"LaunchAtStartup":false,"StartHiddenInTray":false,"EnableGlobalShortcuts":true,
             "OpenShortcut":"Ctrl+Alt+Space","EmergencyStopShortcut":"Ctrl+Alt+Shift+F12","EnableApprovalNotifications":true,"TrayHideExplained":true}}
            """;
        using (var output = new FileStream(fixture.Snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        using (var entry = archive.CreateEntry("state.json").Open())
        using (var writer = new StreamWriter(entry, Encoding.UTF8))
            writer.Write(task12Json);

        using var legacyRestored = fixture.Open();
        Assert.False(legacyRestored.NeedsReset);
        Assert.True(legacyRestored.State.Behavior!.CloseToTray);
        Assert.False(legacyRestored.State.Behavior.ComputerUseEnabled);
    }
}
