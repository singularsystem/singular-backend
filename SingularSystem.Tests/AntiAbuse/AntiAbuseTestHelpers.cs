using System;
using Microsoft.Extensions.Options;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class MutableOptionsMonitor<T> : IOptionsMonitor<T>
    {
        private T _current;

        public MutableOptionsMonitor(T initial)
        {
            _current = initial;
        }

        public T CurrentValue => _current;

        public T Get(string? name) => _current;

        public void Set(T value) => _current = value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    public sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTime utc)
        {
            var normalized = utc.Kind == DateTimeKind.Utc
                ? utc
                : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            _utcNow = new DateTimeOffset(normalized, TimeSpan.Zero);
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }
    }
}
