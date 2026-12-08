using System.Text.Json;

namespace KYNOVELT.Storage;

public sealed record SkillDefinition(
    Guid Id,
    string Name,
    string Description,
    string TriggerPattern,
    string[] Steps,
    string[] RequiredTools,
    string? Scope,
    bool Enabled,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int Version = 1,
    int UsageCount = 0);

public sealed record SkillRevision(
    int Version,
    SkillDefinition? Snapshot,
    string Operation,
    DateTimeOffset TimestampUtc);

internal sealed record SkillStoreDocument(
    int SchemaVersion,
    SkillDefinition[] Skills,
    Dictionary<Guid, SkillRevision[]> History,
    Guid[] ChangeOrder);

public sealed class SkillStore
{
    private const int MaxSkills = 500;
    private const int MaxRevisionsPerSkill = 20;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object gate = new();
    private readonly string dataFile;
    private readonly string pendingFile;
    private readonly TimeProvider clock;
    private readonly List<SkillDefinition> skills = [];
    private readonly Dictionary<Guid, List<SkillRevision>> history = [];
    private readonly Stack<Guid> undoOrder = new();

    public string RootDirectory { get; }
    public static string DefaultRoot => Path.Combine(LocalStore.DefaultRoot, "skills");

    public event Action? Changed;

    public SkillStore(string? rootDirectory = null, TimeProvider? clock = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRoot : Path.GetFullPath(rootDirectory);
        this.clock = clock ?? TimeProvider.System;
        SecretGuard.EnsureSafeDirectory(RootDirectory);
        dataFile = Path.Combine(RootDirectory, "skills.json");
        pendingFile = Path.Combine(RootDirectory, "skills.pending");
        Load();
    }

    public IReadOnlyList<SkillDefinition> ListAll()
    {
        lock (gate) return skills.OrderByDescending(s => s.UpdatedAtUtc).ToArray();
    }

    public SkillDefinition? Get(Guid id)
    {
        lock (gate) return skills.FirstOrDefault(s => s.Id == id);
    }

    public SkillDefinition? FindByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        lock (gate) return skills.FirstOrDefault(s => s.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public SkillDefinition Add(
        string name,
        string description,
        string triggerPattern,
        IEnumerable<string> steps,
        IEnumerable<string>? requiredTools = null,
        string? scope = null,
        bool enabled = true)
    {
        var normalizedName = ValidateText(name, nameof(name), 120);
        var normalizedDesc = ValidateText(description, nameof(description), 1024);
        var normalizedTrigger = ValidateText(triggerPattern, nameof(triggerPattern), 512);
        var normalizedSteps = NormalizeItems(steps, nameof(steps), 32, 1024);
        if (normalizedSteps.Length == 0)
            throw new ArgumentException("At least one skill step is required.", nameof(steps));
        var normalizedTools = NormalizeItems(requiredTools, nameof(requiredTools), 24, 120);
        var normalizedScope = NormalizeOptional(scope, nameof(scope), 240);
        var now = clock.GetUtcNow();

        var skill = new SkillDefinition(
            Guid.NewGuid(),
            normalizedName,
            normalizedDesc,
            normalizedTrigger,
            normalizedSteps,
            normalizedTools,
            normalizedScope,
            enabled,
            now,
            now,
            Version: 1,
            UsageCount: 0);

        lock (gate)
        {
            if (skills.Count >= MaxSkills)
                throw new InvalidOperationException("Skill store capacity reached.");
            if (skills.Any(s => s.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Skill '{normalizedName}' already exists.");
            skills.Add(skill);
            RecordRevisionLocked(skill.Id, skill, "Add", now);
            PersistLocked();
        }
        Changed?.Invoke();
        return skill;
    }

    public SkillDefinition Update(
        Guid id,
        string? description = null,
        string? triggerPattern = null,
        IEnumerable<string>? steps = null,
        IEnumerable<string>? requiredTools = null,
        string? scope = null,
        bool? enabled = null)
    {
        string? normalizedDesc = description == null ? null : ValidateText(description, nameof(description), 1024);
        string? normalizedTrigger = triggerPattern == null ? null : ValidateText(triggerPattern, nameof(triggerPattern), 512);
        string[]? normalizedSteps = steps == null ? null : NormalizeItems(steps, nameof(steps), 32, 1024);
        if (normalizedSteps is { Length: 0 })
            throw new ArgumentException("At least one skill step is required.", nameof(steps));
        string[]? normalizedTools = requiredTools == null ? null : NormalizeItems(requiredTools, nameof(requiredTools), 24, 120);
        string? normalizedScope = scope == null ? null : NormalizeOptional(scope, nameof(scope), 240);
        var now = clock.GetUtcNow();

        SkillDefinition updated;
        lock (gate)
        {
            int idx = skills.FindIndex(s => s.Id == id);
            if (idx < 0) throw new KeyNotFoundException($"Skill '{id}' was not found.");
            var current = skills[idx];
            updated = current with
            {
                Description = normalizedDesc ?? current.Description,
                TriggerPattern = normalizedTrigger ?? current.TriggerPattern,
                Steps = normalizedSteps ?? current.Steps,
                RequiredTools = normalizedTools ?? current.RequiredTools,
                Scope = scope is null ? current.Scope : normalizedScope,
                Enabled = enabled ?? current.Enabled,
                UpdatedAtUtc = now,
                Version = current.Version + 1
            };
            skills[idx] = updated;
            RecordRevisionLocked(updated.Id, updated, "Update", now);
            PersistLocked();
        }
        Changed?.Invoke();
        return updated;
    }

    public SkillDefinition Upsert(
        string name,
        string description,
        string triggerPattern,
        IEnumerable<string> steps,
        IEnumerable<string>? requiredTools = null,
        string? scope = null,
        bool enabled = true)
    {
        var existing = FindByName(name);
        return existing != null
            ? Update(existing.Id, description, triggerPattern, steps, requiredTools, scope, enabled)
            : Add(name, description, triggerPattern, steps, requiredTools, scope, enabled);
    }

    public bool RecordUsage(Guid id)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            int idx = skills.FindIndex(s => s.Id == id);
            if (idx < 0) return false;
            var current = skills[idx];
            skills[idx] = current with { UsageCount = current.UsageCount + 1, UpdatedAtUtc = now };
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    public bool Delete(Guid id)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            int idx = skills.FindIndex(s => s.Id == id);
            if (idx < 0) return false;
            var current = skills[idx];
            skills.RemoveAt(idx);
            RecordRevisionLocked(id, null, "Delete", now, current.Version + 1);
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    public bool DeleteByName(string name)
    {
        var existing = FindByName(name);
        return existing != null && Delete(existing.Id);
    }

    public IReadOnlyList<SkillDefinition> Search(
        string? query,
        string? scope = null,
        bool enabledOnly = false,
        int limit = 50)
    {
        if (limit <= 0) return [];
        string? q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        string? s = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();

        lock (gate)
        {
            return skills
                .Where(sk => !enabledOnly || sk.Enabled)
                .Where(sk => s == null || string.Equals(sk.Scope, s, StringComparison.OrdinalIgnoreCase))
                .Where(sk => q == null ||
                             sk.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             sk.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             sk.TriggerPattern.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             sk.Steps.Any(st => st.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(sk => sk.UsageCount)
                .ThenByDescending(sk => sk.UpdatedAtUtc)
                .Take(limit)
                .ToArray();
        }
    }

    public IReadOnlyList<SkillRevision> GetHistory(Guid id)
    {
        lock (gate)
            return history.TryGetValue(id, out var list) ? list.ToArray() : [];
    }

    public SkillDefinition? Rollback(Guid id, int targetVersion)
    {
        var now = clock.GetUtcNow();
        SkillDefinition? restored;
        lock (gate)
        {
            if (!history.TryGetValue(id, out var list)) return null;
            var targetRev = list.FirstOrDefault(r => r.Version == targetVersion);
            if (targetRev == null) return null;

            int idx = skills.FindIndex(s => s.Id == id);
            if (targetRev.Snapshot is null)
            {
                if (idx >= 0) skills.RemoveAt(idx);
                RecordRevisionLocked(id, null, $"RollbackToV{targetVersion}", now, (list.LastOrDefault()?.Version ?? targetVersion) + 1);
                restored = null;
            }
            else
            {
                int nextVersion = Math.Max(targetRev.Snapshot.Version, (list.LastOrDefault()?.Version ?? 0)) + 1;
                restored = targetRev.Snapshot with { UpdatedAtUtc = now, Version = nextVersion };
                if (idx >= 0) skills[idx] = restored;
                else skills.Add(restored);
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
            int idx = skills.FindIndex(s => s.Id == id);
            if (list.Count == 0 || list[^1].Snapshot is null)
            {
                if (idx >= 0) skills.RemoveAt(idx);
            }
            else
            {
                var previous = list[^1].Snapshot! with { UpdatedAtUtc = now };
                if (idx >= 0) skills[idx] = previous;
                else skills.Add(previous);
            }
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    private void RecordRevisionLocked(Guid id, SkillDefinition? snapshot, string operation, DateTimeOffset at, int? versionOverride = null)
    {
        if (!history.TryGetValue(id, out var list))
        {
            list = [];
            history[id] = list;
        }
        int ver = versionOverride ?? snapshot?.Version ?? ((list.LastOrDefault()?.Version ?? 0) + 1);
        list.Add(new SkillRevision(ver, snapshot, operation, at));
        while (list.Count > MaxRevisionsPerSkill) list.RemoveAt(0);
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
            var doc = JsonSerializer.Deserialize<SkillStoreDocument>(stream, JsonOptions);
            if (doc is null) return;
            skills.Clear();
            skills.AddRange(doc.Skills ?? []);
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
        var doc = new SkillStoreDocument(
            1,
            skills.ToArray(),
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

    private static string[] NormalizeItems(IEnumerable<string>? items, string param, int maxCount, int maxLen)
    {
        if (items == null) return [];
        return items
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Select(i => ValidateText(i, param, maxLen))
            .Take(maxCount)
            .ToArray();
    }
}
