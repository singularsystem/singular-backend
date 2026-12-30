using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public sealed class ClinicalAccessGuard : IClinicalAccessGuard
    {
        private readonly AppDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IStudentAccessPolicy _studentAccessPolicy;
        private readonly ITenantContext _tenantContext;

        public ClinicalAccessGuard(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            IStudentAccessPolicy studentAccessPolicy,
            ITenantContext tenantContext)
        {
            _db = db;
            _userManager = userManager;
            _studentAccessPolicy = studentAccessPolicy;
            _tenantContext = tenantContext;
        }

        public async Task<ClinicalAccessResult> AuthorizeStudentAsync(
            ClaimsPrincipal principal,
            Guid studentId,
            bool ignoreQueryFilters = false,
            CancellationToken ct = default)
        {
            var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId))
            {
                return ClinicalAccessResult.Deny(StatusCodes.Status401Unauthorized, "Não autorizado.");
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null || !user.IsActive)
            {
                return ClinicalAccessResult.Deny(StatusCodes.Status401Unauthorized, "Não autorizado.");
            }

            var roles = await _userManager.GetRolesAsync(user);

            IQueryable<Student> studentQuery = _db.Students.AsNoTracking().Include(s => s.School);
            if (ignoreQueryFilters)
            {
                studentQuery = studentQuery.IgnoreQueryFilters();
            }

            var student = await studentQuery.FirstOrDefaultAsync(s => s.ID == studentId, ct);
            if (student == null)
            {
                return ClinicalAccessResult.Deny(StatusCodes.Status404NotFound, $"Estudante com ID {studentId} não encontrado.");
            }

            if (!_studentAccessPolicy.CanAccess(user, student, roles, _tenantContext))
            {
                return ClinicalAccessResult.Deny(StatusCodes.Status403Forbidden, DocumentAccessDenied.Body().Message);
            }

            return ClinicalAccessResult.Allow(student, user, roles);
        }

        public async Task<ClinicalAccessResult> AuthorizeDocumentChainAsync(
            ClaimsPrincipal principal,
            Guid studentId,
            Guid? expectedStudentIdOnParent,
            CancellationToken ct = default)
        {
            if (expectedStudentIdOnParent.HasValue && expectedStudentIdOnParent.Value != studentId)
            {
                return ClinicalAccessResult.Deny(StatusCodes.Status403Forbidden, DocumentAccessDenied.Body().Message);
            }

            return await AuthorizeStudentAsync(principal, studentId, ignoreQueryFilters: false, ct);
        }

        public IQueryable<Student> ScopeStudentsQuery(
            IQueryable<Student> query,
            ApplicationUser user,
            IList<string> roles,
            ITenantContext? tenant)
        {
            if (tenant?.IsPrivatePlan == true)
            {
                var tenantId = tenant.TenantId;
                return query.Where(s => s.TenantId == tenantId);
            }

            if (roles.Contains("Admin"))
            {
                return query;
            }

            // Público não-Admin: nunca expor registros de tenants privados
            query = query.Where(s => s.TenantId == null || s.TenantId == "");

            var hasGeo = !string.IsNullOrWhiteSpace(user.City) && !string.IsNullOrWhiteSpace(user.State);
            var hasSchool = user.SchoolID.HasValue;

            if (!hasGeo && !hasSchool)
            {
                return query.Where(_ => false);
            }

            if (hasGeo && hasSchool)
            {
                var city = user.City;
                var state = user.State;
                var schoolId = user.SchoolID!.Value;
                return query.Where(s =>
                    (s.City == city && s.State == state) ||
                    (s.School != null && s.School.City == city && s.School.State == state) ||
                    s.SchoolID == schoolId);
            }

            if (hasGeo)
            {
                var city = user.City;
                var state = user.State;
                return query.Where(s =>
                    (s.City == city && s.State == state) ||
                    (s.School != null && s.School.City == city && s.School.State == state));
            }

            var onlySchoolId = user.SchoolID!.Value;
            return query.Where(s => s.SchoolID == onlySchoolId);
        }
    }
}
