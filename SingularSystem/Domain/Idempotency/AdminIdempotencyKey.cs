using System;

namespace SingularSystem.Domain.Idempotency
{
    public class AdminIdempotencyKey
    {
        public Guid Id { get; set; }
        public string Key { get; set; } = string.Empty;
        public string Route { get; set; } = string.Empty;
        public string ActorUserId { get; set; } = string.Empty;
        public string BodyHash { get; set; } = string.Empty;
        public string State { get; set; } = "InProgress";
        public int? ResponseStatusCode { get; set; }
        public string? ResponseJson { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
