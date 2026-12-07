using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Goldfish.Acp;
using Goldfish.Acp.Protocol.V1;
using Goldfish.Harness;

await using var host = new AcpHost(Console.In, Console.Out, Console.Error);
return await host.RunAsync();

public static class AcpHostAssembly;

internal sealed class AcpHost(TextReader input, TextWriter output, TextWriter error) : AcpAgentBase, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, HostSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveRun> _activeRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostRuntimeScope> _runtimeScopes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly GoldfishAcpEventProjector _projector = new();
    private readonly HarnessStateOptions _stateOptions = ReadHarnessStateOptions();

    public async Task<int> RunAsync()
    {
        string? line;
        while ((line = await input.ReadLineAsync()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException ex)
            {
                await WriteAsync(GoldfishAcpProtocol.Error(null, -32700, ex.Message));
                continue;
            }

            using (document)
            {
                var request = document.RootElement.Clone();
                var method = ReadString(request, "method");
                var id = request.TryGetProperty("id", out var idElement) ? idElement.Clone() : default(JsonElement?);
                try
                {
                    switch (method)
                    {
                        case "initialize":
                            await WriteAsync(GoldfishAcpProtocol.Response(id, await InitializeAsync(
                                DeserializeParams<InitializeRequest>(request), CancellationToken.None)));
                            break;
                        case "session/new":
                            await CreateSessionAsync(id, request);
                            break;
                        case "session/prompt":
                            StartPrompt(id, request);
                            break;
                        case "session/cancel":
                            await CancelSessionAsync(id, request);
                            break;
                        case "session/reset":
                            await ResetSessionAsync(id, request);
                            break;
                        case "shutdown":
                            foreach (var run in _activeRuns.Values) run.Cancel();
                            await WriteAsync(GoldfishAcpProtocol.Response(id, new { }));
                            return 0;
                        default:
                            await WriteAsync(GoldfishAcpProtocol.Error(id, -32601, $"Unsupported ACP method: {method}"));
                            break;
                    }
                }
                catch (Exception ex)
                {
                    await error.WriteLineAsync(ex.ToString());
                    await WriteAsync(GoldfishAcpProtocol.Error(id, -32603, ex.Message));
                }
            }
        }

        foreach (var run in _activeRuns.Values) run.Cancel();
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var run in _activeRuns.Values) run.Cancel();
        foreach (var scope in _runtimeScopes.Values) await scope.DisposeAsync();
        _writeLock.Dispose();
    }

    public override ValueTask<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct)
        => ValueTask.FromResult(AcpProtocol.Convert<InitializeResponse>(GoldfishAcpProtocol.InitializeResult(
            "Goldfish.Harness",
            typeof(AcpHost).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            SqliteHarnessStateStore.CurrentSchemaVersion,
            _stateOptions.Mode.ToString())));

    public override ValueTask<NewSessionResponse> NewSessionAsync(NewSessionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Cwd) || !Path.IsPathFullyQualified(request.Cwd))
            throw new InvalidOperationException("session/new requires an absolute cwd.");
        var parameters = JsonSerializer.SerializeToElement(request, AcpJson.Options);
        var sessionId = ReadRequestedSessionId(parameters) ?? Guid.NewGuid().ToString("N");
        var runtime = ReadRuntime(parameters);
        var scope = _runtimeScopes.GetOrAdd(runtime.StateRoot,
            root => new HostRuntimeScope(root, _stateOptions));
        var session = new HostSession(sessionId, Path.GetFullPath(request.Cwd), runtime, scope);
        if (!_sessions.TryAdd(sessionId, session))
            throw new InvalidOperationException($"ACP session already exists: {sessionId}");
        return ValueTask.FromResult(AcpProtocol.Convert<NewSessionResponse>(new
        {
            sessionId,
            _meta = new { agentfree = new { runtime = "goldfish-harness", cwd = session.Cwd } }
        }));
    }

    private async Task CreateSessionAsync(JsonElement? id, JsonElement request)
    {
        await WriteAsync(GoldfishAcpProtocol.Response(id, await NewSessionAsync(
            DeserializeParams<NewSessionRequest>(request), CancellationToken.None)));
    }

    private void StartPrompt(JsonElement? id, JsonElement request)
    {
        var promptRequest = DeserializeParams<PromptRequest>(request);
        var sessionId = promptRequest.SessionId;
        if (!_sessions.ContainsKey(sessionId))
            throw new InvalidOperationException($"ACP session not found: {sessionId}");
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await PromptAsync(promptRequest, new JsonLineSessionContext(this, sessionId), CancellationToken.None);
                await WriteAsync(new AcpJsonRpcResponse<PromptResponse>(id, result));
            }
            catch (Exception ex)
            {
                await error.WriteLineAsync(ex.ToString());
                await WriteAsync(GoldfishAcpProtocol.RuntimeError(sessionId, ex.Message, ex.GetType().Name));
                await WriteAsync(GoldfishAcpProtocol.Error(id, -32603, ex.Message, new
                {
                    sessionId,
                    code = ex.GetType().Name
                }));
            }
        });
    }

    public override async ValueTask<PromptResponse> PromptAsync(
        PromptRequest request,
        IAcpSessionContext context,
        CancellationToken ct)
    {
        if (!_sessions.TryGetValue(request.SessionId, out var session))
            throw new InvalidOperationException($"ACP session not found: {request.SessionId}");
        var run = new ActiveRun();
        if (!_activeRuns.TryAdd(request.SessionId, run))
        {
            run.Dispose();
            throw new InvalidOperationException($"ACP session already has an active run: {request.SessionId}");
        }
        var parameters = JsonSerializer.SerializeToElement(request, AcpJson.Options);
        var prompt = ReadPrompt(parameters);
        var promptMetadata = ReadPromptMetadata(parameters);
        var turnId = string.IsNullOrWhiteSpace(promptMetadata.TurnId) ? $"harness-{Guid.NewGuid():n}" : promptMetadata.TurnId;
        var requestId = string.IsNullOrWhiteSpace(promptMetadata.RequestId) ? Guid.NewGuid().ToString("n") : promptMetadata.RequestId;
        run.BindRuntimeCancellation(() => session.Scope.Runtime.Cancel(turnId));
        try
        {
            var stopReason = await ExecutePromptAsync(session, prompt, promptMetadata, turnId, requestId, context, run.Token);
            if (run.CancelRequested) stopReason = "cancelled";
            return new PromptResponse { StopReason = stopReason };
        }
        catch (OperationCanceledException) when (run.CancelRequested)
        {
            return new PromptResponse { StopReason = "cancelled" };
        }
        catch (Exception) when (run.CancelRequested)
        {
            return new PromptResponse { StopReason = "cancelled" };
        }
        finally
        {
            _activeRuns.TryRemove(request.SessionId, out _);
            run.Completion.TrySetResult();
            run.Dispose();
        }
    }

    private async Task<string> ExecutePromptAsync(
        HostSession session,
        string prompt,
        HostPromptMetadata promptMetadata,
        string turnId,
        string requestId,
        IAcpSessionContext acpContext,
        CancellationToken ct)
    {
        var runtime = session.Runtime;
        using var chatClient = new WhitespacePreservingOpenAiChatClient(
            runtime.BaseUrl,
            runtime.ApiKey,
            runtime.Model,
            runtime.Headers,
            runtime.MaxOutputTokens);
        var contextForTurn = MergeContext(runtime.Context, promptMetadata.Context);
        // A sender's credentials are never stored in the session or registry cache.
        var tools = promptMetadata.SenderMcpServers.Count == 0
            ? await session.Scope.GetToolsAsync(session.Cwd, runtime, ct)
            : await HostToolRegistry.CreateAsync(session.Cwd, contextForTurn,
                runtime.McpServers.Concat(promptMetadata.SenderMcpServers).ToArray(), ct);
        var skills = session.Scope.GetSkills(runtime.SkillsRoot);
        var runner = new GoldfishHarnessRunner(chatClient, tools, skillRegistry: skills);
        var agentInfo = new Goldfish.Harness.AgentInfo
        {
            Id = runtime.AgentId,
            Name = runtime.AgentName,
            Description = runtime.Description,
            AgentType = runtime.AgentType,
            SystemPrompt = runtime.SystemPrompt,
            // The AgentNode supplies a sanitized, runtime-scoped context.  Keep
            // it available to the Harness prompt builder as well as MCP tools.
            ExtraData = contextForTurn
        };
        var reasoningOptions = new ReasoningOptions
        {
            Strategy = promptMetadata.Strategy ?? ReasoningStrategyKind.ReAct
        };
        var partition = runtime.MemoryPartition with { SessionId = session.SessionId };
        var request = new GoldfishHarnessSessionRequest(
            agentInfo,
            session.SessionId,
            prompt,
            partition,
            MaxOutputTokens: runtime.MaxOutputTokens ?? 2048,
            Temperature: runtime.Temperature,
            SkillSessionStore: session.Scope.StateStore,
            ToolExecutionStore: session.Scope.StateStore,
            ReasoningOptions: reasoningOptions);

        var context = new DefaultHarnessContextProvider(new GoldfishHarnessContextAssembler(
            session.Scope.History,
            session.Scope.Memory,
            session.Scope.MemoryOptions));
        var terminal = GoldfishTurnStatus.Failed;
        await foreach (var ev in session.Scope.Runtime.ExecuteAsync(
            new GoldfishHarnessTurnRequest(request, turnId, requestId,
                promptMetadata.RetryOfTurnId, promptMetadata.Source),
            context,
            new GoldfishRunnerExecutionStrategy(runner),
            ct).WithCancellation(ct))
        {
            if (ev.Kind == GoldfishEventKind.Completed) terminal = GoldfishTurnStatus.Completed;
            else if (ev.Kind == GoldfishEventKind.Failed)
            {
                terminal = GoldfishTurnStatus.Failed;
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(ev.Delta)
                        ? "Goldfish Harness runtime finished in a failed state."
                        : ev.Delta);
            }
            foreach (var frame in _projector.Project(session.SessionId, ev))
            {
                var envelope = JsonSerializer.SerializeToElement(frame, AcpJson.Options);
                var update = envelope.GetProperty("params").GetProperty("update")
                    .Deserialize<SessionUpdate>(AcpJson.Options)
                    ?? throw new InvalidDataException("Harness projector returned an invalid session update.");
                await acpContext.UpdateAsync(update, ct);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (terminal != GoldfishTurnStatus.Completed)
            throw new InvalidOperationException("Goldfish Harness runtime finished in a failed state.");
        return "end_turn";
    }

    private async Task CancelSessionAsync(JsonElement? id, JsonElement request)
    {
        var notification = DeserializeParams<CancelNotification>(request);
        var sessionId = notification.SessionId;
        var cancelled = _activeRuns.TryGetValue(sessionId, out var run);
        await CancelAsync(notification, CancellationToken.None);
        await WriteAsync(GoldfishAcpProtocol.Response(id, new { cancelled }));
    }

    public override async ValueTask CancelAsync(CancelNotification notification, CancellationToken ct)
    {
        if (_activeRuns.TryGetValue(notification.SessionId, out var run))
        {
            run.Cancel();
            await run.Completion.Task.WaitAsync(ct);
        }
    }

    private async Task ResetSessionAsync(JsonElement? id, JsonElement request)
    {
        var parameters = RequiredObject(request, "params");
        var sessionId = ReadString(parameters, "sessionId")
            ?? throw new InvalidOperationException("session/reset requires sessionId.");
        if (_activeRuns.TryGetValue(sessionId, out var run))
        {
            run.Cancel();
            await run.Completion.Task;
        }

        var reset = _sessions.TryRemove(sessionId, out var session);
        if (reset && session is not null)
        {
            var partition = session.Runtime.MemoryPartition with { SessionId = sessionId };
            await session.Scope.Runtime.ResetSessionAsync(partition);
            await session.Scope.History.ResetAsync(sessionId);
        }
        await WriteAsync(GoldfishAcpProtocol.Response(id, new { reset, sessionId }));
    }

    private sealed class ActiveRun : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private bool _disposed;
        private int _cancelRequested;
        private Action? _cancelRuntime;

        public CancellationToken Token => _cancellation.Token;
        public bool CancelRequested => Volatile.Read(ref _cancelRequested) != 0;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Cancel()
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    Volatile.Write(ref _cancelRequested, 1);
                    _cancelRuntime?.Invoke();
                    _cancellation.Cancel();
                }
            }
        }

        public void BindRuntimeCancellation(Action cancelRuntime)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _cancelRuntime = cancelRuntime;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _cancellation.Dispose();
            }
        }
    }

    private async Task WriteAsync(object frame)
    {
        var json = JsonSerializer.Serialize(frame, GoldfishAcpProtocol.JsonOptions);
        await _writeLock.WaitAsync();
        try
        {
            await output.WriteLineAsync(json);
            await output.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static T DeserializeParams<T>(JsonElement request)
        => RequiredObject(request, "params").Deserialize<T>(AcpJson.Options)
            ?? throw new InvalidOperationException($"ACP params cannot be deserialized as {typeof(T).Name}.");

    private sealed class JsonLineSessionContext(AcpHost host, string sessionId) : IAcpSessionContext
    {
        public string SessionId { get; } = sessionId;

        public ValueTask UpdateAsync(SessionUpdate update, CancellationToken ct)
            => new(host.WriteAsync(AcpProtocol.SessionUpdate(SessionId, update)));

        public ValueTask<TResponse> RequestAsync<TRequest, TResponse>(string method, TRequest request, CancellationToken ct)
            => ValueTask.FromException<TResponse>(
                new NotSupportedException("Bidirectional ACP requests are handled by the host permission broker."));
    }

    private static HostRuntime ReadRuntime(JsonElement parameters)
    {
        var meta = parameters.TryGetProperty("_meta", out var metaElement) && metaElement.ValueKind == JsonValueKind.Object
            ? metaElement
            : default;
        var agentfree = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("agentfree", out var agentfreeElement)
            ? agentfreeElement
            : default;
        var runtime = agentfree.ValueKind == JsonValueKind.Object && agentfree.TryGetProperty("runtime", out var runtimeElement)
            ? runtimeElement
            : default;
        if (runtime.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("session/new requires _meta.agentfree.runtime.");

        var stateRoot = ReadString(runtime, "stateRoot")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".goldfish", "acp-host");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (runtime.TryGetProperty("headers", out var headersElement) && headersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in headersElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                    headers[property.Name] = property.Value.GetString()!;
            }
        }

        return new HostRuntime(
            ReadString(runtime, "agentType") ?? "Goldfish",
            ReadString(runtime, "baseUrl") ?? "https://api.openai.com/v1",
            ReadString(runtime, "apiKey") ?? string.Empty,
            ReadString(runtime, "model") ?? "gpt-4o-mini",
            ReadString(runtime, "systemPrompt") ?? string.Empty,
            ReadString(runtime, "agentId") ?? "goldfish",
            ReadString(runtime, "agentName") ?? "Goldfish",
            ReadString(runtime, "description"),
            ReadString(runtime, "skillsRoot"),
            Path.GetFullPath(stateRoot),
            ReadInt(runtime, "maxOutputTokens"),
            ReadFloat(runtime, "temperature") ?? 0.2f,
            headers,
            ReadStringMap(runtime, "context"),
            ReadMcpServers(runtime),
            new MemoryPartition
            {
                TenantId = ReadNestedString(runtime, "memory", "tenantId") ?? string.Empty,
                UserId = ReadNestedString(runtime, "memory", "userId") ?? string.Empty,
                AgentId = ReadNestedString(runtime, "memory", "agentId") ?? string.Empty,
                WorkspaceId = ReadNestedString(runtime, "memory", "workspaceId") ?? string.Empty
            });
    }

    private static string? ReadRequestedSessionId(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("agentfree", out var agentfree) || agentfree.ValueKind != JsonValueKind.Object)
            return null;
        return ReadString(agentfree, "requestedSessionId");
    }

    private static string ReadPrompt(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("prompt", out var prompt)) return string.Empty;
        if (prompt.ValueKind == JsonValueKind.String) return prompt.GetString() ?? string.Empty;
        if (prompt.ValueKind != JsonValueKind.Array) return string.Empty;
        var text = new StringBuilder();
        foreach (var block in prompt.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(ReadString(block, "type"), "text", StringComparison.OrdinalIgnoreCase))
                text.Append(ReadString(block, "text"));
        }
        return text.ToString();
    }

    private static HostPromptMetadata ReadPromptMetadata(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("agentfree", out var agentfree) || agentfree.ValueKind != JsonValueKind.Object)
            return new HostPromptMetadata(null, null, null, "local", null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
        ReasoningStrategyKind? strategy = null;
        if (agentfree.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.Object)
            strategy = ParseStrategy(ReadString(reasoning, "strategy"));
        strategy ??= ParseStrategy(ReadString(agentfree, "reasoningStrategy"));
        return new HostPromptMetadata(
            ReadString(agentfree, "turnId"),
            ReadString(agentfree, "requestId"),
            ReadString(agentfree, "retryOfTurnId"),
            ReadString(agentfree, "source") ?? "local",
            strategy,
            ReadStringMap(agentfree, "context"),
            ReadMcpServers(agentfree, "senderMcpServers"));
    }

    private static ReasoningStrategyKind? ParseStrategy(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "react" or "re-act" => ReasoningStrategyKind.ReAct,
        "auto" => ReasoningStrategyKind.Auto,
        "plan" or "planandexecute" or "plan-and-execute" => ReasoningStrategyKind.PlanAndExecute,
        "rewoo" or "re-woo" => ReasoningStrategyKind.ReWOO,
        _ => null
    };

    private static HarnessStateOptions ReadHarnessStateOptions()
    {
        var modeText = Environment.GetEnvironmentVariable("HarnessState__Mode");
        var mode = Enum.TryParse<HarnessStateMode>(modeText, true, out var parsedMode)
            ? parsedMode
            : HarnessStateMode.Dual;
        return new HarnessStateOptions
        {
            Mode = mode,
            RetentionDays = ReadPositiveEnvironmentInt("HarnessState__RetentionDays", 30),
            DeltaBatchMilliseconds = ReadPositiveEnvironmentInt("HarnessState__DeltaBatchMilliseconds", 50),
            DeltaBatchBytes = ReadPositiveEnvironmentInt("HarnessState__DeltaBatchBytes", 4096),
            LeaseSeconds = ReadPositiveEnvironmentInt("HarnessState__LeaseSeconds", 30)
        };
    }

    private static int ReadPositiveEnvironmentInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private static Dictionary<string, string> MergeContext(
        IReadOnlyDictionary<string, string> runtimeContext,
        IReadOnlyDictionary<string, string> promptContext)
    {
        var merged = new Dictionary<string, string>(runtimeContext, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in promptContext)
        {
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                merged[key] = value;
        }
        return merged;
    }

    private static JsonElement RequiredObject(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : throw new InvalidOperationException($"{name} must be an object.");

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var parsed) ? parsed : null;

    private static float? ReadFloat(JsonElement root, string name)
        => root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetSingle(out var parsed) ? parsed : null;

    private static string? ReadNestedString(JsonElement root, string objectName, string name)
        => root.TryGetProperty(objectName, out var nested) ? ReadString(nested, name) : null;

    private static Dictionary<string, string> ReadStringMap(JsonElement root, string name)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object) return result;
        foreach (var property in map.EnumerateObject())
        {
            var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.ToString();
            if (!string.IsNullOrWhiteSpace(value)) result[property.Name] = value;
        }
        return result;
    }

    private static IReadOnlyList<HostMcpServer> ReadMcpServers(JsonElement runtime, string propertyName = "mcpServers")
    {
        if (!runtime.TryGetProperty(propertyName, out var servers) || servers.ValueKind != JsonValueKind.Array)
            return Array.Empty<HostMcpServer>();
        var result = new List<HostMcpServer>();
        foreach (var server in servers.EnumerateArray())
        {
            var url = ReadString(server, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            var tools = server.TryGetProperty("tools", out var toolArray) && toolArray.ValueKind == JsonValueKind.Array
                ? toolArray.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tools.Contains("*")) tools.Clear();
            var overrides = ReadStringMap(server, "descriptionOverrides");
            result.Add(new HostMcpServer(url, ReadString(server, "token"), tools, overrides));
        }
        return result;
    }
}

internal sealed record HostSession(string SessionId, string Cwd, HostRuntime Runtime, HostRuntimeScope Scope);

internal sealed record HostPromptMetadata(
    string? TurnId,
    string? RequestId,
    string? RetryOfTurnId,
    string Source,
    ReasoningStrategyKind? Strategy,
    IReadOnlyDictionary<string, string> Context,
    IReadOnlyList<HostMcpServer> SenderMcpServers);

internal sealed class HostRuntimeScope : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Task<IToolRegistry>> _toolRegistries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ISkillRegistry> _skillRegistries = new(StringComparer.Ordinal);
    private readonly IHarnessRuntimeStore _runtimeStore;

    public HostRuntimeScope(string stateRoot, HarnessStateOptions options)
    {
        Directory.CreateDirectory(stateRoot);
        StateStore = new SqliteHarnessStateStore(Path.Combine(stateRoot, "harness-state.db"), options);
        if (options.Mode == HarnessStateMode.Dual)
        {
            JsonlHarnessImporter.ImportAsync(
                Path.Combine(stateRoot, "turn-events.jsonl"),
                StateStore,
                DateTimeOffset.UtcNow.AddDays(-Math.Max(1, options.RetentionDays)))
                .GetAwaiter().GetResult();
        }
        _runtimeStore = options.Mode switch
        {
            HarnessStateMode.Jsonl => new JsonlHarnessRuntimeStore(stateRoot),
            HarnessStateMode.Dual => new DualHarnessRuntimeStore(StateStore, new JsonlHarnessTurnEventStore(stateRoot)),
            _ => StateStore
        };
        Runtime = new GoldfishHarnessRuntime(_runtimeStore, options: options);
        MemoryOptions = MemoryOptions.Default;
        MemoryOptions.Sqlite.Enabled = true;
        MemoryOptions.Sqlite.DatabasePath = Path.Combine(stateRoot, "harness-state.db");
        Memory = new SqliteMemoryManager(MemoryOptions.Sqlite);
        History = new GoldfishSessionHistoryStore(Path.Combine(stateRoot, "sessions"));
    }

    public SqliteHarnessStateStore StateStore { get; }
    public GoldfishHarnessRuntime Runtime { get; }
    public SqliteMemoryManager Memory { get; }
    public MemoryOptions MemoryOptions { get; }
    public GoldfishSessionHistoryStore History { get; }

    public async Task<IToolRegistry> GetToolsAsync(string workspace, HostRuntime runtime, CancellationToken ct)
    {
        var fingerprintSource = JsonSerializer.Serialize(new
        {
            workspace = Path.GetFullPath(workspace),
            runtime.AgentId,
            runtime.Context,
            runtime.McpServers
        });
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintSource)));
        var task = _toolRegistries.GetOrAdd(key,
            _ => HostToolRegistry.CreateAsync(workspace, runtime.Context, runtime.McpServers, CancellationToken.None));
        try
        {
            return await task.WaitAsync(ct);
        }
        catch
        {
            _toolRegistries.TryRemove(new KeyValuePair<string, Task<IToolRegistry>>(key, task));
            throw;
        }
    }

    public ISkillRegistry? GetSkills(string? skillsRoot)
        => string.IsNullOrWhiteSpace(skillsRoot)
            ? null
            : _skillRegistries.GetOrAdd(Path.GetFullPath(skillsRoot), root => new FileSystemSkillRegistry(root));

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        if (_runtimeStore is IDisposable disposable) disposable.Dispose();
        StateStore.Dispose();
    }
}

internal sealed record HostRuntime(
    string AgentType,
    string BaseUrl,
    string ApiKey,
    string Model,
    string SystemPrompt,
    string AgentId,
    string AgentName,
    string? Description,
    string? SkillsRoot,
    string StateRoot,
    int? MaxOutputTokens,
    float Temperature,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Context,
    IReadOnlyList<HostMcpServer> McpServers,
    MemoryPartition MemoryPartition);

internal sealed record HostMcpServer(
    string Url,
    string? Token,
    IReadOnlySet<string> Tools,
    IReadOnlyDictionary<string, string> DescriptionOverrides);

internal static class HostToolRegistry
{
    public static async Task<IToolRegistry> CreateAsync(
        string workspace,
        IReadOnlyDictionary<string, string> context,
        IReadOnlyList<HostMcpServer> mcpServers,
        CancellationToken ct)
    {
        var registry = new ToolRegistry();
        registry.Register(new DelegateTool("read_file", "read_file", "读取 workspace 内的文本文件。", PathSchema(), async args =>
        {
            var path = ResolvePath(workspace, ReadRequired(args, "path"));
            return new ToolResult { Success = true, Data = await File.ReadAllTextAsync(path), DisplayText = await File.ReadAllTextAsync(path) };
        }));
        registry.Register(new DelegateTool("write_file", "write_file", "写入 workspace 内的文本文件。", WriteSchema(), async args =>
        {
            var path = ResolvePath(workspace, ReadRequired(args, "path"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var content = ReadRequired(args, "content");
            await File.WriteAllTextAsync(path, content);
            return new ToolResult { Success = true, Data = new { path, bytes = Encoding.UTF8.GetByteCount(content) }, DisplayText = $"已写入 {path}" };
        }));
        registry.Register(new DelegateTool("list_directory", "list_directory", "列出 workspace 内目录。", PathSchema(), args =>
        {
            var path = ResolvePath(workspace, ReadOptional(args, "path") ?? ".");
            var entries = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).Order().ToArray();
            return Task.FromResult(new ToolResult { Success = true, Data = entries, DisplayText = string.Join('\n', entries) });
        }));
        registry.Register(new DelegateTool("execute_command", "execute_command", "在 workspace 内执行命令。", CommandSchema(), async args =>
        {
            var command = ReadRequired(args, "command");
            var timeoutSeconds = Math.Clamp(ReadOptionalInt(args, "timeoutSeconds") ?? 120, 1, 900);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/zsh";
            var shellArgs = OperatingSystem.IsWindows() ? $"/d /s /c \"{command}\"" : $"-lc {Quote(command)}";
            using var process = Process.Start(new ProcessStartInfo(shell, shellArgs)
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Failed to start command.");
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException($"Command timed out after {timeoutSeconds} seconds.");
            }
            var output = Limit(await stdout, 64 * 1024);
            var errorText = Limit(await stderr, 32 * 1024);
            return new ToolResult
            {
                Success = process.ExitCode == 0,
                Data = new { exitCode = process.ExitCode, stdout = output, stderr = errorText },
                DisplayText = string.IsNullOrWhiteSpace(output) ? errorText : output,
                Error = process.ExitCode == 0 ? null : $"Command exited with code {process.ExitCode}: {errorText}"
            };
        }));
        registry.Register(new DelegateTool("http_get", "http_get", "读取 HTTP/HTTPS 资源。", UrlSchema(), async args =>
        {
            var value = ReadRequired(args, "url");
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("url must use http or https.");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            using var response = await client.GetAsync(uri);
            var body = Limit(await response.Content.ReadAsStringAsync(), 128 * 1024);
            return new ToolResult
            {
                Success = response.IsSuccessStatusCode,
                Data = new { status = (int)response.StatusCode, contentType = response.Content.Headers.ContentType?.ToString(), body },
                DisplayText = body,
                Error = response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}"
            };
        }));
        registry.Register(new DelegateTool("send_gateway_file", "send_gateway_file", "发送 workspace 内文件；channel 直接上传，passthrough 生成链接。", FileSchema(), args =>
        {
            var path = ResolvePath(workspace, ReadRequired(args, "path"));
            if (!File.Exists(path)) return Task.FromResult(new ToolResult { Success = false, Error = $"File not found: {path}" });
            var mode = string.Equals(ReadOptional(args, "deliveryMode"), "passthrough", StringComparison.OrdinalIgnoreCase) ? "passthrough" : "channel";
            var name = ReadOptional(args, "name") ?? Path.GetFileName(path);
            var expiry = ReadOptionalInt(args, "expiryMinutes") ?? 30;
            var attachment = new { path, name, deliveryMode = mode, expiryMinutes = mode == "passthrough" ? expiry : (int?)null };
            return Task.FromResult(new ToolResult
            {
                Success = true,
                Data = attachment,
                DisplayText = mode == "passthrough" ? $"已准备文件下载链接：{name}" : $"已准备上传文件：{name}",
                Attachments = [attachment]
            });
        }));
        registry.Register(new DelegateTool("get_gateway_context", "get_gateway_context", "读取当前请求的脱敏平台上下文。", "{\"type\":\"object\",\"additionalProperties\":false}", _ =>
            Task.FromResult(new ToolResult { Success = true, Data = context, DisplayText = string.Join('\n', context.Select(item => $"{item.Key}: {item.Value}")) })));
        await HostMcpToolLoader.RegisterAsync(registry, mcpServers, context, ct);
        return registry;
    }

    private static string ResolvePath(string workspace, string value)
    {
        var root = Path.GetFullPath(workspace);
        var path = Path.GetFullPath(Path.IsPathFullyQualified(value) ? value : Path.Combine(root, value));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!path.Equals(root, StringComparison.Ordinal) && !path.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Path is outside the configured workspace.");
        return path;
    }

    private static string ReadRequired(string json, string name)
        => ReadOptional(json, name) ?? throw new InvalidOperationException($"Missing required argument: {name}");

    private static string? ReadOptional(string json, string name)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? ReadOptionalInt(string json, string name)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return document.RootElement.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : null;
    }

    private static string PathSchema() => "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}";
    private static string WriteSchema() => "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}";
    private static string FileSchema() => "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"deliveryMode\":{\"type\":\"string\",\"enum\":[\"channel\",\"passthrough\"]},\"expiryMinutes\":{\"type\":\"integer\"}},\"required\":[\"path\",\"deliveryMode\"]}";
    private static string CommandSchema() => "{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"},\"timeoutSeconds\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":900}},\"required\":[\"command\"]}";
    private static string UrlSchema() => "{\"type\":\"object\",\"properties\":{\"url\":{\"type\":\"string\",\"format\":\"uri\"}},\"required\":[\"url\"]}";
    private static string Quote(string value) => $"'{value.Replace("'", "'\\''")}'";
    private static string Limit(string value, int max) => value.Length <= max ? value : value[..max] + "\n[truncated]";
}

internal sealed class DelegateTool(
    string id,
    string name,
    string description,
    string schema,
    Func<string, Task<ToolResult>> execute) : ITool
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public string ParametersSchema { get; } = schema;
    public Task<ToolResult> ExecuteAsync(string arguments) => execute(arguments);
    public Task<bool> IsAvailableAsync() => Task.FromResult(true);
}
