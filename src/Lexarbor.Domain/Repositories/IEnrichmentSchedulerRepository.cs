using Lexarbor.Domain.Models;

namespace Lexarbor.Domain.Repositories;

// Best-effort wakeups only. Durable discovery remains authoritative.
public interface IEnrichmentChangeNotifier
{
    void Notify(IReadOnlyList<string> wordIds);
    // Exact audio requirements bypass the bounded word/meaning discovery page.
    // Existing notification consumers retain their word-only fallback.
    void Notify(IReadOnlyList<string> wordIds, IReadOnlyList<EnrichmentTargetKey> audioTargets) => Notify(wordIds);
}

public sealed record EnrichmentServicePolicy(int FailureThreshold, int PauseSeconds, int MaxPauseSeconds,
    int ThrottleSeconds, int MaxThrottleSeconds);
public sealed record EnrichmentServiceAdmission(string ServiceId, string ConfigurationVersion, string? LeaseId,
    bool Probe, EnrichmentWaitReason? WaitReason, long NextAttemptAtUnixMs);
public sealed record EnrichmentServiceStatus(string Id, string ConfigurationVersion, int ConsecutiveFailures,
    int ThrottleSeconds, bool Paused, bool Blocked, int PauseSeconds, long NextAttemptAtUnixMs,
    string? LeaseId, long? LeaseExpiresAtUnixMs);
public sealed record EnrichmentServiceProbe(string Id, string ServiceId, string Result, bool RequestMade,
    long StartedAtUnixMs, long? FinishedAtUnixMs);
public sealed record EnrichmentCallCompletion(EnrichmentExecutionGuard Guard, string CallId, EnrichmentCallResult Result,
    string ErrorCode, long? NextAttemptAtUnixMs, bool FollowServiceBackoff = true);

public sealed record EnrichmentDispatch(string Id, string WordId, string Step, string Lane, long QueuedAtUnixMs);
public sealed record EnrichmentServiceAvailability(int AvailableSlots, long NextCheckAtUnixMs);

public sealed record EnrichmentDiscoveryProgress(int WordsScanned, int WordsTotal, int MeaningsScanned, int MeaningsTotal, bool InitialCompleted);

public interface IEnrichmentSchedulerRepository
{
    Task<EnrichmentDiscoveryProgress?> DiscoveryProgressAsync(CancellationToken token) => Task.FromResult<EnrichmentDiscoveryProgress?>(null);
    Task<IReadOnlyList<EnrichmentTargetKey>> DiscoverAsync(int batchSize, IReadOnlyList<string> recentWordIds, CancellationToken token, bool includeExpansion = true);
    Task<IReadOnlyList<EnrichmentDispatch>> PlanAsync(int limit, long now, IReadOnlyList<string> excludedWords, CancellationToken token, bool expansionReady = true, bool preparationReady = true);
    Task<IReadOnlyList<string>> DueAsync(int limit, long now, CancellationToken token);
    Task<EnrichmentServiceAdmission> EnterServiceAsync(string serviceId, string configurationVersion,
        bool probe, long now, long expiresAt, CancellationToken token, int capacity = 1);
    Task<long> FinishServiceAsync(EnrichmentServiceAdmission admission, string outcome, string? errorCode,
        bool requestMade, long now, long? retryAfterAt, EnrichmentServicePolicy policy, CancellationToken token,
        EnrichmentCallCompletion? completion = null);
    Task<EnrichmentServiceStatus?> ServiceAsync(string serviceId, CancellationToken token);
    Task<EnrichmentServiceAvailability> AvailabilityAsync(string serviceId, string configurationVersion,
        int capacity, long now, CancellationToken token);
    Task<IReadOnlyList<EnrichmentServiceProbe>> ProbesAsync(string serviceId, CancellationToken token);
    Task<EnrichmentPlan?> ProbePlanAsync(AudioLocale locale, string textConfigurationVersion, CancellationToken token);
}
