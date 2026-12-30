using SingularSystem.Domain.Access;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;

namespace SingularSystem.Services
{
    public sealed class DocumentImmutabilityPolicy : IDocumentImmutabilityPolicy
    {
        public const string ImmutableErrorMessage = "Documento já assinado ou concluído não pode ser alterado ou excluído.";

        public static readonly DocumentImmutabilityPolicy Default = new();

        public bool IsImmutable(Report? report)
        {
            if (report == null) return false;
            return report.DocumentStatus == Status.Complete
                || report.SignatureBlocked
                || report.SocialWorkerSign
                || report.PsychologistSign
                || report.PsychopedagogueSign
                || report.SocialWorkerSignedAt != null
                || report.PsychologistSignedAt != null
                || report.PsychopedagogueSignedAt != null;
        }

        public bool IsImmutable(PEI? pei)
        {
            if (pei == null) return false;
            return pei.DocumentStatus == Status.Complete
                || pei.TeacherSign
                || pei.SignedAt != null;
        }

        public bool IsImmutable(PAEE? paee)
        {
            if (paee == null) return false;
            return paee.DocumentStatus == Status.Complete
                || paee.TeacherSign
                || paee.SignedAt != null;
        }

        public bool IsImmutable(RegularTeacherEvaluationDocument? document)
        {
            if (document == null) return false;
            return document.DocumentStatus == Status.Complete
                || document.TeacherSign
                || document.SignedAt != null;
        }
    }
}
