using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Idempotency;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class IdempotencyReplayPropertyTests
    {
        // Feature: modulo-5-painel-admin-plataforma, Property 11: Repetir a mesma Idempotency-Key não duplica efeito
        // Validates: Requirements 13.1, 13.6, 13.7
        [Property(MaxTest = 100)]
        public Property Same_key_replays_identical_response_blocks_concurrent_and_rejects_body_mismatch(
            NonEmptyString reasonA,
            NonEmptyString reasonB,
            PositiveInt seed)
        {
            var cleanA = $"{reasonA.Get}-1";
            var cleanB = $"{reasonB.Get}-2";
            var body1 = JsonSerializer.Serialize(new { reason = cleanA, quotaDocuments = seed.Get % 50 });
            var body2 = JsonSerializer.Serialize(new { reason = cleanB, quotaDocuments = (seed.Get % 50) + 1 });
            var key = $"idem-{seed.Get}-{Guid.NewGuid():N}";
            var route = "PUT:/api/v1/admin/tenants/t1/subscription/quota";
            var actor = "admin-1";

            var tempPath = Path.Combine(Path.GetTempPath(), $"singular-idemp-{Guid.NewGuid():N}.db");
            var connStr = $"Data Source={tempPath};Pooling=False";
            try
            {
                var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
                using (var setup = new AppDbContext(options))
                {
                    setup.Database.EnsureCreated();
                }

                // 1. Concurrent reservation: two contexts try to reserve the exact same key at the same time
                using var ctxA = new AppDbContext(options);
                using var ctxB = new AppDbContext(options);
                var svcA = new IdempotencyService(ctxA);
                var svcB = new IdempotencyService(ctxB);

                var res1 = svcA.TryReserveAsync(key, route, actor, body1).GetAwaiter().GetResult();
                var res2Concurrent = svcB.TryReserveAsync(key, route, actor, body1).GetAwaiter().GetResult();

                var onlyOneReserved = res1.Outcome == IdempotencyOutcome.Reserved &&
                                      res2Concurrent.Outcome == IdempotencyOutcome.InProgress;

                // 2. Complete first reservation with response
                const string storedJson = "{\"success\":true,\"data\":{\"quotaDocuments\":10}}";
                svcA.CompleteAsync(key, route, actor, 200, storedJson).GetAwaiter().GetResult();

                // 3. Replay with same key & semantically identical body (different whitespace/key order)
                var body1Reordered = JsonSerializer.Serialize(new { quotaDocuments = seed.Get % 50, reason = cleanA });
                using var ctxC = new AppDbContext(options);
                var svcC = new IdempotencyService(ctxC);
                var replay = svcC.TryReserveAsync(key, route, actor, body1Reordered).GetAwaiter().GetResult();
                var replayOk = replay.Outcome == IdempotencyOutcome.Replay &&
                               replay.StoredStatusCode == 200 &&
                               replay.StoredResponseJson == storedJson;

                // 4. Same key with different body -> BodyMismatch (422)
                var mismatch = svcC.TryReserveAsync(key, route, actor, body2).GetAwaiter().GetResult();
                var mismatchOk = mismatch.Outcome == IdempotencyOutcome.BodyMismatch;

                return (onlyOneReserved && replayOk && mismatchOk).ToProperty()
                    .Label($"onlyOne={onlyOneReserved}, replay={replayOk}, mismatch={mismatchOk}");
            }
            finally
            {
                if (System.IO.File.Exists(tempPath))
                {
                    try { System.IO.File.Delete(tempPath); } catch { }
                }
            }
        }
    }
}
