using SingularSystem.Models.Entities;

namespace SingularSystem.Domain.Access
{
    public interface IDocumentImmutabilityPolicy
    {
        bool IsImmutable(Report? report);
        bool IsImmutable(PEI? pei);
        bool IsImmutable(PAEE? paee);
        bool IsImmutable(RegularTeacherEvaluationDocument? document);
    }
}
