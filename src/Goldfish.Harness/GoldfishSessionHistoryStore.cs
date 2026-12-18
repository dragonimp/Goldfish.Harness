using System.Collections.Concurrent;
using System.Text.Json;

namespace Goldfish.Harness;

public sealed class GoldfishSessionHistoryStore
{
    private const int MaxMessagesPerSession = 100;
    private const long MaxHistoryFileBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _sessionsDir;
    private readonly ConcurrentDictionary<string, ReasoningStrategySelection> _reasoningSelections = new(StringComparer.Ordinal);

    public GoldfishSessionHistoryStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".goldfish",
            "sessions"))
    {
    }

    public GoldfishSessionHistoryStore(string sessionsDir)
    {
        _sessionsDir = sessionsDir;
        Directory.CreateDirectory(_sessionsDir);
    }

    public async Task<List<ChatMessage>> LoadAsync(string sessionId)
    {
        var path = GetPath(sessionId);
        if (!File.Exists(path)) return [];
        await using var stream = File.OpenRead(path);
        EnsureSize(stream.Length);
        var history = new Queue<ChatMessage>();
        await foreach (var message in JsonSerializer.DeserializeAsyncEnumerable<ChatMessage>(stream, JsonOptions))
        {
            if (message is null) continue;
            if (history.Count == MaxMessagesPerSession) history.Dequeue();
            history.Enqueue(message);
        }
        return history.ToList();
    }

    public async Task AppendTurnAsync(string sessionId, string userText, string assistantText)
    {
        var history = await LoadAsync(sessionId);
        history.Add(new ChatMessage { Role = "user", Content = userText });
        history.Add(new ChatMessage { Role = "assistant", Content = assistantText });
        if (history.Count > MaxMessagesPerSession)
        {
            history = history.Skip(history.Count - MaxMessagesPerSession).ToList();
        }

        EnsureSize(history.Sum(message => (long)message.Content.Length));
        var path = GetPath(sessionId);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, history, JsonOptions);
                EnsureSize(stream.Length);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public ReasoningStrategySelection? GetReasoningSelection(string sessionId)
        => _reasoningSelections.TryGetValue(NormalizeSessionId(sessionId), out var selection)
            ? selection
            : null;

    public void SetReasoningSelection(string sessionId, ReasoningStrategySelection selection)
        => _reasoningSelections[NormalizeSessionId(sessionId)] = selection;

    public void ClearReasoningSelection(string sessionId)
        => _reasoningSelections.TryRemove(NormalizeSessionId(sessionId), out _);

    public Task ResetAsync(string sessionId)
    {
        ClearReasoningSelection(sessionId);
        var path = GetPath(sessionId);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    private static void EnsureSize(long length)
    {
        if (length > MaxHistoryFileBytes)
            throw new InvalidDataException($"Runtime protocol frame exceeded the {MaxHistoryFileBytes} size limit. Read or return large data in smaller pages.");
    }

    private string GetPath(string sessionId)
    {
        var safe = NormalizeSessionId(sessionId);
        return Path.Combine(_sessionsDir, $"{safe}.json");
    }

    private static string NormalizeSessionId(string sessionId)
    {
        var safe = string.Concat((sessionId ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        if (string.IsNullOrEmpty(safe)) safe = "default";
        return safe;
    }
}
