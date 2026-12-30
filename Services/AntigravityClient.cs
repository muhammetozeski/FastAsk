using System.Buffers.Binary;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FastAsk.Localization;

namespace FastAsk.Services;

/// <summary>
/// Communicates directly with the local Antigravity language server over Connect HTTP+JSON
/// using the same endpoints and streaming framing as GeminiyeMesajYolla.
/// </summary>
internal sealed class AntigravityClient : IDisposable
{
    const bool IsLogEnabled = true;
    const string DefaultTrajectorySource = "CORTEX_TRAJECTORY_SOURCE_CASCADE_CLIENT";
    const int MaxStreamFrameBytes = 67_108_864;

    static readonly string[] EffortOrder = ["Low", "Medium", "High", "XHigh"];
    static readonly HttpClient LoopbackClient = CreateLoopbackClient();
    static readonly HttpClient StreamClient = CreateLoopbackClient(Timeout.InfiniteTimeSpan);
    static readonly Dictionary<string, string> ToolDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["runcommand"] = "run_command",
        ["shellexec"] = "shell_exec",
        ["commandstatus"] = "command_status",
        ["sendcommandinput"] = "send_command_input",
        ["readterminal"] = "read_terminal",
        ["viewfile"] = "view_file",
        ["readfile"] = "read_file",
        ["listdirectory"] = "list_directory",
        ["grepsearch"] = "grep_search",
        ["find"] = "find",
        ["findbyname"] = "find_by_name",
        ["searchweb"] = "search_web",
        ["readurlcontent"] = "read_url_content",
        ["viewcontentchunk"] = "view_content_chunk",
        ["viewcodeitem"] = "view_code_item",
        ["viewfileoutline"] = "view_file_outline",
        ["codesearch"] = "code_search",
        ["writetofile"] = "write_file",
        ["filechange"] = "edit_file",
        ["replacefilecontent"] = "replace_file_content",
        ["multireplacefilecontent"] = "multi_replace_file_content",
        ["deletedirectory"] = "delete_directory",
        ["move"] = "move",
        ["gitcommit"] = "git_commit",
        ["generateimage"] = "image_generator",
        ["invokesubagent"] = "invoke_subagent",
        ["definesubagent"] = "define_subagent",
        ["managesubagents"] = "manage_subagents",
        ["managetask"] = "manage_task",
        ["taskboundary"] = "task_boundary",
        ["notifyuser"] = "notify_user",
        ["askquestion"] = "ask_question",
        ["sendmessage"] = "send_message",
        ["schedule"] = "schedule",
        ["listpluginaccounts"] = "list_plugin_accounts",
        ["toolsearch"] = "tool_search",
        ["listresources"] = "list_resources",
        ["readresource"] = "read_resource",
        ["mcptool"] = "mcp_tool",
        ["agencytoolcall"] = "agency_tool",
        ["generic"] = "tool",
        ["rpcaction"] = "rpc_action"
    };

    const int ConnectionVerifyTtlSeconds = 60;
    readonly SemaphoreSlim _connectionLock = new(1, 1);
    AntigravityConnectionInfo? _connection;
    DateTimeOffset _lastConnectionVerifiedAt = DateTimeOffset.MinValue;
    JsonObject? _cachedTemplateUserConfig;
    ModelCatalogSnapshot? _cachedModels;

    static HttpClient CreateLoopbackClient(TimeSpan? timeout = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            // Loopback language_server uses a local self-signed certificate when HTTPS is enabled.
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        return new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(15) };
    }

    /// <summary>Gets the last cached model catalog without performing network I/O.</summary>
    public ModelCatalogSnapshot? CachedModels => _cachedModels;

    /// <summary>Discovers and verifies the running local Antigravity language server connection.</summary>
    /// <param name="forceRefresh">Whether to ignore a previously cached connection and rediscover.</param>
    /// <param name="cancellationToken">Cancels discovery requests.</param>
    /// <returns>The verified connection info.</returns>
    public async Task<AntigravityConnectionInfo> EnsureConnectedAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh
            && _connection is { } cached
            && (DateTimeOffset.UtcNow - _lastConnectionVerifiedAt).TotalSeconds < ConnectionVerifyTtlSeconds
            && IsProcessAlive(cached.ServerPid))
            return cached;

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _connection is not null)
            {
                if ((DateTimeOffset.UtcNow - _lastConnectionVerifiedAt).TotalSeconds < ConnectionVerifyTtlSeconds
                    && IsProcessAlive(_connection.ServerPid))
                    return _connection;

                if (await ProbeConnectionAsync(_connection, cancellationToken))
                {
                    _lastConnectionVerifiedAt = DateTimeOffset.UtcNow;
                    return _connection;
                }
            }

            var sw = Stopwatch.StartNew();
            Log($"Discovering Antigravity local service; forceRefresh={forceRefresh}", isRun: IsLogEnabled);
            try
            {
                var found = await DiscoverFromDaemonFilesAsync(cancellationToken)
                    ?? throw new InvalidOperationException("No running Antigravity desktop session was found.");
                _connection = found;
                _lastConnectionVerifiedAt = DateTimeOffset.UtcNow;
                return found;
            }
            finally
            {
                sw.Stop();
                Log($"Discovery finished; connected={_connection is not null}; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}", isRun: IsLogEnabled);
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>Marks the cached connection stale so the next call re-probes or rediscovers it.</summary>
    void InvalidateConnection() => _lastConnectionVerifiedAt = DateTimeOffset.MinValue;

    /// <summary>Loads the available models and efforts from Antigravity's GetUserStatus endpoint.</summary>
    /// <param name="forceRefresh">Whether to bypass the in-memory model catalog cache.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The parsed model catalog snapshot.</returns>
    public async Task<ModelCatalogSnapshot> GetModelsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && _cachedModels is not null)
            return _cachedModels;

        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        var json = await Resilience.ExecuteResilientlyAsync(
            token => PostJsonAsync(conn, LanguageServerServicePath, "GetUserStatus", new JsonObject(), token),
            ex => ex is HttpRequestException or TaskCanceledException,
            cancellationToken,
            retryCount: 2,
            attemptTimeout: TimeSpan.FromSeconds(5),
            totalTimeout: TimeSpan.FromSeconds(15),
            operationName: "GetUserStatus");

        var snapshot = ParseModelCatalog(json)
            ?? throw new InvalidOperationException("Antigravity did not return a model catalog.");
        _cachedModels = snapshot;
        Log($"Loaded model catalog; groups={snapshot.Groups.Length}; entries={snapshot.Entries.Length}", isRun: IsLogEnabled);
        return snapshot;
    }

    /// <summary>Resolves a model entry matching the requested display name and effort level.</summary>
    /// <param name="catalog">The loaded model catalog.</param>
    /// <param name="modelName">Model name or label.</param>
    /// <param name="effort">Optional effort level such as Low, Medium, High, or XHigh.</param>
    /// <returns>The resolved catalog entry.</returns>
    public static ModelCatalogEntry ResolveModelEntry(
        ModelCatalogSnapshot catalog,
        string? modelName,
        string? effort)
    {
        string targetName = string.IsNullOrWhiteSpace(modelName) ? DefaultModelName : modelName.Trim();
        var exact = catalog.Entries.FirstOrDefault(entry =>
            string.Equals(entry.Label, targetName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.ModelId, targetName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Alias, targetName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null && string.IsNullOrWhiteSpace(effort))
            return exact;

        string resolvedName = exact?.Name ?? targetName;
        var variants = catalog.Entries
            .Where(entry => string.Equals(entry.Name, resolvedName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (variants.Length == 0)
        {
            string key = NormalizeKey(targetName);
            variants = catalog.Entries
                .Where(entry => NormalizeKey(entry.Name).Contains(key, StringComparison.Ordinal))
                .ToArray();
        }

        if (variants.Length == 0)
        {
            return catalog.Entries.FirstOrDefault(e => e.Name.Equals(DefaultModelName, StringComparison.OrdinalIgnoreCase) && e.Effort == DefaultEffortName)
                ?? catalog.DefaultEntry
                ?? catalog.Entries[0];
        }

        if (!string.IsNullOrWhiteSpace(effort))
        {
            var match = variants.FirstOrDefault(v => string.Equals(v.Effort, effort, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return variants.FirstOrDefault(v => string.Equals(v.Effort, "Low", StringComparison.OrdinalIgnoreCase))
            ?? variants.FirstOrDefault(v => string.Equals(v.Effort, "Medium", StringComparison.OrdinalIgnoreCase))
            ?? variants[0];
    }

    /// <summary>Creates a new empty Antigravity conversation with the selected model.</summary>
    /// <param name="model">Model entry to attach to the new conversation.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The created conversation ID.</returns>
    public async Task<string> StartConversationAsync(ModelCatalogEntry model, CancellationToken cancellationToken = default)
    {
        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        var body = new JsonObject { ["source"] = DefaultTrajectorySource };
        if (!string.IsNullOrWhiteSpace(model.ModelId))
            body["requestedModel"] = model.ModelId;

        var sw = Stopwatch.StartNew();
        try
        {
            var response = await PostJsonAsync(conn, LanguageServerServicePath, "StartCascade", body, cancellationToken);
            string id = response?["cascadeId"]?.GetValue<string>()
                ?? throw new InvalidOperationException("StartCascade did not return a cascadeId.");
            Log($"Started conversation; id={id}; model={model.Label}", isRun: IsLogEnabled);
            return id;
        }
        finally
        {
            sw.Stop();
            Log($"StartCascade finished; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}", isRun: IsLogEnabled);
        }
    }

    /// <summary>Sends a user message and streams live assistant and tool-usage updates until the turn finishes.</summary>
    /// <param name="conversationId">Target conversation ID.</param>
    /// <param name="message">User message text.</param>
    /// <param name="model">Selected model/effort entry for this turn.</param>
    /// <param name="extraAgentsInstructions">Optional custom system prompt instructions for FastAsk conversations only.</param>
    /// <param name="onUpdate">Callback invoked whenever the turn state changes.</param>
    /// <param name="cancellationToken">Cancels waiting on the stream.</param>
    /// <returns>The final snapshot of the completed or failed turn.</returns>
    public async Task<ChatTurnSnapshot> SendMessageAndStreamAsync(
        string conversationId,
        string message,
        ModelCatalogEntry model,
        string? extraAgentsInstructions,
        Action<ChatTurnSnapshot> onUpdate,
        CancellationToken cancellationToken = default)
    {
        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        var sw = Stopwatch.StartNew();
        var steps = new SortedDictionary<int, JsonObject>();
        int turnStart = 0;
        int totalSteps = 0;
        bool inputSeen = false;
        string runStatus = "CASCADE_RUN_STATUS_IDLE";
        string? expectedTrajectoryId = null;
        JsonObject? executor = null;
        JsonObject? lastApiError = null;

        try
        {
            var snapshot = await PostJsonAsync(
                conn,
                LanguageServerServicePath,
                "GetCascadeTrajectory",
                new JsonObject { ["cascadeId"] = conversationId },
                cancellationToken);
            expectedTrajectoryId = snapshot?["trajectory"]?["trajectoryId"]?.GetValue<string>();
            turnStart = snapshot?["numTotalSteps"]?.GetValue<int>() ?? 0;
            totalSteps = turnStart;
            runStatus = snapshot?["status"]?.GetValue<string>() ?? "CASCADE_RUN_STATUS_IDLE";

            if (runStatus != "CASCADE_RUN_STATUS_IDLE")
                throw new InvalidOperationException("The conversation is currently busy.");

            var cascadeConfig = await BuildCascadeConfigAsync(conn, model, extraAgentsInstructions, cancellationToken);
            var sendBody = new JsonObject
            {
                ["cascadeId"] = conversationId,
                ["items"] = new JsonArray { new JsonObject { ["text"] = message } },
                ["cascadeConfig"] = cascadeConfig
            };

            Log($"Sending message; id={conversationId}; model={model.Label}; msgLen={message.Length}; customInstrLen={extraAgentsInstructions?.Length ?? 0}; turnStart={turnStart}", isRun: IsLogEnabled);

            using var streamResponse = await OpenStateStreamAsync(conn, conversationId, turnStart, cancellationToken);
            await using var stream = await streamResponse.Content.ReadAsStreamAsync(cancellationToken);

            // Read initial frame before posting the message so even immediate failures are observed.
            var initialUpdate = await ReadStreamFrameAsync(stream, cancellationToken);
            ApplyUpdate(initialUpdate);

            await PostJsonAsync(conn, LanguageServerServicePath, "SendUserCascadeMessage", sendBody, cancellationToken);

            onUpdate(BuildSnapshot(conversationId, runStatus, steps, turnStart, totalSteps, executor, lastApiError, false));

            while (true)
            {
                if (runStatus == "CASCADE_RUN_STATUS_IDLE" && inputSeen)
                    break;

                var update = await ReadStreamFrameAsync(stream, cancellationToken);
                ApplyUpdate(update);

                var current = BuildSnapshot(conversationId, runStatus, steps, turnStart, totalSteps, executor, lastApiError, false);
                onUpdate(current);
            }

            // Fetch full step payloads if tools were called so full inputs/outputs are visible.
            if (ExtractToolUsages(steps, turnStart).Length > 0)
                await FetchFullStepsAsync(conn, conversationId, turnStart, totalSteps, steps, cancellationToken);

            var finalSnapshot = BuildSnapshot(conversationId, runStatus, steps, turnStart, totalSteps, executor, lastApiError, true);
            onUpdate(finalSnapshot);
            return finalSnapshot;
        }
        finally
        {
            sw.Stop();
            Log($"SendMessageAndStream finished; id={conversationId}; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}; runStatus={runStatus}", isRun: IsLogEnabled);
        }

        void ApplyUpdate(JsonObject? update)
        {
            if (update is null)
                return;

            string? trajectoryId = update["trajectoryId"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(expectedTrajectoryId) && !string.IsNullOrEmpty(trajectoryId) && trajectoryId != expectedTrajectoryId)
                throw new InvalidOperationException("The conversation trajectory changed unexpectedly.");

            if (update["status"]?.GetValue<string>() is { Length: > 0 } status)
                runStatus = status;

            if (update["executorMetadata"] is JsonObject execObj)
                executor = execObj;

            if (update["mainTrajectoryUpdate"]?["lastStepError"] is JsonObject errObj)
                lastApiError = errObj;

            if (update["mainTrajectoryUpdate"]?["stepsUpdate"] is not JsonObject delta)
                return;

            var indices = delta["indices"] as JsonArray;
            var stepValues = delta["steps"] as JsonArray;
            if (indices is not null && stepValues is not null && indices.Count == stepValues.Count)
            {
                for (int i = 0; i < indices.Count; i++)
                {
                    int index = indices[i]!.GetValue<int>();
                    if (stepValues[i] is not JsonObject stepObj)
                        continue;

                    steps[index] = stepObj;
                    if (stepObj["userInput"] is not null && index >= turnStart)
                    {
                        inputSeen = true;
                        turnStart = index;
                    }
                }
            }

            if (delta["totalLength"] is not null)
            {
                totalSteps = delta["totalLength"]!.GetValue<int>();
                foreach (int key in steps.Keys.Where(k => k >= totalSteps).ToArray())
                    steps.Remove(key);
            }
        }
    }

    /// <summary>Requests cancellation of an active turn on the local Antigravity server.</summary>
    /// <param name="conversationId">Conversation to cancel.</param>
    /// <param name="cancellationToken">Cancels the HTTP call itself.</param>
    public async Task CancelTurnAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        await PostJsonAsync(
            conn,
            LanguageServerServicePath,
            "CancelCascadeInvocation",
            new JsonObject { ["cascadeId"] = conversationId },
            cancellationToken);
        Log($"Canceled active turn; id={conversationId}", isRun: IsLogEnabled);
    }

    /// <summary>Reads the current weekly remaining quota percentage for the specified model family.</summary>
    /// <param name="family">Model family name, typically Gemini or Claude.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The weekly quota reading, or null if the family bucket is unavailable.</returns>
    public async Task<WeeklyQuotaReading?> GetWeeklyQuotaRemainingPctAsync(
        string family,
        CancellationToken cancellationToken = default)
    {
        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        var json = await PostJsonAsync(
            conn,
            LanguageServerServicePath,
            "RetrieveUserQuotaSummary",
            new JsonObject { ["forceRefresh"] = true },
            cancellationToken);

        var groups = json?["response"]?["groups"] as JsonArray ?? json?["groups"] as JsonArray;
        if (groups is null)
            return null;

        foreach (var node in groups)
        {
            if (node is not JsonObject group)
                continue;
            string displayName = group["displayName"]?.GetValue<string>() ?? string.Empty;
            if (!displayName.Contains(family, StringComparison.OrdinalIgnoreCase))
                continue;

            if (group["buckets"] is not JsonArray buckets)
                continue;

            foreach (var bNode in buckets)
            {
                if (bNode is not JsonObject bucket)
                    continue;
                if (!string.Equals(bucket["window"]?.GetValue<string>(), "weekly", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (bucket["remainingFraction"] is JsonNode fracNode && fracNode.GetValue<double>() is double frac && double.IsFinite(frac))
                    return new WeeklyQuotaReading(family, frac * 100.0, DateTimeOffset.Now);
            }
        }

        return null;
    }

    /// <summary>Archives a conversation so it is hidden from the main Antigravity list while keeping its transcript.</summary>
    /// <param name="conversationId">Conversation to archive.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task ArchiveConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        var conn = await EnsureConnectedAsync(cancellationToken: cancellationToken);
        var sw = Stopwatch.StartNew();
        try
        {
            await PostJsonAsync(
                conn,
                LanguageServerServicePath,
                "UpdateConversationAnnotations",
                new JsonObject
                {
                    ["cascadeId"] = conversationId,
                    ["annotations"] = new JsonObject { ["archived"] = true },
                    ["mergeAnnotations"] = true
                },
                cancellationToken);
            Log($"Archived conversation via LanguageServerService; id={conversationId}", isRun: IsLogEnabled);
        }
        catch (Exception primaryEx) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"Primary archive failed; trying ConversationService fallback; id={conversationId}; err={primaryEx.Message}", isRun: IsLogEnabled);
            try
            {
                await PostJsonAsync(
                    conn,
                    ConversationServicePath,
                    "UpdateConversation",
                    new JsonObject
                    {
                        ["conversationId"] = conversationId,
                        ["annotations"] = new JsonObject { ["archived"] = true }
                    },
                    cancellationToken,
                    csrfHeaderName: "x-antigravity-csrf-token");
                Log($"Archived conversation via ConversationService fallback; id={conversationId}", isRun: IsLogEnabled);
            }
            catch (Exception fallbackEx)
            {
                throw new AggregateException("Failed to archive conversation via both endpoints.", primaryEx, fallbackEx);
            }
        }
        finally
        {
            sw.Stop();
            Log($"ArchiveConversation finished; id={conversationId}; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}", isRun: IsLogEnabled);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _connectionLock.Dispose();

    async Task<JsonObject> BuildCascadeConfigAsync(
        AntigravityConnectionInfo conn,
        ModelCatalogEntry model,
        string? extraAgentsInstructions,
        CancellationToken cancellationToken)
    {
        string trimmedInstructions = extraAgentsInstructions?.Trim() ?? string.Empty;
        JsonObject config;

        if (trimmedInstructions.Length > 0)
        {
            var template = await GetTemplateUserConfigAsync(conn, cancellationToken);
            config = template.DeepClone().AsObject();
        }
        else
        {
            config = new JsonObject();
        }

        if (config["plannerConfig"] is not JsonObject plannerConfig)
        {
            plannerConfig = new JsonObject();
            config["plannerConfig"] = plannerConfig;
        }

        plannerConfig.Remove("planModel");
        plannerConfig.Remove("requestedModel");
        if (!string.IsNullOrWhiteSpace(model.ModelId))
            plannerConfig["planModel"] = model.ModelId;
        else if (!string.IsNullOrWhiteSpace(model.Alias))
            plannerConfig["requestedModel"] = new JsonObject { ["alias"] = model.Alias };

        if (trimmedInstructions.Length > 0)
        {
            if (plannerConfig["declarativeMixinConfig"] is not JsonObject mixinConfig)
            {
                mixinConfig = new JsonObject();
                plannerConfig["declarativeMixinConfig"] = mixinConfig;
            }

            mixinConfig["forceDisableFundamentalComponents"] = true;
            if (mixinConfig["promptSections"] is not JsonArray promptSections)
            {
                promptSections = CreateDefaultBuiltinPromptSections();
                mixinConfig["promptSections"] = promptSections;
            }

            for (int i = promptSections.Count - 1; i >= 0; i--)
            {
                if (promptSections[i]?["custom"]?["title"]?.GetValue<string>() == CustomPromptSectionTitle)
                    promptSections.RemoveAt(i);
            }

            promptSections.Add(new JsonObject
            {
                ["custom"] = new JsonObject
                {
                    ["title"] = CustomPromptSectionTitle,
                    ["content"] = trimmedInstructions
                }
            });
        }

        return config;
    }

    async Task<JsonObject> GetTemplateUserConfigAsync(AntigravityConnectionInfo conn, CancellationToken cancellationToken)
    {
        if (_cachedTemplateUserConfig is not null)
            return _cachedTemplateUserConfig;

        try
        {
            var list = await PostJsonAsync(
                conn,
                LanguageServerServicePath,
                "GetAllCascadeTrajectories",
                new JsonObject { ["excludeSubtrajectories"] = true },
                cancellationToken);

            var summaries = list?["trajectorySummaries"] as JsonObject;
            var candidateIds = summaries?
                .Select(kv => (Id: kv.Key, Modified: kv.Value?["lastModifiedTime"]?.GetValue<string>() ?? string.Empty))
                .OrderByDescending(x => x.Modified, StringComparer.Ordinal)
                .Select(x => x.Id)
                .Take(5)
                .ToArray() ?? [];

            foreach (string id in candidateIds)
            {
                var page = await PostJsonAsync(
                    conn,
                    LanguageServerServicePath,
                    "GetCascadeTrajectorySteps",
                    new JsonObject { ["cascadeId"] = id, ["stepOffset"] = 0 },
                    cancellationToken);

                if (page?["steps"] is not JsonArray stepArray)
                    continue;

                var userConfig = stepArray
                    .OfType<JsonObject>()
                    .Select(s => s["userInput"]?["userConfig"] as JsonObject)
                    .FirstOrDefault(cfg => cfg?["plannerConfig"]?["declarativeMixinConfig"]?["promptSections"] is JsonArray);

                if (userConfig is not null)
                {
                    _cachedTemplateUserConfig = userConfig.DeepClone().AsObject();
                    Log($"Cached template userConfig from conversation; id={id}", isRun: IsLogEnabled);
                    return _cachedTemplateUserConfig;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"Could not load live userConfig template; using default builtins; err={ex.Message}", isRun: IsLogEnabled);
        }

        return new JsonObject
        {
            ["plannerConfig"] = new JsonObject
            {
                ["declarativeMixinConfig"] = new JsonObject
                {
                    ["promptSections"] = CreateDefaultBuiltinPromptSections(),
                    ["forceDisableFundamentalComponents"] = true
                }
            }
        };
    }

    static JsonArray CreateDefaultBuiltinPromptSections() => new(
        new JsonObject { ["builtinName"] = "identity" },
        new JsonObject { ["builtinName"] = "terminal_sandbox" },
        new JsonObject { ["builtinName"] = "artifacts" },
        new JsonObject { ["builtinName"] = "conversation_transcript" },
        new JsonObject { ["builtinName"] = "guidelines" },
        new JsonObject { ["builtinName"] = "work_efficiently" },
        new JsonObject { ["builtinName"] = "communication_style" },
        new JsonObject { ["builtinName"] = "slash_commands" },
        new JsonObject { ["builtinName"] = "messaging" },
        new JsonObject { ["builtinName"] = "mcp_servers" },
        new JsonObject { ["builtinName"] = "subagents" },
        new JsonObject { ["builtinName"] = "skills" },
        new JsonObject { ["builtinName"] = "featured_plugins" },
        new JsonObject { ["builtinName"] = "flows" },
        new JsonObject { ["builtinName"] = "user_rules" },
        new JsonObject { ["builtinName"] = "user_information" },
        new JsonObject { ["builtinName"] = "subagent_reminder" }
    );

    async Task FetchFullStepsAsync(
        AntigravityConnectionInfo conn,
        string conversationId,
        int startIndex,
        int totalSteps,
        SortedDictionary<int, JsonObject> steps,
        CancellationToken cancellationToken)
    {
        try
        {
            int offset = startIndex;
            while (offset < totalSteps)
            {
                var page = await PostJsonAsync(
                    conn,
                    LanguageServerServicePath,
                    "GetCascadeTrajectorySteps",
                    new JsonObject
                    {
                        ["cascadeId"] = conversationId,
                        ["stepOffset"] = offset,
                        ["trajectoryVerbosity"] = "CLIENT_TRAJECTORY_VERBOSITY_FULL"
                    },
                    cancellationToken);

                if (page?["steps"] is not JsonArray pageSteps || pageSteps.Count == 0)
                    break;

                foreach (var node in pageSteps)
                {
                    if (offset >= totalSteps)
                        break;
                    if (node is JsonObject stepObj)
                        steps[offset] = stepObj;
                    offset++;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"Failed to fetch full tool step details; id={conversationId}; err={ex.Message}", isRun: IsLogEnabled);
        }
    }

    async Task<AntigravityConnectionInfo?> DiscoverFromDaemonFilesAsync(CancellationToken cancellationToken)
    {
        string geminiDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        if (!Directory.Exists(geminiDir))
            return null;

        var daemonCandidates = Directory.EnumerateDirectories(geminiDir)
            .Select(dir => Path.Combine(dir, "daemon"))
            .Where(Directory.Exists)
            .SelectMany(daemonDir => Directory.EnumerateFiles(daemonDir, "hub_*.json"))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(25)
            .ToArray();

        foreach (string file in daemonCandidates)
        {
            try
            {
                var parsed = JsonNode.Parse(await File.ReadAllTextAsync(file, cancellationToken))?.AsObject();
                if (parsed is null)
                    continue;

                int pid = parsed["pid"]?.GetValue<int>() ?? 0;
                if (pid <= 0 || !IsProcessAlive(pid))
                    continue;

                string? subclientType = parsed["subclientType"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(subclientType) && !string.Equals(subclientType, "hub", StringComparison.OrdinalIgnoreCase))
                    continue;

                int httpPort = parsed["httpPort"]?.GetValue<int>() ?? 0;
                int httpsPort = parsed["httpsPort"]?.GetValue<int>() ?? 0;
                string csrf = parsed["csrfToken"]?.GetValue<string>() ?? string.Empty;
                if (string.IsNullOrEmpty(csrf))
                    continue;

                string appDataDir = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file))!) ?? "antigravity";

                var endpoints = new List<(string Scheme, int Port)>();
                if (httpsPort > 0) endpoints.Add(("https", httpsPort));
                if (httpPort > 0) endpoints.Add(("http", httpPort));

                foreach (var (scheme, port) in endpoints)
                {
                    string origin = $"{scheme}://127.0.0.1:{port}";
                    var candidate = new AntigravityConnectionInfo(
                        origin + LanguageServerServicePath,
                        origin,
                        csrf,
                        httpPort,
                        httpsPort,
                        pid,
                        appDataDir);

                    if (await ProbeConnectionAsync(candidate, cancellationToken))
                    {
                        Log($"Connected via daemon file; file={Path.GetFileName(file)}; origin={origin}; pid={pid}; tokenLen={csrf.Length}", isRun: IsLogEnabled);
                        return candidate;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log($"Skipped daemon candidate; file={Path.GetFileName(file)}; err={ex.Message}", isRun: IsLogEnabled);
            }
        }

        // Fallback: inspect active loopback listeners if daemon file didn't cover the active process.
        return await DiscoverFromActiveProcessAsync(cancellationToken);
    }

    async Task<AntigravityConnectionInfo?> DiscoverFromActiveProcessAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "pwsh.exe",
                    Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"name='language_server.exe'\\\" | Select-Object ProcessId, CommandLine | ConvertTo-Json -Compress\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(output))
                return null;

            JsonNode? node = JsonNode.Parse(output);
            JsonObject[] entries = node switch
            {
                JsonArray arr => arr.OfType<JsonObject>().ToArray(),
                JsonObject obj => [obj],
                _ => []
            };

            foreach (JsonObject obj in entries)
            {
                string cmd = obj["CommandLine"]?.GetValue<string>() ?? string.Empty;
                if (!cmd.Contains("--standalone", StringComparison.OrdinalIgnoreCase)
                    || !cmd.Contains("subclient_type hub", StringComparison.OrdinalIgnoreCase))
                    continue;

                int pid = obj["ProcessId"]?.GetValue<int>() ?? 0;
                var tokenMatch = Regex.Match(cmd, @"--csrf_token(?:=|\s+)(\S+)");
                if (pid <= 0 || !tokenMatch.Success)
                    continue;

                string csrf = tokenMatch.Groups[1].Value.Trim('"');
                var dirMatch = Regex.Match(cmd, @"--app_data_dir(?:=|\s+)(\S+)");
                string appDataDir = dirMatch.Success ? dirMatch.Groups[1].Value.Trim('"') : "antigravity";

                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Where(ep => ep.Address.ToString() == "127.0.0.1")
                    .Select(ep => ep.Port)
                    .Distinct()
                    .ToArray();

                foreach (int port in listeners)
                {
                    foreach (string scheme in new[] { "http", "https" })
                    {
                        string origin = $"{scheme}://127.0.0.1:{port}";
                        var candidate = new AntigravityConnectionInfo(
                            origin + LanguageServerServicePath,
                            origin,
                            csrf,
                            scheme == "http" ? port : 0,
                            scheme == "https" ? port : 0,
                            pid,
                            appDataDir);

                        if (await ProbeConnectionAsync(candidate, cancellationToken))
                        {
                            Log($"Connected via process fallback; origin={origin}; pid={pid}; tokenLen={csrf.Length}", isRun: IsLogEnabled);
                            return candidate;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"Process fallback discovery failed; err={ex.Message}", isRun: IsLogEnabled);
        }

        return null;
    }

    async Task<bool> ProbeConnectionAsync(AntigravityConnectionInfo info, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            var json = await PostJsonAsync(info, LanguageServerServicePath, "GetUserStatus", new JsonObject(), timeoutCts.Token);
            if (json?["userStatus"] is not null)
            {
                var catalog = ParseModelCatalog(json);
                if (catalog is not null)
                    _cachedModels = catalog;
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Contains("language_server", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static async Task<JsonObject?> PostJsonAsync(
        AntigravityConnectionInfo conn,
        string servicePath,
        string method,
        JsonObject body,
        CancellationToken cancellationToken,
        string csrfHeaderName = "x-codeium-csrf-token")
    {
        string url = $"{conn.OriginUrl}{servicePath}/{method}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add(csrfHeaderName, conn.CsrfToken);
        request.Headers.Add("Connect-Protocol-Version", "1");
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await LoopbackClient.SendAsync(request, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Antigravity {method} returned HTTP {(int)response.StatusCode}: {TruncateForLog(text, 400)}", null, response.StatusCode);

        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text)?.AsObject();
    }

    static async Task<HttpResponseMessage> OpenStateStreamAsync(
        AntigravityConnectionInfo conn,
        string conversationId,
        int startIndex,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["conversationId"] = conversationId,
            ["subscriberId"] = Guid.NewGuid().ToString(),
            ["trajectoryVerbosity"] = "CLIENT_TRAJECTORY_VERBOSITY_PROD_UI",
            ["initialStepsPageBounds"] = new JsonObject { ["startIndex"] = startIndex },
            ["initialGeneratorMetadatasPageBounds"] = new JsonObject { ["startIndex"] = 0, ["endIndexExclusive"] = 0 },
            ["initialExecutorMetadatasPageBounds"] = new JsonObject { ["startIndex"] = 0, ["endIndexExclusive"] = 0 }
        };

        byte[] payload = Encoding.UTF8.GetBytes(body.ToJsonString());
        byte[] frame = new byte[5 + payload.Length];
        frame[0] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        payload.CopyTo(frame, 5);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{conn.BaseUrl}/StreamAgentStateUpdates");
        request.Headers.Add("x-codeium-csrf-token", conn.CsrfToken);
        request.Headers.Add("Connect-Protocol-Version", "1");
        request.Content = new ByteArrayContent(frame);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/connect+json");

        var response = await StreamClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return response;
    }

    static async Task<JsonObject?> ReadStreamFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = await ReadExactlyAsync(stream, 5, cancellationToken);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
        if (length > MaxStreamFrameBytes)
            throw new InvalidDataException($"Stream frame exceeds supported limit ({length} bytes).");

        byte[] payload = await ReadExactlyAsync(stream, (int)length, cancellationToken);
        if ((header[0] & 1) != 0)
            throw new NotSupportedException("Unexpected compressed Connect stream frame.");

        var envelope = JsonNode.Parse(Encoding.UTF8.GetString(payload))?.AsObject();
        if ((header[0] & 2) != 0)
        {
            var err = envelope?["error"];
            if (err is not null)
                throw new InvalidOperationException($"{err["code"]}: {err["message"]}");
            throw new EndOfStreamException("The update stream ended before completion.");
        }

        return envelope?["update"] as JsonObject;
    }

    static async Task<byte[]> ReadExactlyAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), cancellationToken);
            if (read == 0)
                throw new EndOfStreamException("The update stream closed unexpectedly.");
            offset += read;
        }
        return buffer;
    }

    static ModelCatalogSnapshot? ParseModelCatalog(JsonObject? statusJson)
    {
        var modelData = statusJson?["userStatus"]?["cascadeModelConfigData"] as JsonObject;
        if (modelData?["clientModelConfigs"] is not JsonArray configs)
            return null;

        var entries = new List<ModelCatalogEntry>();
        foreach (var node in configs)
        {
            if (node is not JsonObject obj) continue;
            string? label = obj["label"]?.GetValue<string>()?.Trim();
            var modelOrAlias = obj["modelOrAlias"] as JsonObject;
            if (string.IsNullOrWhiteSpace(label) || modelOrAlias is null) continue;

            string name = label;
            string? effort = null;
            var match = Regex.Match(name, @"\s+\(?(Low|Medium|High|XHigh)\)?$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                effort = match.Groups[1].Value;
                name = name[..match.Index].Trim();
            }

            if (Regex.IsMatch(name, @"\bGPT[- ]?OSS\b", RegexOptions.IgnoreCase))
                effort = null;

            entries.Add(new ModelCatalogEntry(
                name,
                label,
                effort,
                modelOrAlias["model"]?.GetValue<string>(),
                modelOrAlias["alias"]?.GetValue<string>()));
        }

        if (entries.Count == 0)
            return null;

        var groups = entries
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ModelGroup(
                g.First().Name,
                EffortOrder.Where(level => g.Any(e => string.Equals(e.Effort, level, StringComparison.OrdinalIgnoreCase))).ToArray()))
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var defaultChoice = modelData["defaultOverrideModelConfig"]?["modelOrAlias"] as JsonObject;
        ModelCatalogEntry? defaultEntry = null;
        if (defaultChoice is not null)
        {
            string? defModel = defaultChoice["model"]?.GetValue<string>();
            string? defAlias = defaultChoice["alias"]?.GetValue<string>();
            defaultEntry = entries.FirstOrDefault(e =>
                (!string.IsNullOrEmpty(defModel) && e.ModelId == defModel)
                || (!string.IsNullOrEmpty(defAlias) && e.Alias == defAlias));
        }

        return new ModelCatalogSnapshot([.. entries], groups, defaultEntry);
    }

    static ChatTurnSnapshot BuildSnapshot(
        string conversationId,
        string runStatus,
        SortedDictionary<int, JsonObject> steps,
        int turnStart,
        int totalSteps,
        JsonObject? executor,
        JsonObject? lastApiError,
        bool finalCheck)
    {
        JsonObject? replyStep = null;
        int replyIndex = -1;
        JsonObject? badStep = null;
        int badIndex = -1;
        JsonObject? turnInput = null;
        string assistantText = string.Empty;

        foreach (var (index, step) in steps)
        {
            if (index < turnStart)
                continue;

            if (step["userInput"] is not null)
                turnInput = step;

            string? modified = step["plannerResponse"]?["modifiedResponse"]?.GetValue<string>();
            string? raw = step["plannerResponse"]?["response"]?.GetValue<string>();
            string? text = !string.IsNullOrEmpty(modified) ? modified : raw;
            if (!string.IsNullOrEmpty(text))
            {
                replyStep = step;
                replyIndex = index;
                assistantText = text;
            }

            string? stepStatus = step["status"]?.GetValue<string>();
            if (step["errorMessage"] is not null || (stepStatus is not null && Regex.IsMatch(stepStatus, "_(ERROR|CANCELED|INTERRUPTED|HALTED|INVALID)$")))
            {
                badStep = step;
                badIndex = index;
            }
        }

        if (executor is not null)
        {
            int lastStepIdx = executor["lastStepIdx"]?.GetValue<int>() ?? -1;
            string? inputExec = turnInput?["metadata"]?["executionId"]?.GetValue<string>();
            string? execId = executor["executionId"]?.GetValue<string>();
            if (lastStepIdx < turnStart || (!string.IsNullOrEmpty(inputExec) && !string.IsNullOrEmpty(execId) && inputExec != execId))
                executor = null;
        }

        string? termination = executor?["terminationReason"]?.GetValue<string>();
        string? stopReason = replyStep?["plannerResponse"]?["stopReason"]?.GetValue<string>();
        bool idle = runStatus == "CASCADE_RUN_STATUS_IDLE";
        bool terminalFailure = badStep is not null && (replyStep is null || badIndex >= replyIndex);
        bool isComplete = finalCheck && idle;
        bool succeeded = false;
        bool isCanceled = false;
        string? errorMessage = null;

        if (isComplete)
        {
            bool badTermination = termination is not null && Regex.IsMatch(termination, "_(ERROR|USER_CANCELED|MAX_INVOCATIONS|MAX_FORCED_INVOCATIONS|MAX_TOKEN_BUDGET_EXCEEDED|HALTED_STEP)$");
            if (badTermination || terminalFailure)
            {
                string? badStatus = badStep?["status"]?.GetValue<string>();
                isCanceled = (termination?.EndsWith("_USER_CANCELED", StringComparison.Ordinal) ?? false)
                    || (badStatus?.EndsWith("_CANCELED", StringComparison.Ordinal) ?? false);
                errorMessage = ExtractErrorMessage(badStep?["errorMessage"]?["error"] ?? badStep?["metadata"]?["error"] ?? lastApiError)
                    ?? executor?["executionError"]?.GetValue<string>()
                    ?? termination
                    ?? badStatus;
            }
            else if (replyStep is not null && replyStep["status"]?.GetValue<string>() == "CORTEX_STEP_STATUS_DONE")
            {
                if (stopReason is not null && Regex.IsMatch(stopReason, "_(ERROR|MAX_TOKENS|CONTENT_FILTER|CLIENT_CANCELED|INCOMPLETE|PARTIAL|CLIENT_STREAM_ERROR|CLIENT_TOOL_PARSE_ERROR|IMPROPER_FORMAT|CLIENT_LOOPING|CLIENT_INVALID_MESSAGE_ORDER)$"))
                    errorMessage = stopReason;
                else
                    succeeded = true;
            }
            else if (lastApiError is not null)
            {
                errorMessage = ExtractErrorMessage(lastApiError);
            }
        }

        long inputTokens = 0;
        long outputTokens = 0;
        long cacheReadTokens = 0;
        DateTimeOffset? completedAt = null;
        if (replyStep?["metadata"] is JsonObject replyMeta)
        {
            if (replyMeta["modelUsage"] is JsonObject usage)
            {
                inputTokens = ParseTokenCount(usage["inputTokens"]);
                outputTokens = ParseTokenCount(usage["outputTokens"]);
                cacheReadTokens = ParseTokenCount(usage["cacheReadTokens"]);
            }

            string? tsText = replyMeta["completedAt"]?.GetValue<string>()
                ?? replyMeta["finishedGeneratingAt"]?.GetValue<string>()
                ?? replyMeta["createdAt"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(tsText) && DateTimeOffset.TryParse(tsText, out var parsedTs))
                completedAt = parsedTs.ToLocalTime();
        }

        return new ChatTurnSnapshot(
            conversationId,
            runStatus,
            assistantText,
            ExtractToolUsages(steps, turnStart),
            isComplete,
            succeeded,
            isCanceled,
            errorMessage,
            stopReason,
            termination,
            totalSteps,
            inputTokens,
            outputTokens,
            cacheReadTokens,
            DefaultContextLimit,
            completedAt);
    }

    static long ParseTokenCount(JsonNode? node)
    {
        if (node is null)
            return 0;
        try
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<long>(out long num))
                    return num;
                if (jv.TryGetValue<string>(out string? str) && long.TryParse(str, out long parsed))
                    return parsed;
            }
        }
        catch
        {
        }
        return 0;
    }

    static ToolUsageItem[] ExtractToolUsages(SortedDictionary<int, JsonObject> steps, int startIndex)
    {
        var items = new List<ToolUsageItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var proposals = new List<JsonObject>();

        foreach (var (index, step) in steps)
        {
            if (index < startIndex)
                continue;

            if (step["plannerResponse"]?["toolCalls"] is JsonArray proposedCalls)
            {
                foreach (var node in proposedCalls)
                    if (node is JsonObject obj) proposals.Add(obj);
            }

            if (step["plannerResponse"] is not null || step["userInput"] is not null)
                continue;

            var call = step["metadata"]?["modifiedToolCall"] as JsonObject
                ?? step["metadata"]?["toolCall"] as JsonObject
                ?? step["mcpTool"]?["toolCall"] as JsonObject;

            string stepType = Regex.Replace(step["type"]?.GetValue<string>() ?? string.Empty, "^CORTEX_STEP_TYPE_", string.Empty);
            string normalizedType = NormalizeKey(stepType);
            if (call is null && !ToolDisplayNames.ContainsKey(normalizedType))
                continue;

            string id = call?["id"]?.GetValue<string>() ?? $"step:{index}";
            if (!seen.Add(id))
                continue;

            AddAlias(step["metadata"]?["toolCall"]?["id"]?.GetValue<string>());
            AddAlias(step["metadata"]?["modifiedToolCall"]?["id"]?.GetValue<string>());
            AddAlias(step["mcpTool"]?["toolCall"]?["id"]?.GetValue<string>());

            string name = ResolveToolName(step, call, normalizedType);
            string inputText = FormatToolInput(call, step);
            string resultText = FormatToolResult(step);
            string statusCode = step["status"]?.GetValue<string>() ?? string.Empty;
            bool isError = step["errorMessage"] is not null || Regex.IsMatch(statusCode, "_(ERROR|CANCELED|INTERRUPTED|HALTED|INVALID)$");
            bool isRunning = Regex.IsMatch(statusCode, "_(GENERATING|QUEUED|PENDING|RUNNING|WAITING)$");
            string statusText = FormatStepStatus(statusCode, step);

            items.Add(new ToolUsageItem(id, name, inputText, resultText, statusText, isError, isRunning));
        }

        foreach (var call in proposals)
        {
            string? id = call["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
                continue;

            string name = ResolveToolName(null, call, string.Empty);
            string inputText = FormatJsonText(call["argumentsJson"]?.GetValue<string>() ?? call["invalidJsonStr"]?.GetValue<string>())
                ?? Strings.ToolNoInput;
            items.Add(new ToolUsageItem(id, name, inputText, Strings.ToolNoResult, "Queued", false, true));
        }

        return [.. items];

        void AddAlias(string? alias)
        {
            if (!string.IsNullOrEmpty(alias))
                seen.Add(alias);
        }
    }

    static string ResolveToolName(JsonObject? step, JsonObject? call, string normalizedType)
    {
        string? rawName = call?["name"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            string key = NormalizeKey(rawName);
            return ToolDisplayNames.TryGetValue(key, out string? mapped) ? mapped : rawName;
        }

        string? summary = step?["metadata"]?["toolSummary"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(summary))
            return summary;

        if (!string.IsNullOrEmpty(normalizedType) && ToolDisplayNames.TryGetValue(normalizedType, out string? typeName))
            return typeName;

        return step?["metadata"]?["toolAction"]?.GetValue<string>() ?? "tool";
    }

    static string FormatToolInput(JsonObject? call, JsonObject step)
    {
        string? args = call?["argumentsJson"]?.GetValue<string>() ?? call?["invalidJsonStr"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(args))
            return FormatJsonText(args) ?? args;

        if (step["runCommand"]?["commandLine"]?.GetValue<string>() is { Length: > 0 } cmd)
            return cmd;

        return Strings.ToolNoInput;
    }

    static string FormatToolResult(JsonObject step)
    {
        if (step["errorMessage"]?["error"] is JsonNode err)
            return ExtractErrorMessage(err) ?? Strings.ToolNoResult;

        foreach (var prop in step)
        {
            if (prop.Key is "type" or "status" or "metadata" or "subtrajectory" or "taskDetails")
                continue;

            if (prop.Value is not JsonObject body)
                continue;

            string?[] candidates =
            [
                body["resultString"]?.GetValue<string>(),
                body["combinedOutput"]?["full"]?.GetValue<string>(),
                body["stdoutOutput"]?["full"]?.GetValue<string>(),
                body["stdout"]?.GetValue<string>(),
                body["output"]?["full"]?.GetValue<string>(),
                body["response"]?.GetValue<string>(),
                body["content"]?.GetValue<string>(),
                body["text"]?.GetValue<string>()
            ];

            foreach (string? value in candidates)
                if (!string.IsNullOrEmpty(value))
                    return value;

            var compact = new JsonObject();
            foreach (var inner in body)
            {
                if (inner.Key is "serverInfo" or "serverName" or "toolCall" or "metadata" or "rawDebugOutput" or "autoRunDecision" or "thoughtSignature" or "thinkingSignature" or "commandId" or "terminalId" or "requestedTerminalId")
                    continue;
                compact[inner.Key] = inner.Value?.DeepClone();
            }

            if (compact.Count > 0)
                return compact.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        return Strings.ToolNoResult;
    }

    static string FormatStepStatus(string statusCode, JsonObject step)
    {
        if (step["runCommand"]?["userRejected"]?.GetValue<bool>() == true || step["mcpTool"]?["userRejected"]?.GetValue<bool>() == true)
            return "Rejected";
        if (step["runCommand"]?["timedOut"]?.GetValue<bool>() == true)
            return "Timed out";
        if (step["runCommand"]?["exitCode"]?.GetValue<int>() is { } code && code != 0)
            return $"Exit code {code}";

        return statusCode switch
        {
            "CORTEX_STEP_STATUS_DONE" => "Done",
            "CORTEX_STEP_STATUS_ERROR" => "Error",
            "CORTEX_STEP_STATUS_CANCELED" => "Canceled",
            "CORTEX_STEP_STATUS_INTERRUPTED" => "Interrupted",
            "CORTEX_STEP_STATUS_HALTED" => "Halted",
            "CORTEX_STEP_STATUS_GENERATING" => "Generating",
            "CORTEX_STEP_STATUS_QUEUED" => "Queued",
            "CORTEX_STEP_STATUS_PENDING" => "Pending",
            "CORTEX_STEP_STATUS_RUNNING" => "Running",
            "CORTEX_STEP_STATUS_WAITING" => "Waiting",
            _ => string.IsNullOrEmpty(statusCode) ? "Unknown" : statusCode
        };
    }

    static string? FormatJsonText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            var node = JsonNode.Parse(raw);
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? raw;
        }
        catch
        {
            return raw;
        }
    }

    static string? ExtractErrorMessage(JsonNode? node)
    {
        if (node is null)
            return null;
        return node["shortError"]?.GetValue<string>()
            ?? node["userErrorMessage"]?.GetValue<string>()
            ?? node["modelErrorMessage"]?.GetValue<string>()
            ?? node["fullError"]?.GetValue<string>()
            ?? node["message"]?.GetValue<string>();
    }

    static string NormalizeKey(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]", string.Empty);

    static string TruncateForLog(string text, int maxLength) => text.Length <= maxLength ? text : text[..maxLength] + "...";
}
