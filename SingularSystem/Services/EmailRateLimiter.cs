using System;
using System.Collections.Generic;
using Microsoft.Extensions.Caching.Memory;

namespace SingularSystem.Services
{
    public interface IEmailRateLimiter
    {
        /// <summary>
        /// Retorna true se a requisição é permitida (e já contabiliza na janela deslizante);
        /// false se o limite por e-mail normalizado foi excedido, definindo <paramref name="retryAfter"/>
        /// em segundos inteiros entre 1 e 3600.
        /// </summary>
        bool TryAcquire(string normalizedEmail, out TimeSpan retryAfter);
    }

    public sealed class EmailRateLimiter : IEmailRateLimiter
    {
        public const int MaxRequestsPerWindow = 3;
        public static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(60);

        private sealed class Bucket
        {
            public readonly object Sync = new();
            public readonly List<DateTimeOffset> Timestamps = new();
        }

        private readonly IMemoryCache _cache;
        private readonly TimeProvider _timeProvider;
        private readonly object _createLock = new();

        public EmailRateLimiter(IMemoryCache cache, TimeProvider? timeProvider = null)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public bool TryAcquire(string normalizedEmail, out TimeSpan retryAfter)
        {
            var keyEmail = NormalizeEmail(normalizedEmail);
            var cacheKey = $"email-rate-limit:{keyEmail}";
            var now = _timeProvider.GetUtcNow();

            Bucket bucket;
            lock (_createLock)
            {
                bucket = _cache.GetOrCreate(cacheKey, entry =>
                {
                    entry.SlidingExpiration = WindowDuration.Add(TimeSpan.FromMinutes(5));
                    return new Bucket();
                })!;
            }

            lock (bucket.Sync)
            {
                var cutoff = now - WindowDuration;
                bucket.Timestamps.RemoveAll(t => t <= cutoff);

                if (bucket.Timestamps.Count >= MaxRequestsPerWindow)
                {
                    var oldest = bucket.Timestamps[0];
                    var remaining = (oldest + WindowDuration) - now;
                    var seconds = Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, 3600);
                    retryAfter = TimeSpan.FromSeconds(seconds);
                    return false;
                }

                bucket.Timestamps.Add(now);
                retryAfter = TimeSpan.Zero;
                return true;
            }
        }

        public static string NormalizeEmail(string? email) =>
            string.IsNullOrWhiteSpace(email) ? string.Empty : email.Trim().ToLowerInvariant();
    }

    public static class PublicAccountEmailValidator
    {
        public const int MaxEmailLength = 254;

        public static bool TryValidateAndNormalize(string? rawEmail, out string normalizedEmail)
        {
            normalizedEmail = string.Empty;

            if (string.IsNullOrWhiteSpace(rawEmail))
            {
                return false;
            }

            var trimmed = rawEmail.Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxEmailLength)
            {
                return false;
            }

            foreach (var ch in trimmed)
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    return false;
                }
            }

            if (!ProvisioningService.IsValidEmailFormat(trimmed))
            {
                return false;
            }

            normalizedEmail = trimmed.ToLowerInvariant();
            return true;
        }
    }
}
