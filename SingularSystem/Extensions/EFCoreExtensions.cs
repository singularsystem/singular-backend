using SingularSystem.Infrastructure.Interceptors;
using SingularSystem.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace SingularSystem.Extensions
{
    public static class EFCoreExtensions
    {
        public static IServiceCollection InjectDbContext(this IServiceCollection services, IConfiguration config)
        {
            services.AddSingleton(ConcurrencyStampInterceptor.Instance);
            services.AddSingleton(AdminAuditImmutabilityInterceptor.Instance);
            services.AddSingleton(SecurityAuditImmutabilityInterceptor.Instance);

            services.AddDbContext<AppDbContext>((sp, options) =>
                    options.UseSqlServer(
                        config.GetConnectionString("DefaultConnection"),
                        sqlOptions =>
                        {
                            sqlOptions.CommandTimeout(120);
                        }
                    )
                    .AddInterceptors(
                        sp.GetRequiredService<ConcurrencyStampInterceptor>(),
                        sp.GetRequiredService<AdminAuditImmutabilityInterceptor>(),
                        sp.GetRequiredService<SecurityAuditImmutabilityInterceptor>()
                    )
            );

            return services;
        }
    }
}
