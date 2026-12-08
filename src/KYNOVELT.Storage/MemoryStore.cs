using System.Text.Json;

namespace KYNOVELT.Storage;

public enum MemoryCategory
{
    UserPreference,
    ProjectFact,
    MistakeNote,
    WorkflowContext
}

public sealed record MemoryEntry(
    Guid Id,
    MemoryCategory Category,
    string Key,
    string Value,
    string? Scope,
    string[] Tags,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int Version = 1);

public sealed record MemoryRevision(
    int Version,
    MemoryEntry? Snapshot,
    string Operation,
    DateTimeOffset TimestampUtc);

internal sealed record MemoryStoreDocument(
    int SchemaVersion,
    MemoryEntry[] Entries,
    Dictionary<Guid, MemoryRevision[]> History,
    Guid[] ChangeOrder);

public sealed class MemoryStore
{
    private const int MaxEntries = 2000;
    private const int MaxRevisionsPerEntry = 20;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object gate = new();
    private readonly string dataFile;
    private readonly string pendingFile;
    private readonly TimeProvider clock;
    private readonly List<MemoryEntry> entries = [];
    private readonly Dictionary<Guid, List<MemoryRevision>> history = [];
    private readonly Stack<Guid> undoOrder = new();

    public string RootDirectory { get; }
    public static string DefaultRoot => Path.Combine(LocalStore.DefaultRoot, "memory");

    public event Action? Changed;

    public MemoryStore(string? rootDirectory = null, TimeProvider? clock = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRoot : Path.GetFullPath(rootDirectory);
        this.clock = clock ?? TimeProvider.System;
        SecretGuard.EnsureSafeDirectory(RootDirectory);
        dataFile = Path.Combine(RootDirectory, "memories.json");
        pendingFile = Path.Combine(RootDirectory, "memories.pending");
        Load();
    }

    public IReadOnlyList<MemoryEntry> ListAll()
    {
        lock (gate) return entries.OrderByDescending(e => e.UpdatedAtUtc).ToArray();
    }

    public MemoryEntry? Get(Guid id)
    {
        lock (gate) return entries.FirstOrDefault(e => e.Id == id);
    }

    public MemoryEntry Add(
        MemoryCategory category,
        string key,
        string value,
        string? scope = null,
        IEnumerable<string>? tags = null)
    {
        var normalizedKey = ValidateText(key, nameof(key), 240);
        var normalizedValue = ValidateText(value, nameof(value), 8192);
        var normalizedScope = NormalizeOptional(scope, nameof(scope), 240);
        var normalizedTags = NormalizeTags(tags);
        var now = clock.GetUtcNow();

        var entry = new MemoryEntry(
            Guid.NewGuid(),
            category,
            normalizedKey,
            normalizedValue,
            normalizedScope,
            normalizedTags,
            now,
            now,
            Version: 1);

        lock (gate)
        {
            if (entries.Count >= MaxEntries)
                throw new InvalidOperationException("Memory store capacity reached.");
            entries.Add(entry);
            RecordRevisionLocked(entry.Id, entry, "Add", now);
            PersistLocked();
        }

        Changed?.Invoke();
        return entry;
    }

    public MemoryEntry Update(
        Guid id,
        string value,
        string? scope = null,
        IEnumerable<string>? tags = null)
    {
        var normalizedValue = ValidateText(value, nameof(value), 8192);
        var normalizedScope = NormalizeOptional(scope, nameof(scope), 240);
        var normalizedTags = tags == null ? null : NormalizeTags(tags);
        var now = clock.GetUtcNow();

        MemoryEntry updated;
        lock (gate)
        {
            int idx = entries.FindIndex(e => e.Id == id);
            if (idx < 0) throw new KeyNotFoundException($"Memory '{id}' was not found.");
            var current = entries[idx];
            updated = current with
            {
                Value = normalizedValue,
                Scope = scope is null ? current.Scope : normalizedScope,
                Tags = normalizedTags ?? current.Tags,
                UpdatedAtUtc = now,
                Version = current.Version + 1
            };
            entries[idx] = updated;
            RecordRevisionLocked(updated.Id, updated, "Update", now);
            PersistLocked();
        }

        Changed?.Invoke();
        return updated;
    }

    public MemoryEntry Upsert(
        MemoryCategory category,
        string key,
        string value,
        string? scope = null,
        IEnumerable<string>? tags = null)
    {
        var normalizedKey = ValidateText(key, nameof(key), 240);
        var normalizedScope = NormalizeOptional(scope, nameof(scope), 240);

        Guid? existingId;
        lock (gate)
        {
            existingId = entries.FirstOrDefault(e =>
                e.Category == category &&
                string.Equals(e.Key, normalizedKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Scope ?? "", normalizedScope ?? "", StringComparison.OrdinalIgnoreCase))?.Id;
        }

        return existingId is { } id
            ? Update(id, value, normalizedScope, tags)
            : Add(category, normalizedKey, value, normalizedScope, tags);
    }

    public bool Delete(Guid id)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            int idx = entries.FindIndex(e => e.Id == id);
            if (idx < 0) return false;
            var current = entries[idx];
            entries.RemoveAt(idx);
            RecordRevisionLocked(id, null, "Delete", now, current.Version + 1);
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    public int DeleteByKey(string key, MemoryCategory? category = null, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return 0;
        string trimmedKey = key.Trim();
        string? normalizedScope = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();
        var now = clock.GetUtcNow();
        int removed = 0;

        lock (gate)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var current = entries[i];
                if (!string.Equals(current.Key, trimmedKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (category != null && current.Category != category.Value) continue;
                if (normalizedScope != null && !string.Equals(current.Scope, normalizedScope, StringComparison.OrdinalIgnoreCase)) continue;

                entries.RemoveAt(i);
                RecordRevisionLocked(current.Id, null, "Delete", now, current.Version + 1);
                removed++;
            }

            if (removed > 0)
                PersistLocked();
        }

        if (removed > 0)
            Changed?.Invoke();
        return removed;
    }

    public IReadOnlyList<MemoryEntry> Search(
        string? query,
        MemoryCategory? category = null,
        string? scope = null,
        int limit = 50)
    {
        if (limit <= 0) return [];
        string? q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        string? s = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();

        lock (gate)
        {
            return entries
                .Where(e => category == null || e.Category == category.Value)
                .Where(e => s == null || string.Equals(e.Scope, s, StringComparison.OrdinalIgnoreCase))
                .Where(e => q == null ||
                            e.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Value.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            (e.Scope?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            e.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => e.UpdatedAtUtc)
                .Take(limit)
                .ToArray();
        }
    }

    public IReadOnlyList<MemoryRevision> GetHistory(Guid id)
    {
        lock (gate)
            return history.TryGetValue(id, out var list) ? list.ToArray() : [];
    }

    public MemoryEntry? Rollback(Guid id, int targetVersion)
    {
        var now = clock.GetUtcNow();
        MemoryEntry? restored;
        lock (gate)
        {
            if (!history.TryGetValue(id, out var list)) return null;
            var targetRev = list.FirstOrDefault(r => r.Version == targetVersion);
            if (targetRev == null) return null;

            int idx = entries.FindIndex(e => e.Id == id);
            if (targetRev.Snapshot is null)
            {
                if (idx >= 0) entries.RemoveAt(idx);
                RecordRevisionLocked(id, null, $"RollbackToV{targetVersion}", now, (list.LastOrDefault()?.Version ?? targetVersion) + 1);
                restored = null;
            }
            else
            {
                int nextVersion = Math.Max(targetRev.Snapshot.Version, (list.LastOrDefault()?.Version ?? 0)) + 1;
                restored = targetRev.Snapshot with { UpdatedAtUtc = now, Version = nextVersion };
                if (idx >= 0) entries[idx] = restored;
                else entries.Add(restored);
                RecordRevisionLocked(id, restored, $"RollbackToV{targetVersion}", now, nextVersion);
            }
            PersistLocked();
        }
        Changed?.Invoke();
        return restored;
    }

    public bool UndoLastChange()
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (undoOrder.Count == 0) return false;
            var id = undoOrder.Pop();
            if (!history.TryGetValue(id, out var list) || list.Count == 0) return false;

            list.RemoveAt(list.Count - 1);
            int idx = entries.FindIndex(e => e.Id == id);
            if (list.Count == 0 || list[^1].Snapshot is null)
            {
                if (idx >= 0) entries.RemoveAt(idx);
            }
            else
            {
                var previous = list[^1].Snapshot! with { UpdatedAtUtc = now };
                if (idx >= 0) entries[idx] = previous;
                else entries.Add(previous);
            }
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    private void RecordRevisionLocked(Guid id, MemoryEntry? snapshot, string operation, DateTimeOffset at, int? versionOverride = null)
    {
        if (!history.TryGetValue(id, out var list))
        {
            list = [];
            history[id] = list;
        }
        int ver = versionOverride ?? snapshot?.Version ?? ((list.LastOrDefault()?.Version ?? 0) + 1);
        list.Add(new MemoryRevision(ver, snapshot, operation, at));
        while (list.Count > MaxRevisionsPerEntry) list.RemoveAt(0);
        undoOrder.Push(id);
    }

    private void Load()
    {
        lock (gate)
        {
            SecretGuard.EnsureNotReparseFile(pendingFile);
            File.Delete(pendingFile);
            SecretGuard.EnsureNotReparseFile(dataFile);
            if (!File.Exists(dataFile)) return;
            using var stream = new FileStream(dataFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var doc = JsonSerializer.Deserialize<MemoryStoreDocument>(stream, JsonOptions);
            if (doc is null) return;
            entries.Clear();
            entries.AddRange(doc.Entries ?? []);
            history.Clear();
            if (doc.History != null)
            {
                foreach (var pair in doc.History)
                    history[pair.Key] = [.. pair.Value];
            }
            undoOrder.Clear();
            if (doc.ChangeOrder != null)
            {
                foreach (var id in doc.ChangeOrder.Reverse())
                    undoOrder.Push(id);
            }
        }
    }

    private void PersistLocked()
    {
        SecretGuard.EnsureSafeDirectory(RootDirectory);
        SecretGuard.EnsureNotReparseFile(dataFile);
        SecretGuard.EnsureNotReparseFile(pendingFile);
        var doc = new MemoryStoreDocument(
            1,
            entries.ToArray(),
            history.ToDictionary(p => p.Key, p => p.Value.ToArray()),
            undoOrder.Take(100).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        try
        {
            using (var fs = new FileStream(pendingFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(pendingFile, dataFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(pendingFile)) File.Delete(pendingFile);
        }
    }

    private static string ValidateText(string value, string param, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value is required.", param);
        string trimmed = value.Trim();
        if (trimmed.Length > maxLen) throw new ArgumentException($"Value exceeds {maxLen} characters.", param);
        SecretGuard.EnsureNonSecret(trimmed, param);
        return trimmed;
    }

    private static string? NormalizeOptional(string? value, string param, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.Length > maxLen) throw new ArgumentException($"Value exceeds {maxLen} characters.", param);
        SecretGuard.EnsureNonSecret(trimmed, param);
        return trimmed;
    }

    private static string[] NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags == null) return [];
        return tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => ValidateText(t, nameof(tags), 64))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();
    }
}
