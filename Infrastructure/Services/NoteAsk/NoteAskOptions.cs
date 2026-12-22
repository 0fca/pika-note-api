using System;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed class NoteAskOptions
{
    public bool Enabled { get; set; }
    public bool IndexEnabled { get; set; }
    public bool SharedEvidenceEnabled { get; set; }
    public bool SharedEvidenceLexicalRankingEnabled { get; set; }
    public bool UseAgentExecution { get; set; }
    public Guid? ExecutionAgentId { get; set; }
    public int ExecutionTimeoutSeconds { get; set; } = 60;
    public int RequestTimeoutSeconds => UseAgentExecution ? ExecutionTimeoutSeconds : TotalSeconds;
    public bool DelegationEnabled { get; set; }
    public bool RequireDelegatedEvidence { get; set; } = true;
    public string? DelegationKey { get; set; }
    public string? DelegationKeyFile { get; set; }
    public int DelegationLifetimeSeconds { get; set; } = 75;
    public bool IndexOnCreate { get; set; } = true;
    public bool IndexOnUpdate { get; set; } = true;
    public bool IndexOnRead { get; set; } = true;
    public bool AutoBackfillEnabled { get; set; } = true;
    public int AutoBackfillBatchSize { get; set; } = 16;
    public int AutoBackfillConcurrency { get; set; } = 1;
    public int AutoBackfillBatchTimeoutSeconds { get; set; } = 15;
    public int AutoBackfillCooldownSeconds { get; set; } = 60;
    public int MaximumContentBytes { get; set; } = 1024 * 1024;
    public int RefreshBatchSize { get; set; } = 16;
    public int MaximumScanPages { get; set; } = 128;
    public int AskCapacity { get; set; } = 8;
    public int ReadCapacity { get; set; } = 4;
    public int InferenceCapacity { get; set; } = 2;
    public int TotalSeconds { get; set; } = 45;
    public int RetrievalSeconds { get; set; } = 15;
    public int MutationIndexSeconds { get; set; } = 3;
    public int InferenceSeconds { get; set; } = 20;
    public int MaximumEvidenceBytes { get; set; } = 1500;
    public string? PostgresConnectionString { get; set; }
    public string? ChatBaseUrl { get; set; }
    public string? ChatClientId { get; set; }
    public string? ChatClientSecret { get; set; }
    public string? ChatIssuer { get; set; }

    public void Validate()
    {
        if (UseAgentExecution && (!Enabled || !IndexEnabled || !SharedEvidenceEnabled || !DelegationEnabled ||
            ExecutionAgentId is null || ExecutionAgentId == Guid.Empty || ExecutionTimeoutSeconds is < 15 or > 240 ||
            !Uri.TryCreate(ChatBaseUrl, UriKind.Absolute, out var chatUri) || chatUri.Scheme != "https" ||
            chatUri.UserInfo.Length != 0 || chatUri.Query.Length != 0 || chatUri.Fragment.Length != 0 || chatUri.AbsolutePath != "/"))
            throw new InvalidOperationException("Invalid NoteAsk agent execution configuration.");
        if (DelegationEnabled && (!Enabled || !IndexEnabled || !SharedEvidenceEnabled ||
            DelegationLifetimeSeconds is < 15 or > 120 || !NoteEvidenceGrantCodec.HasValidKey(this)))
            throw new InvalidOperationException("Invalid NoteAsk delegation configuration.");
        if (!Enabled && !IndexEnabled) return;
        if (MaximumContentBytes is < 1024 or > 1024 * 1024
            || RefreshBatchSize is < 1 or > 32
            || MaximumScanPages is < 1 or > 1000 || AskCapacity is < 1 or > 32
            || ReadCapacity is < 1 or > 4 || InferenceCapacity is < 1 or > 2
            || TotalSeconds is < 1 or > 60 || RetrievalSeconds is < 1 or > 30
            || MutationIndexSeconds is < 1 or > 5 || RetrievalSeconds > TotalSeconds
            || InferenceSeconds is < 1 or > 35 || InferenceSeconds > TotalSeconds
            || AutoBackfillBatchSize is < 1 or > 32 || AutoBackfillConcurrency is < 1 or > 2
            || AutoBackfillBatchTimeoutSeconds is < 1 or > 30 || AutoBackfillCooldownSeconds is < 5 or > 3600
            || MaximumEvidenceBytes is < 256 or > 6000 || string.IsNullOrWhiteSpace(PostgresConnectionString))
            throw new InvalidOperationException("Invalid NoteAsk bounds or PostgreSQL configuration.");
    }
}
