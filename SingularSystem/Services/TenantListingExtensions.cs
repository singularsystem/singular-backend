using System.Linq;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public static class TenantListingExtensions
    {
        /// <summary>
        /// Restringe documentos aos alunos do tenant quando o contexto é Plano_Privado.
        /// Fora de Plano_Privado (e quando não é Admin), restringe estritamente a alunos públicos (TenantId nulo/vazio).
        /// </summary>
        public static IQueryable<T> WhereStudentInTenant<T>(
            this IQueryable<T> query,
            ITenantContext? tenant,
            bool isAdmin = false)
            where T : BaseDocument
        {
            if (tenant?.IsPrivatePlan == true)
            {
                var tenantId = tenant.TenantId;
                return query.Where(d => d.Student != null && d.Student.TenantId == tenantId);
            }

            if (!isAdmin)
            {
                return query.Where(d => d.Student != null && (d.Student.TenantId == null || d.Student.TenantId == ""));
            }

            return query;
        }

        /// <summary>
        /// Mesmo critério sobre a própria query de alunos.
        /// </summary>
        public static IQueryable<Student> WhereInTenant(
            this IQueryable<Student> query,
            ITenantContext? tenant,
            bool isAdmin = false)
        {
            if (tenant?.IsPrivatePlan == true)
            {
                var tenantId = tenant.TenantId;
                return query.Where(s => s.TenantId == tenantId);
            }

            if (!isAdmin)
            {
                return query.Where(s => s.TenantId == null || s.TenantId == "");
            }

            return query;
        }
    }
}
