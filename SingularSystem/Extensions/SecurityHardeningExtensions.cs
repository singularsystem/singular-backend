using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Backup;
using SingularSystem.Domain.NeckBook;
using SingularSystem.Domain.Privacy;
using SingularSystem.Domain.Security;
using SingularSystem.Domain.Storage;
using SingularSystem.Services;

namespace SingularSystem.Extensions
{
    public static class SecurityHardeningExtensions
    {
        public static IServiceCollection AddSecurityHardeningServices(this IServiceCollection services)
        {
            services.AddScoped<IClinicalAccessGuard, ClinicalAccessGuard>();
            services.AddSingleton<IDocumentImmutabilityPolicy>(DocumentImmutabilityPolicy.Default);
            services.AddSingleton<IUserManagementPolicy, UserManagementPolicy>();
            services.AddSingleton<IFileContentInspector, MagicByteFileContentInspector>();
            services.AddSingleton<INeckBookOwnershipStore, InMemoryNeckBookOwnershipStore>();
            services.AddScoped<ISecurityAuditLogger, SecurityAuditLogger>();
            services.AddScoped<IDatabaseBackupProvider, SqlServerBackupService>();
            services.AddScoped<IBackupService, SqlServerBackupService>();
            services.AddScoped<IGuardianConsentService, GuardianConsentService>();
            services.AddScoped<IDsarStorageCleaner, S3DsarStorageCleaner>();
            services.AddScoped<IDsarService, DsarService>();
            services.AddScoped<IAutomatedDecisionNoticeService, AutomatedDecisionNoticeService>();
            services.AddScoped<IMfaService, MfaService>();
            return services;
        }
    }
}
