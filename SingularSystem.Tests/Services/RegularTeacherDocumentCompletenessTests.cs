using SingularSystem.DTOs.RegularTeachers.NeuropsychopedagogicalQuestionnaires;
using SingularSystem.DTOs.RegularTeachers.RegularTeacherScreenings;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Services;

public class RegularTeacherDocumentCompletenessTests
{
    [Fact]
    public void Questionnaire_EmptyRequest_ReturnsAll14MissingFields()
    {
        var request = new RegularTeacherQuestionnaireRequest();
        var missing = RegularTeacherDocumentCompleteness.GetMissingQuestionnaireFields(request);
        Assert.Equal(14, missing.Count);
    }

    [Fact]
    public void Questionnaire_CompleteRequest_ReturnsNoMissingFields()
    {
        var request = new RegularTeacherQuestionnaireRequest
        {
            ClassroomDevelopment = "Ok",
            ClassroomBehavior = "Ok",
            MainDifficulties = "Ok",
            LearningCharacteristics = "Ok",
            ReadingAndWritingDescription = "Ok",
            LogicalMathematicalReasoningDescription = "Ok",
            CompletesSchoolActivities = "Ok",
            CompletesHomework = "Ok",
            ReactionToFrustration = "Ok",
            InappropriateBehaviorDescription = "Ok",
            DifficultyWorkingInGroup = "Ok",
            DifficultyOrganizingTasks = "Ok",
            PeerAcceptance = "Ok",
            DevelopmentLevel = "Na Média",
        };

        var missing = RegularTeacherDocumentCompleteness.GetMissingQuestionnaireFields(request);
        Assert.Empty(missing);
    }

    [Fact]
    public void Screening_EmptyRequest_ReturnsAll38MissingFields()
    {
        var request = new RegularTeacherScreeningRequest();
        var missing = RegularTeacherDocumentCompleteness.GetMissingScreeningFields(request);
        Assert.Equal(38, missing.Count);
    }

    [Fact]
    public void CaseStudy_EmptyOrPartial_IsNotComplete()
    {
        var doc = new RegularTeacherEvaluationDocument
        {
            RegularTeacherQuestionnaire = new RegularTeacherQuestionnaire(),
            RegularTeacherScreening = new RegularTeacherScreening(),
        };

        Assert.False(RegularTeacherDocumentCompleteness.IsCaseStudyComplete(doc));
        Assert.False(RegularTeacherDocumentCompleteness.IsCaseStudyComplete(null));
    }

    [Fact]
    public void CaseStudy_FullyFilled_IsComplete()
    {
        var doc = new RegularTeacherEvaluationDocument
        {
            RegularTeacherQuestionnaire = new RegularTeacherQuestionnaire
            {
                ClassroomDevelopment = "Ok",
                ClassroomBehavior = "Ok",
                MainDifficulties = "Ok",
                LearningCharacteristics = "Ok",
                ReadingAndWritingDescription = "Ok",
                LogicalMathematicalReasoningDescription = "Ok",
                CompletesSchoolActivities = "Ok",
                CompletesHomework = "Ok",
                ReactionToFrustration = "Ok",
                InappropriateBehaviorDescription = "Ok",
                DifficultyWorkingInGroup = "Ok",
                DifficultyOrganizingTasks = "Ok",
                PeerAcceptance = "Ok",
                DevelopmentLevel = StudentDevelopmentComparison.Average,
            },
            RegularTeacherScreening = new RegularTeacherScreening
            {
                LimitedVocabulary = Evaluation.Yes,
                ChildlikeSpeech = Evaluation.Not,
                DifficultyFollowingCommands = Evaluation.Not,
                DelayedResponse = Evaluation.Not,
                AvoidsTalking = Evaluation.Not,
                DifficultyCopying = Evaluation.Not,
                ExcessiveSpellingErrors = Evaluation.Not,
                WritingIssues = Evaluation.Not,
                PhoneticAssociationDifficulty = Evaluation.Not,
                WritingLevel = WritingLevel.Alphabetical,
                RecognizesLettersOrWords = Evaluation.Yes,
                ReadingFluencyIssues = Evaluation.Not,
                AnswersReadingQuestions = Evaluation.Yes,
                AvoidsReading = Evaluation.Not,
                NumberRecognitionIssues = Evaluation.Not,
                ComparisonConceptDifficulty = Evaluation.Not,
                BasicOperationDifficulty = Evaluation.Not,
                TimeSpaceConceptDifficulty = Evaluation.Not,
                DifficultyOrganizingMaterials = Evaluation.Not,
                NeedsHelpWithBasicActivities = Evaluation.Not,
                DifficultyWithRoutines = Evaluation.Not,
                DoesNotInitiateTasks = Evaluation.Not,
                ImmatureBehavior = Evaluation.Not,
                PrefersYoungerChildren = Evaluation.Not,
                BelowAgeLevelPerformance = Evaluation.Not,
                EarlyChildhoodSkillLevel = Evaluation.Not,
                ForgetsContent = Evaluation.Not,
                AttentionDifficulty = Evaluation.Not,
                EasilyDistracted = Evaluation.Not,
                NeedsRepeatedExplanations = Evaluation.Not,
                FriendshipDifficulty = Evaluation.Not,
                EasilyFrustrated = Evaluation.Not,
                LowSelfEsteem = Evaluation.Not,
                DependsOnAdults = Evaluation.Not,
                LowAcademicHistory = Evaluation.Not,
                NoProgressWithSupport = Evaluation.Not,
                PreviousReportsIndicateImpairment = Evaluation.Not,
                CurricularAdaptations = Evaluation.Not,
            },
        };

        Assert.True(RegularTeacherDocumentCompleteness.IsCaseStudyComplete(doc));
    }
}
