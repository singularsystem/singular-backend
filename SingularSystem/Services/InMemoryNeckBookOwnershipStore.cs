using System;
using Microsoft.Extensions.Caching.Memory;
using SingularSystem.Domain.NeckBook;

namespace SingularSystem.Services
{
    public sealed class InMemoryNeckBookOwnershipStore : INeckBookOwnershipStore
    {
        private const string Prefix = "neckbook_owner:";
        private readonly IMemoryCache _cache;

        public InMemoryNeckBookOwnershipStore(IMemoryCache cache)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        }

        public void Register(string identifier, NeckBookOwnershipRecord owner)
        {
            if (string.IsNullOrWhiteSpace(identifier) || owner == null)
            {
                return;
            }

            _cache.Set(
                Prefix + identifier.Trim(),
                owner,
                new MemoryCacheEntryOptions
                {
                    SlidingExpiration = TimeSpan.FromHours(24)
                });
        }

        public NeckBookOwnershipRecord? GetOwner(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                return null;
            }

            return _cache.TryGetValue(Prefix + identifier.Trim(), out NeckBookOwnershipRecord? owner)
                ? owner
                : null;
        }
    }
}
