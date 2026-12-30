namespace FastAsk.Services;

/// <summary>Holds connection endpoint details for the running Antigravity language server.</summary>
internal sealed record AntigravityConnectionInfo(
    string BaseUrl,
    string OriginUrl,
    string CsrfToken,
    int HttpPort,
    int HttpsPort,
    int ServerPid,
    string AppDataDir);

/// <summary>Represents a single model/effort entry returned by Antigravity.</summary>
internal sealed record ModelCatalogEntry(
    string Name,
    string Label,
    string? Effort,
    string? ModelId,
    string? Alias);

/// <summary>Groups supported reasoning efforts under a single model display name.</summary>
internal sealed record ModelGroup(string Name, string[] Efforts)
{
    public override string ToString() => Name;
}

/// <summary>Represents a single tool invocation observed in a conversation turn.</summary>
internal sealed record ToolUsageItem(
    string Id,
    string ToolName,
    string InputText,
    string ResultText,
    string StatusText,
    bool IsError,
    bool IsRunning);

/// <summary>Describes the live or final state of a single streamed turn.</summary>
internal sealed record ChatTurnSnapshot(
    string ConversationId,
    string RunStatus,
    string AssistantText,
    ToolUsageItem[] ToolUsages,
    bool IsComplete,
    bool Succeeded,
    bool IsCanceled,
    string? ErrorMessage,
    string? StopReason,
    string? TerminationReason,
    int TotalSteps);

/// <summary>Contains the catalog returned from Antigravity's GetUserStatus endpoint.</summary>
internal sealed record ModelCatalogSnapshot(
    ModelCatalogEntry[] Entries,
    ModelGroup[] Groups,
    ModelCatalogEntry? DefaultEntry);
