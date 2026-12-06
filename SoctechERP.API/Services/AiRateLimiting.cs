using System.Security.Claims;
using System.Threading.RateLimiting;

namespace SoctechERP.API.Services
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class AiRateLimitAttribute : Attribute
    {
        public AiRateLimitAttribute(string bucket) => Bucket = bucket;

        public string Bucket { get; }
    }

    // Every request that can reach Gemini passes four limits, in this order:
    // one per signed-in user, one per client address (registration is open, so
    // per-user limits alone can be bypassed with more accounts), one shared by
    // all callers, and a cap on requests in flight. Narrower limits run first so
    // rejected callers do not spend the shared budget.
    public static class AiRateLimiting
    {
        public const string Scan = "ai-scan";
        public const string Chat = "ai-chat";

        private const string NoLimit = "";

        public static PartitionedRateLimiter<HttpContext> Create() =>
            PartitionedRateLimiter.CreateChained(PerUser(), PerAddress(), AllUsers(), InFlight());

        private static string? BucketOf(HttpContext context) =>
            context.GetEndpoint()?.Metadata.GetMetadata<AiRateLimitAttribute>()?.Bucket;

        private static PartitionedRateLimiter<HttpContext> PerUser() =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var bucket = BucketOf(context);
                if (bucket == null)
                    return RateLimitPartition.GetNoLimiter(NoLimit);

                var caller = context.User.FindFirstValue("Id")
                    ?? context.User.Identity?.Name
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown";

                return RateLimitPartition.GetTokenBucketLimiter($"{bucket}:{caller}", _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 2,
                    TokensPerPeriod = 1,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(3),
                    QueueLimit = 2,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    AutoReplenishment = true,
                });
            });

        // Same sustained rate as one user, with room for a few users sharing an address.
        private static PartitionedRateLimiter<HttpContext> PerAddress() =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var bucket = BucketOf(context);
                if (bucket == null)
                    return RateLimitPartition.GetNoLimiter(NoLimit);

                var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetTokenBucketLimiter($"{bucket}:{address}", _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 6,
                    TokensPerPeriod = 1,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(3),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });

        private static PartitionedRateLimiter<HttpContext> AllUsers() =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var bucket = BucketOf(context);
                if (bucket == null)
                    return RateLimitPartition.GetNoLimiter(NoLimit);

                var perSecond = bucket == Scan ? 1 : 2;
                return RateLimitPartition.GetTokenBucketLimiter(bucket, _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 30 * perSecond,
                    TokensPerPeriod = perSecond,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });

        private static PartitionedRateLimiter<HttpContext> InFlight() =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (BucketOf(context) == null)
                    return RateLimitPartition.GetNoLimiter(NoLimit);

                return RateLimitPartition.GetConcurrencyLimiter("gemini", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = 8,
                    QueueLimit = 0,
                });
            });
    }
}
