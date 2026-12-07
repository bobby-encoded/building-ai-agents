using System.Threading.RateLimiting;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace LlmGateway;

public static class Resilience
{
    public static ResiliencePipeline Build(Action<string> log, int maxRetries = 3, double breakSeconds = 1.0, CircuitBreakerStateProvider? breaker = null)
    {
        breaker ??= new CircuitBreakerStateProvider();
        var shouldHandle = new PredicateBuilder().Handle<LlmError>(e => e.Retryable).Handle<TimeoutRejectedException>();
        var random = new Random(7);

        var builder = new ResiliencePipelineBuilder();
        if (maxRetries > 0)
        {
            builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = shouldHandle,
                MaxRetryAttempts = maxRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(200),
                MaxDelay = TimeSpan.FromSeconds(2),
                Randomizer = random.NextDouble,
                DelayGenerator = args =>
                {
                    TimeSpan? retryAfter = args.Outcome.Exception is LlmError error ? error.RetryAfter : null;
                    return ValueTask.FromResult(retryAfter);
                },
                OnRetry = args =>
                {
                    log($"attempt {args.AttemptNumber + 1}: {args.Outcome.Exception} -> retry in {args.RetryDelay.TotalSeconds:F2}s (breaker {StateName(breaker)})");
                    return default;
                },
            });
        }

        return builder
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<LlmError>(e => e.Retryable),
                FailureRatio = 0.5,
                MinimumThroughput = 3,
                SamplingDuration = TimeSpan.FromSeconds(10),
                BreakDuration = TimeSpan.FromSeconds(breakSeconds),
                StateProvider = breaker,
            })
            .AddTimeout(TimeSpan.FromSeconds(30))
            .Build();
    }

    public static string StateName(CircuitBreakerStateProvider breaker)
    {
        return breaker.CircuitState switch
        {
            CircuitState.Closed => "closed",
            CircuitState.HalfOpen => "half-open",
            _ => "open",
        };
    }

    public static PartitionedRateLimiter<string> PerTenant()
    {
        return PartitionedRateLimiter.Create<string, string>(tenant =>
            RateLimitPartition.GetTokenBucketLimiter(tenant, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 3,
                TokensPerPeriod = 1,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    }
}
