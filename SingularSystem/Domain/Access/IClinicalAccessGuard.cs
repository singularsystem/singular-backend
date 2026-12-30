using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Models.Entities;

namespace SingularSystem.Domain.Access
{
    public sealed record ClinicalAccessResult(
        bool IsAllowed,
        int StatusCode,
        Student? Student,
        ApplicationUser? User,
        IList<string> Roles,
        string? ErrorMessage)
    {
        public static ClinicalAccessResult Allow(Student student, ApplicationUser user, IList<string> roles)
            => new(true, 200, student, user, roles, null);

        public static ClinicalAccessResult Deny(int statusCode, string message)
            => new(false, statusCode, null, null, Array.Empty<string>(), message);
    }

    public interface IClinicalAccessGuard
    {
        Task<ClinicalAccessResult> AuthorizeStudentAsync(
            ClaimsPrincipal principal,
            Guid studentId,
            bool ignoreQueryFilters = false,
            CancellationToken ct = default);

        Task<ClinicalAccessResult> AuthorizeDocumentChainAsync(
            ClaimsPrincipal principal,
            Guid studentId,
            Guid? expectedStudentIdOnParent,
            CancellationToken ct = default);

        IQueryable<Student> ScopeStudentsQuery(
            IQueryable<Student> query,
            ApplicationUser user,
            IList<string> roles,
            ITenantContext? tenant);
    }
}
