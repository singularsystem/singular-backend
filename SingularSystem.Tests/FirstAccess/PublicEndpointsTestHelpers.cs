using System;
using System.Collections.Generic;
using System.Threading;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using SingularSystem.Jobs;
using SingularSystem.Services;

namespace SingularSystem.Tests.FirstAccess
{
    public sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public List<(Job Job, IState State)> CreatedJobs { get; } = new();

        public string Create(Job job, IState state)
        {
            CreatedJobs.Add((job, state));
            return Guid.NewGuid().ToString("N");
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;

        public int CountPublicAccountEmailJobs(PublicAccountEmailType expectedType)
        {
            var count = 0;
            foreach (var (job, _) in CreatedJobs)
            {
                if (job.Type == typeof(IPublicAccountEmailJob) &&
                    job.Method.Name == nameof(IPublicAccountEmailJob.ExecuteAsync) &&
                    job.Args.Count >= 2 &&
                    job.Args[1] is PublicAccountEmailType actualType &&
                    actualType == expectedType)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtcNow = null)
        {
            _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }
    }

    public sealed class CountingEmailRateLimiter : IEmailRateLimiter
    {
        private readonly IEmailRateLimiter _inner;
        public int AcquireCalls { get; private set; }

        public CountingEmailRateLimiter(IEmailRateLimiter inner)
        {
            _inner = inner;
        }

        public bool TryAcquire(string normalizedEmail, out TimeSpan retryAfter)
        {
            AcquireCalls++;
            return _inner.TryAcquire(normalizedEmail, out retryAfter);
        }
    }
}
