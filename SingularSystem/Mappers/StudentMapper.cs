using SingularSystem.DTOs.PsychopedagogueReports.PsychopedagogueQuestionnaires;
using SingularSystem.DTOs.Students;
using SingularSystem.DTOs.Users;
using SingularSystem.Extensions;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using System.Data;

namespace SingularSystem.Mappers
{
    public static class StudentMapper
    {
        private static List<TypeOfDisability> ParseDisabilities(IEnumerable<string>? values)
        {
            if (values == null) return new List<TypeOfDisability>();
            return values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => Helpers.GetEnumValueFromDisplayName<TypeOfDisability>(v.Trim()))
                .Where(e => e != TypeOfDisability.None && Enum.IsDefined(typeof(TypeOfDisability), e))
                .Distinct()
                .ToList();
        }

        private static List<TypeOfDisorder> ParseDisorders(IEnumerable<string>? values)
        {
            if (values == null) return new List<TypeOfDisorder>();
            return values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => Helpers.GetEnumValueFromDisplayName<TypeOfDisorder>(v.Trim()))
                .Where(e => e != TypeOfDisorder.None && Enum.IsDefined(typeof(TypeOfDisorder), e))
                .Distinct()
                .ToList();
        }

        private static string FormatDisabilitySummary(IEnumerable<TypeOfDisability> disabilities)
        {
            var list = disabilities.Where(d => d != TypeOfDisability.None).Distinct().ToList();
            if (list.Count == 0) return string.Empty;
            if (list.Count > 1) return TypeOfDisability.Multiple.GetDisplayName();
            return list[0].GetDisplayName();
        }

        public static Student ToEntity(
            StudentRequest model, School? school
        )
        {
            var parsedDisabilities = ParseDisabilities(model.TypeOfDisability);
            var parsedDisorders = ParseDisorders(model.TypeOfDisorder);

            var student = new Student()
            {
                FullName = model.FullName,
                Sex = Helpers.GetEnumValueFromDisplayName<Sex>(model.Sex),
                DateOfBirth = model.DateOfBirth,
                Address = model.Address,
                City = Helpers.NormalizeCity(model.City ?? string.Empty),
                State = Helpers.NormalizeState(model.State ?? string.Empty),
                Serie = Helpers.GetEnumValueFromDisplayName<Serie>(model.Serie),
                NameOfPersonResponsible = model.NameOfPersonResponsible,
                MaritalStatusParents = Helpers.GetEnumValueFromDisplayName<MaritalStatus>(model.MaritalStatusParents),
                SkinColor = Helpers.GetEnumValueFromDisplayName<SkinColor>(model.SkinColor),
                SUSCard = string.IsNullOrWhiteSpace(model.SUSCard) ? null : model.SUSCard.Trim(),
                RG = string.IsNullOrWhiteSpace(model.RG) ? null : model.RG.Trim(),
                CPF = string.IsNullOrWhiteSpace(model.CPF) ? null : model.CPF.Trim(),
                School = school,
                SchoolID = school?.ID,
                RegistrationType = parsedDisabilities.Count > 0 ? "AEE" : "Geral",
                Disabilities = parsedDisabilities
                    .Select(d => new Student_TypeOfDisability { Disability = d })
                    .ToList(),
                Disorders = parsedDisorders
                    .Select(d => new Student_TypeOfDisorder { Disorder = d })
                    .ToList()
            };

            return student;
        }

        public static StudentResponse ToResponse(
            Student entity
        )
        {
            var disabilities = entity.Disabilities?
                .Where(d => d.Disability != TypeOfDisability.None)
                .Select(d => d.Disability)
                .Distinct()
                .ToList() ?? new List<TypeOfDisability>();

            var disorders = entity.Disorders?
                .Where(d => d.Disorder != TypeOfDisorder.None)
                .Select(d => d.Disorder.GetDisplayName())
                .Distinct()
                .ToList() ?? new List<string>();

            return new StudentResponse()
            {
                ID = entity.ID,
                FullName = entity.FullName,
                Sex = entity.Sex.GetDisplayName(),
                DateOfBirth = entity.DateOfBirth,
                City = Helpers.NormalizeCity(entity.City),
                State = Helpers.NormalizeState(entity.State),
                Address = entity.Address,
                Serie = entity.Serie.GetDisplayName(),
                SchoolName = entity.School?.Name ?? "",
                SchoolCity = Helpers.NormalizeCity(entity.School?.City ?? ""),
                SchoolState = Helpers.NormalizeState(entity.School?.State ?? ""),
                NameOfPersonResponsible = entity.NameOfPersonResponsible,
                MaritalStatusParents = entity.MaritalStatusParents.GetDisplayName() ?? "",
                SkinColor = entity.SkinColor.GetDisplayName(),
                SUSCard = entity.SUSCard ?? "",
                RG = entity.RG ?? "",
                CPF = entity.CPF ?? "",
                RegistrationType = string.IsNullOrWhiteSpace(entity.RegistrationType) ? "Geral" : entity.RegistrationType,
                TypeOfDisability = FormatDisabilitySummary(disabilities),
                Disabilities = disabilities.Select(d => d.GetDisplayName()).ToList(),
                Disorders = disorders,
                CreatedAt = entity.CreatedAt,
                UpdatedAt = entity.UpdatedAt,

            };
        }

        public static StudentSummaryResponse ToSummaryResponse(
            Student entity
        )
        {
            var disabilities = entity.Disabilities?
                .Where(d => d.Disability != TypeOfDisability.None)
                .Select(d => d.Disability.GetDisplayName())
                .Distinct()
                .ToList() ?? new List<string>();

            var disorders = entity.Disorders?
                .Where(d => d.Disorder != TypeOfDisorder.None)
                .Select(d => d.Disorder.GetDisplayName())
                .Distinct()
                .ToList() ?? new List<string>();

            return new StudentSummaryResponse
            {
                ID = entity.ID,
                FullName = entity.FullName,
                Sex = entity.Sex.GetDisplayName(),
                DateOfBirth = entity.DateOfBirth,
                Serie = entity.Serie.GetDisplayName(),
                RegistrationType = string.IsNullOrWhiteSpace(entity.RegistrationType) ? "Geral" : entity.RegistrationType,
                Disabilities = disabilities,
                Disorders = disorders,
                Address = entity.Address,
                State = Helpers.NormalizeState(entity.State),
                City = Helpers.NormalizeCity(entity.City),
                SchoolName = entity.School?.Name ?? "",
                SchoolCity = Helpers.NormalizeCity(entity.School?.City ?? ""),
                SchoolState = Helpers.NormalizeState(entity.School?.State ?? ""),
                NameOfPersonResponsible = entity.NameOfPersonResponsible,
            };
        }

        public static StudentDocumentResponse ToDocumentResponse(
            BaseDocument entity
        ) => ToDocumentResponse(entity, null, null, isReadyToSign: true);

        public static StudentDocumentResponse ToDocumentResponse(
            BaseDocument entity,
            string? currentUserId,
            IList<string>? roles,
            bool isReadyToSign = true
        )
        {
            var docType =
                entity is RegularTeacherEvaluationDocument ? "RegularTeacherEvaluationDocument" :
                entity is RegularTeacherQuestionnaire ? "RegularTeacherQuestionnaire" :
                entity is RegularTeacherScreening ? "RegularTeacherScreening" :
                entity is PsychopedagogueReport ? "PsychopedagogueReport" :
                entity is PsychologistReport ? "PsychologistReport" :
                entity is SocialWorkerReport ? "SocialWorkerReport" :
                entity is Report ? "Report" :
                entity is PEI ? "PEI" :
                entity is PAEE ? "PAEE" :
                entity is PortageGuide ? "PortageGuide" :
                entity is PsychologistQuestionnaire ? "PsychologistQuestionnaire" :
                entity is PsychopedagogueQuestionnaire ? "PsychopedagogueQuestionnaire" :
                entity is CARSQuestionnaire ? "CARSQuestionnaire" :
                entity is MCHATQuestionnaire ? "MCHATQuestionnaire" :
                entity is CognitiveAssessment ? "CognitiveAssessment" :
                entity is SnapIVQuestionnaire ? "SnapIVQuestionnaire" :
                entity is AdaptiveBehaviorScaleDI ? "AdaptiveBehaviorScaleDI" :
                "BaseDocument";

            var response = new StudentDocumentResponse
            {
                ID = entity.ID,
                CreatedAt = entity.CreatedAt,
                UpdatedAt = entity.UpdatedAt,
                UnifiedAt = entity.UnifiedAt,
                DocumentType = docType,
            };

            bool isTeacherOrAdmin = roles?.Any(r =>
                r.Equals("Teacher", StringComparison.OrdinalIgnoreCase) ||
                r.Equals("Admin", StringComparison.OrdinalIgnoreCase)) ?? false;

            if (entity is PEI pei)
            {
                response.IsSignable = true;
                response.DocumentStatus = pei.DocumentStatus.GetDisplayName();
                response.IsSigned = pei.TeacherSign || pei.DocumentStatus == Status.Complete;
                response.IsSignedByCurrentUser = pei.TeacherSign && string.Equals(pei.UserID, currentUserId, StringComparison.OrdinalIgnoreCase);
                response.SignUrl = pei.SignUrl ?? "";
                response.DocumentToken = pei.DocumentToken;
                response.SignedAt = pei.SignedAt;
                response.CanCurrentUserSign =
                    !response.IsSigned &&
                    isReadyToSign &&
                    !string.IsNullOrWhiteSpace(pei.SignUrl) &&
                    !string.IsNullOrEmpty(currentUserId) &&
                    string.Equals(pei.UserID, currentUserId, StringComparison.OrdinalIgnoreCase) &&
                    isTeacherOrAdmin;
            }
            else if (entity is PAEE paee)
            {
                response.IsSignable = true;
                response.DocumentStatus = paee.DocumentStatus.GetDisplayName();
                response.IsSigned = paee.TeacherSign || paee.DocumentStatus == Status.Complete;
                response.IsSignedByCurrentUser = paee.TeacherSign && string.Equals(paee.UserID, currentUserId, StringComparison.OrdinalIgnoreCase);
                response.SignUrl = paee.SignUrl ?? "";
                response.DocumentToken = paee.DocumentToken;
                response.SignedAt = paee.SignedAt;
                response.CanCurrentUserSign =
                    !response.IsSigned &&
                    isReadyToSign &&
                    !string.IsNullOrWhiteSpace(paee.SignUrl) &&
                    !string.IsNullOrEmpty(currentUserId) &&
                    string.Equals(paee.UserID, currentUserId, StringComparison.OrdinalIgnoreCase) &&
                    isTeacherOrAdmin;
            }
            else if (entity is RegularTeacherEvaluationDocument eval)
            {
                response.IsSignable = true;
                response.DocumentStatus = eval.DocumentStatus.GetDisplayName();
                response.IsSigned = eval.TeacherSign || eval.DocumentStatus == Status.Complete;
                response.IsSignedByCurrentUser = eval.TeacherSign && string.Equals(eval.UserID, currentUserId, StringComparison.OrdinalIgnoreCase);
                response.SignUrl = eval.SignUrl ?? "";
                response.DocumentToken = eval.DocumentToken;
                response.SignedAt = eval.SignedAt;
                response.CanCurrentUserSign =
                    !response.IsSigned &&
                    isReadyToSign &&
                    !string.IsNullOrWhiteSpace(eval.SignUrl) &&
                    !string.IsNullOrEmpty(currentUserId) &&
                    string.Equals(eval.UserID, currentUserId, StringComparison.OrdinalIgnoreCase) &&
                    isTeacherOrAdmin;
            }
            else if (entity is Report report)
            {
                response.IsSignable = true;
                response.DocumentStatus = report.DocumentStatus.GetDisplayName();
                response.DocumentToken = report.DocumentToken;
                response.IsSigned =
                    report.DocumentStatus == Status.Complete ||
                    report.SignatureBlocked ||
                    (report.PsychologistSign && report.PsychopedagogueSign && report.SocialWorkerSign);

                bool isPsychologist = roles?.Any(r => r.Equals("Psychologist", StringComparison.OrdinalIgnoreCase)) ?? false;
                bool isPsychopedagogue = roles?.Any(r => r.Equals("Psychopedagogue", StringComparison.OrdinalIgnoreCase)) ?? false;
                bool isSocialWork = roles?.Any(r => r.Equals("SocialWork", StringComparison.OrdinalIgnoreCase)) ?? false;

                if (isPsychologist)
                {
                    response.IsSignedByCurrentUser = report.PsychologistSign;
                    response.SignUrl = report.PsychologistSignUrl ?? "";
                    response.SignedAt = report.PsychologistSignedAt;
                }
                else if (isPsychopedagogue)
                {
                    response.IsSignedByCurrentUser = report.PsychopedagogueSign;
                    response.SignUrl = report.PsychopedagogueSignUrl ?? "";
                    response.SignedAt = report.PsychopedagogueSignedAt;
                }
                else if (isSocialWork)
                {
                    response.IsSignedByCurrentUser = report.SocialWorkerSign;
                    response.SignUrl = report.SocialWorkerSignUrl ?? "";
                    response.SignedAt = report.SocialWorkerSignedAt;
                }

                response.CanCurrentUserSign =
                    !response.IsSigned &&
                    !response.IsSignedByCurrentUser &&
                    !report.SignatureBlocked &&
                    report.ReportStatus == Status.Complete &&
                    !string.IsNullOrWhiteSpace(response.SignUrl);
            }

            return response;
        }

        public static void UpdateEntity(
            Student entity,
            StudentUpdateRequest model,
            School? school
        )
        {
            entity.FullName = model.FullName;
            entity.Sex = Helpers.GetEnumValueFromDisplayName<Sex>(model.Sex);
            entity.DateOfBirth = model.DateOfBirth;
            entity.Address = model.Address;
            entity.State = Helpers.NormalizeState(model.State ?? string.Empty);
            entity.City = Helpers.NormalizeCity(model.City ?? string.Empty);
            entity.School = school;
            entity.SchoolID = school?.ID;
            entity.NameOfPersonResponsible = model.NameOfPersonResponsible;
            entity.MaritalStatusParents = Helpers.GetEnumValueFromDisplayName<MaritalStatus>(model.MaritalStatusParents);
            entity.SkinColor = Helpers.GetEnumValueFromDisplayName<SkinColor>(model.SkinColor);
            entity.Serie = Helpers.GetEnumValueFromDisplayName<Serie>(model.Serie);
            entity.SUSCard = string.IsNullOrWhiteSpace(model.SUSCard) ? null : model.SUSCard.Trim();
            entity.RG = string.IsNullOrWhiteSpace(model.RG) ? null : model.RG.Trim();
            entity.CPF = string.IsNullOrWhiteSpace(model.CPF) ? null : model.CPF.Trim();
            if (model.TypeOfDisability != null)
            {
                var parsedDisabilities = ParseDisabilities(model.TypeOfDisability);
                entity.Disabilities = parsedDisabilities
                    .Select(d => new Student_TypeOfDisability { StudentID = entity.ID, Disability = d })
                    .ToList();
                entity.RegistrationType = parsedDisabilities.Count > 0 ? "AEE" : "Geral";
            }
            if (model.TypeOfDisorder != null)
            {
                var parsedDisorders = ParseDisorders(model.TypeOfDisorder);
                entity.Disorders = parsedDisorders
                    .Select(d => new Student_TypeOfDisorder { StudentID = entity.ID, Disorder = d })
                    .ToList();
            }
            entity.UpdatedAt = DateTime.UtcNow;
        }
    }
}
