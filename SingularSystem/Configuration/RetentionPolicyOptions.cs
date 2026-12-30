namespace SingularSystem.Configuration
{
    public sealed class RetentionPolicyOptions
    {
        public const string SectionName = "RetentionPolicy";

        public int LogsRetentionDays { get; set; } = 180;
        public int NotificationsRetentionDays { get; set; } = 180;
        public int DeactivatedStudentRetentionDays { get; set; } = 1825;
        public bool EnableStudentAutoAnonymization { get; set; } = false;
        public int CheckoutAuditFiscalRetentionDays { get; set; } = 1825;
        public int AdminAuditRetentionDays { get; set; } = 1825;
        public int SecurityAuditRetentionDays { get; set; } = 1825;
        public int BatchSize { get; set; } = 200;
        public int MaxBatchesPerRun { get; set; } = 50;
    }
}
