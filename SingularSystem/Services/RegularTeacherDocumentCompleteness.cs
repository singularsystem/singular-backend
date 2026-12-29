using SingularSystem.DTOs.RegularTeachers.NeuropsychopedagogicalQuestionnaires;
using SingularSystem.DTOs.RegularTeachers.RegularTeacherScreenings;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;

namespace SingularSystem.Services
{
    public sealed class IncompleteDocumentException : InvalidOperationException
    {
        public IncompleteDocumentException(string message) : base(message) { }
    }

    public static class RegularTeacherDocumentCompleteness
    {
        public static List<string> GetMissingQuestionnaireFields(RegularTeacherQuestionnaireRequest? model)
        {
            if (model == null) return new List<string> { "Questionário" };
            return GetMissingQuestionnaireFieldsCore(
                model.ClassroomDevelopment,
                model.ClassroomBehavior,
                model.MainDifficulties,
                model.LearningCharacteristics,
                model.ReadingAndWritingDescription,
                model.LogicalMathematicalReasoningDescription,
                model.CompletesSchoolActivities,
                model.CompletesHomework,
                model.ReactionToFrustration,
                model.InappropriateBehaviorDescription,
                model.DifficultyWorkingInGroup,
                model.DifficultyOrganizingTasks,
                model.PeerAcceptance,
                model.DevelopmentLevel);
        }

        public static List<string> GetMissingQuestionnaireFields(RegularTeacherQuestionnaireUpdateRequest? model)
        {
            if (model == null) return new List<string> { "Questionário" };
            return GetMissingQuestionnaireFieldsCore(
                model.ClassroomDevelopment,
                model.ClassroomBehavior,
                model.MainDifficulties,
                model.LearningCharacteristics,
                model.ReadingAndWritingDescription,
                model.LogicalMathematicalReasoningDescription,
                model.CompletesSchoolActivities,
                model.CompletesHomework,
                model.ReactionToFrustration,
                model.InappropriateBehaviorDescription,
                model.DifficultyWorkingInGroup,
                model.DifficultyOrganizingTasks,
                model.PeerAcceptance,
                model.DevelopmentLevel);
        }

        private static List<string> GetMissingQuestionnaireFieldsCore(
            string? classroomDevelopment,
            string? classroomBehavior,
            string? mainDifficulties,
            string? learningCharacteristics,
            string? readingAndWritingDescription,
            string? logicalMathematicalReasoningDescription,
            string? completesSchoolActivities,
            string? completesHomework,
            string? reactionToFrustration,
            string? inappropriateBehaviorDescription,
            string? difficultyWorkingInGroup,
            string? difficultyOrganizingTasks,
            string? peerAcceptance,
            string? developmentLevel)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(classroomDevelopment)) missing.Add("Desenvolvimento em sala de aula");
            if (string.IsNullOrWhiteSpace(classroomBehavior)) missing.Add("Comportamento em sala de aula");
            if (string.IsNullOrWhiteSpace(mainDifficulties)) missing.Add("Principais dificuldades");
            if (string.IsNullOrWhiteSpace(learningCharacteristics)) missing.Add("Características de aprendizagem");
            if (string.IsNullOrWhiteSpace(readingAndWritingDescription)) missing.Add("Leitura e escrita");
            if (string.IsNullOrWhiteSpace(logicalMathematicalReasoningDescription)) missing.Add("Raciocínio lógico-matemático");
            if (string.IsNullOrWhiteSpace(completesSchoolActivities)) missing.Add("Atividades escolares");
            if (string.IsNullOrWhiteSpace(completesHomework)) missing.Add("Atividades de casa");
            if (string.IsNullOrWhiteSpace(reactionToFrustration)) missing.Add("Reação quando contrariado");
            if (string.IsNullOrWhiteSpace(inappropriateBehaviorDescription)) missing.Add("Comportamento inconveniente");
            if (string.IsNullOrWhiteSpace(difficultyWorkingInGroup)) missing.Add("Trabalho em grupo");
            if (string.IsNullOrWhiteSpace(difficultyOrganizingTasks)) missing.Add("Organização de tarefas");
            if (string.IsNullOrWhiteSpace(peerAcceptance)) missing.Add("Aceitação pelos colegas");

            var devEnum = string.IsNullOrWhiteSpace(developmentLevel)
                ? StudentDevelopmentComparison.None
                : Helpers.GetEnumValueFromDisplayName<StudentDevelopmentComparison>(developmentLevel);
            if (devEnum == StudentDevelopmentComparison.None)
                missing.Add("Comparação com a turma");

            return missing;
        }

        public static bool IsQuestionnaireComplete(RegularTeacherQuestionnaire? entity)
        {
            if (entity == null) return false;
            return !string.IsNullOrWhiteSpace(entity.ClassroomDevelopment)
                && !string.IsNullOrWhiteSpace(entity.ClassroomBehavior)
                && !string.IsNullOrWhiteSpace(entity.MainDifficulties)
                && !string.IsNullOrWhiteSpace(entity.LearningCharacteristics)
                && !string.IsNullOrWhiteSpace(entity.ReadingAndWritingDescription)
                && !string.IsNullOrWhiteSpace(entity.LogicalMathematicalReasoningDescription)
                && !string.IsNullOrWhiteSpace(entity.CompletesSchoolActivities)
                && !string.IsNullOrWhiteSpace(entity.CompletesHomework)
                && !string.IsNullOrWhiteSpace(entity.ReactionToFrustration)
                && !string.IsNullOrWhiteSpace(entity.InappropriateBehaviorDescription)
                && !string.IsNullOrWhiteSpace(entity.DifficultyWorkingInGroup)
                && !string.IsNullOrWhiteSpace(entity.DifficultyOrganizingTasks)
                && !string.IsNullOrWhiteSpace(entity.PeerAcceptance)
                && entity.DevelopmentLevel != StudentDevelopmentComparison.None;
        }

        public static List<string> GetMissingScreeningFields(RegularTeacherScreeningRequest? model)
        {
            if (model == null) return new List<string> { "Triagem" };
            return GetMissingScreeningFieldsCore(
                ("Vocabulário limitado", model.LimitedVocabulary),
                ("Fala infantilizada", model.ChildlikeSpeech),
                ("Dificuldade em seguir comandos", model.DifficultyFollowingCommands),
                ("Resposta atrasada", model.DelayedResponse),
                ("Evita falar", model.AvoidsTalking),
                ("Dificuldade para copiar", model.DifficultyCopying),
                ("Erros excessivos de ortografia", model.ExcessiveSpellingErrors),
                ("Problemas de escrita", model.WritingIssues),
                ("Associação fonética", model.PhoneticAssociationDifficulty),
                ("Reconhece letras ou palavras", model.RecognizesLettersOrWords),
                ("Fluência de leitura", model.ReadingFluencyIssues),
                ("Responde perguntas sobre leitura", model.AnswersReadingQuestions),
                ("Evita ler", model.AvoidsReading),
                ("Reconhecimento de números", model.NumberRecognitionIssues),
                ("Conceitos de comparação", model.ComparisonConceptDifficulty),
                ("Operações básicas", model.BasicOperationDifficulty),
                ("Noções de tempo e espaço", model.TimeSpaceConceptDifficulty),
                ("Organização de materiais", model.DifficultyOrganizingMaterials),
                ("Ajuda em atividades básicas", model.NeedsHelpWithBasicActivities),
                ("Dificuldade com rotinas", model.DifficultyWithRoutines),
                ("Não inicia tarefas", model.DoesNotInitiateTasks),
                ("Comportamento imaturo", model.ImmatureBehavior),
                ("Prefere crianças mais novas", model.PrefersYoungerChildren),
                ("Desempenho abaixo da idade", model.BelowAgeLevelPerformance),
                ("Habilidades de educação infantil", model.EarlyChildhoodSkillLevel),
                ("Esquece conteúdos", model.ForgetsContent),
                ("Dificuldade de atenção", model.AttentionDifficulty),
                ("Facilmente distraído", model.EasilyDistracted),
                ("Precisa de explicações repetidas", model.NeedsRepeatedExplanations),
                ("Dificuldade em fazer amizades", model.FriendshipDifficulty),
                ("Facilmente frustrado", model.EasilyFrustrated),
                ("Baixa autoestima", model.LowSelfEsteem),
                ("Depende de adultos", model.DependsOnAdults),
                ("Histórico escolar baixo", model.LowAcademicHistory),
                ("Sem progresso com apoio", model.NoProgressWithSupport),
                ("Laudos anteriores indicam prejuízo", model.PreviousReportsIndicateImpairment),
                ("Adaptações curriculares", model.CurricularAdaptations),
                ("Nível de escrita", model.WritingLevel));
        }

        public static List<string> GetMissingScreeningFields(RegularTeacherScreeningUpdateRequest? model)
        {
            if (model == null) return new List<string> { "Triagem" };
            return GetMissingScreeningFieldsCore(
                ("Vocabulário limitado", model.LimitedVocabulary),
                ("Fala infantilizada", model.ChildlikeSpeech),
                ("Dificuldade em seguir comandos", model.DifficultyFollowingCommands),
                ("Resposta atrasada", model.DelayedResponse),
                ("Evita falar", model.AvoidsTalking),
                ("Dificuldade para copiar", model.DifficultyCopying),
                ("Erros excessivos de ortografia", model.ExcessiveSpellingErrors),
                ("Problemas de escrita", model.WritingIssues),
                ("Associação fonética", model.PhoneticAssociationDifficulty),
                ("Reconhece letras ou palavras", model.RecognizesLettersOrWords),
                ("Fluência de leitura", model.ReadingFluencyIssues),
                ("Responde perguntas sobre leitura", model.AnswersReadingQuestions),
                ("Evita ler", model.AvoidsReading),
                ("Reconhecimento de números", model.NumberRecognitionIssues),
                ("Conceitos de comparação", model.ComparisonConceptDifficulty),
                ("Operações básicas", model.BasicOperationDifficulty),
                ("Noções de tempo e espaço", model.TimeSpaceConceptDifficulty),
                ("Organização de materiais", model.DifficultyOrganizingMaterials),
                ("Ajuda em atividades básicas", model.NeedsHelpWithBasicActivities),
                ("Dificuldade com rotinas", model.DifficultyWithRoutines),
                ("Não inicia tarefas", model.DoesNotInitiateTasks),
                ("Comportamento imaturo", model.ImmatureBehavior),
                ("Prefere crianças mais novas", model.PrefersYoungerChildren),
                ("Desempenho abaixo da idade", model.BelowAgeLevelPerformance),
                ("Habilidades de educação infantil", model.EarlyChildhoodSkillLevel),
                ("Esquece conteúdos", model.ForgetsContent),
                ("Dificuldade de atenção", model.AttentionDifficulty),
                ("Facilmente distraído", model.EasilyDistracted),
                ("Precisa de explicações repetidas", model.NeedsRepeatedExplanations),
                ("Dificuldade em fazer amizades", model.FriendshipDifficulty),
                ("Facilmente frustrado", model.EasilyFrustrated),
                ("Baixa autoestima", model.LowSelfEsteem),
                ("Depende de adultos", model.DependsOnAdults),
                ("Histórico escolar baixo", model.LowAcademicHistory),
                ("Sem progresso com apoio", model.NoProgressWithSupport),
                ("Laudos anteriores indicam prejuízo", model.PreviousReportsIndicateImpairment),
                ("Adaptações curriculares", model.CurricularAdaptations),
                ("Nível de escrita", model.WritingLevel));
        }

        private static List<string> GetMissingScreeningFieldsCore(params (string Label, string? Value)[] items)
        {
            var missing = new List<string>();
            for (var i = 0; i < items.Length; i++)
            {
                var (label, value) = items[i];
                if (string.IsNullOrWhiteSpace(value))
                {
                    missing.Add(label);
                    continue;
                }

                if (label == "Nível de escrita")
                {
                    if (Helpers.GetEnumValueFromDisplayName<WritingLevel>(value) == WritingLevel.None)
                        missing.Add(label);
                }
                else
                {
                    if (Helpers.GetEnumValueFromDisplayName<Evaluation>(value) == Evaluation.None)
                        missing.Add(label);
                }
            }

            return missing;
        }

        public static bool IsScreeningComplete(RegularTeacherScreening? entity)
        {
            if (entity == null) return false;
            return entity.LimitedVocabulary != Evaluation.None
                && entity.ChildlikeSpeech != Evaluation.None
                && entity.DifficultyFollowingCommands != Evaluation.None
                && entity.DelayedResponse != Evaluation.None
                && entity.AvoidsTalking != Evaluation.None
                && entity.DifficultyCopying != Evaluation.None
                && entity.ExcessiveSpellingErrors != Evaluation.None
                && entity.WritingIssues != Evaluation.None
                && entity.PhoneticAssociationDifficulty != Evaluation.None
                && entity.WritingLevel != WritingLevel.None
                && entity.RecognizesLettersOrWords != Evaluation.None
                && entity.ReadingFluencyIssues != Evaluation.None
                && entity.AnswersReadingQuestions != Evaluation.None
                && entity.AvoidsReading != Evaluation.None
                && entity.NumberRecognitionIssues != Evaluation.None
                && entity.ComparisonConceptDifficulty != Evaluation.None
                && entity.BasicOperationDifficulty != Evaluation.None
                && entity.TimeSpaceConceptDifficulty != Evaluation.None
                && entity.DifficultyOrganizingMaterials != Evaluation.None
                && entity.NeedsHelpWithBasicActivities != Evaluation.None
                && entity.DifficultyWithRoutines != Evaluation.None
                && entity.DoesNotInitiateTasks != Evaluation.None
                && entity.ImmatureBehavior != Evaluation.None
                && entity.PrefersYoungerChildren != Evaluation.None
                && entity.BelowAgeLevelPerformance != Evaluation.None
                && entity.EarlyChildhoodSkillLevel != Evaluation.None
                && entity.ForgetsContent != Evaluation.None
                && entity.AttentionDifficulty != Evaluation.None
                && entity.EasilyDistracted != Evaluation.None
                && entity.NeedsRepeatedExplanations != Evaluation.None
                && entity.FriendshipDifficulty != Evaluation.None
                && entity.EasilyFrustrated != Evaluation.None
                && entity.LowSelfEsteem != Evaluation.None
                && entity.DependsOnAdults != Evaluation.None
                && entity.LowAcademicHistory != Evaluation.None
                && entity.NoProgressWithSupport != Evaluation.None
                && entity.PreviousReportsIndicateImpairment != Evaluation.None
                && entity.CurricularAdaptations != Evaluation.None;
        }

        public static bool IsCaseStudyComplete(RegularTeacherEvaluationDocument? doc)
        {
            if (doc == null) return false;
            return IsQuestionnaireComplete(doc.RegularTeacherQuestionnaire)
                && IsScreeningComplete(doc.RegularTeacherScreening);
        }
    }
}
