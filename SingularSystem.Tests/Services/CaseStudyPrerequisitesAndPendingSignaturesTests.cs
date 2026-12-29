using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs;
using SingularSystem.Interfaces;
using SingularSystem.Mappers;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Services;

public class CaseStudyPrerequisitesAndPendingSignaturesTests
{
    private sealed class FakeSignatureService : ISignatureService
    {
        public Task<bool> CreateDoc(Guid idDoc, string type) => Task.FromResult(false);
        public Task<bool> DeleteDoc(Guid idDoc, string type) => Task.FromResult(true);
        public Task<SignatureDocumentDetails?> GetDocumentDetails(string documentToken, bool bypassCooldown = false) => Task.FromResult<SignatureDocumentDetails?>(null);
        public Task<bool> SyncDocument(string documentToken, bool bypassCooldown = false) => Task.FromResult(false);
        public Task SyncPendingDocuments() => Task.CompletedTask;
    }

    private sealed class FakeSignedMediaResolver : ISignedMediaResolver
    {
        public bool IsZapSignUrl(string? signedFile) => false;
        public bool IsOwnS3Reference(string? signedFile) => false;
        public string GeneratePreSignedUrl(string s3ObjectKey, double durationMinutes = 60) => string.Empty;
    }

    private sealed class FakeUserStore : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct) => Task.CompletedTask;
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(IdentityResult.Success);
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) => Task.FromResult<ApplicationUser?>(null);
    }

    private sealed class FakeUserManager(ApplicationUser user, IList<string> roles)
        : UserManager<ApplicationUser>(new FakeUserStore(), null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public override Task<ApplicationUser?> FindByIdAsync(string userId) =>
            Task.FromResult<ApplicationUser?>(userId == user.Id ? user : null);
        public override Task<IList<string>> GetRolesAsync(ApplicationUser u) =>
            Task.FromResult(roles);
    }

    private sealed class FakeTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;
        public bool IsPrivatePlan => true;
        public PlanSubscription? Subscription => null;
    }

    private static RegularTeacherQuestionnaire CompleteQuestionnaire(Guid studentId) => new()
    {
        ID = Guid.NewGuid(),
        StudentID = studentId,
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
        BehaviorObservations = "",
        DevelopmentObservations = "",
    };

    private static RegularTeacherScreening CompleteScreening(Guid studentId) => new()
    {
        ID = Guid.NewGuid(),
        StudentID = studentId,
        LimitedVocabulary = Evaluation.Yes,
        ChildlikeSpeech = Evaluation.Yes,
        DifficultyFollowingCommands = Evaluation.Yes,
        DelayedResponse = Evaluation.Yes,
        AvoidsTalking = Evaluation.Yes,
        DifficultyCopying = Evaluation.Yes,
        ExcessiveSpellingErrors = Evaluation.Yes,
        WritingIssues = Evaluation.Yes,
        PhoneticAssociationDifficulty = Evaluation.Yes,
        WritingLevel = WritingLevel.Syllabic,
        RecognizesLettersOrWords = Evaluation.Yes,
        ReadingFluencyIssues = Evaluation.Yes,
        AnswersReadingQuestions = Evaluation.Yes,
        AvoidsReading = Evaluation.Yes,
        NumberRecognitionIssues = Evaluation.Yes,
        ComparisonConceptDifficulty = Evaluation.Yes,
        BasicOperationDifficulty = Evaluation.Yes,
        TimeSpaceConceptDifficulty = Evaluation.Yes,
        DifficultyOrganizingMaterials = Evaluation.Yes,
        NeedsHelpWithBasicActivities = Evaluation.Yes,
        DifficultyWithRoutines = Evaluation.Yes,
        DoesNotInitiateTasks = Evaluation.Yes,
        ImmatureBehavior = Evaluation.Yes,
        PrefersYoungerChildren = Evaluation.Yes,
        BelowAgeLevelPerformance = Evaluation.Yes,
        EarlyChildhoodSkillLevel = Evaluation.Yes,
        ForgetsContent = Evaluation.Yes,
        AttentionDifficulty = Evaluation.Yes,
        EasilyDistracted = Evaluation.Yes,
        NeedsRepeatedExplanations = Evaluation.Yes,
        FriendshipDifficulty = Evaluation.Yes,
        EasilyFrustrated = Evaluation.Yes,
        LowSelfEsteem = Evaluation.Yes,
        DependsOnAdults = Evaluation.Yes,
        LowAcademicHistory = Evaluation.Yes,
        NoProgressWithSupport = Evaluation.Yes,
        PreviousReportsIndicateImpairment = Evaluation.Yes,
        CurricularAdaptations = Evaluation.Yes,
    };

    [Fact]
    public void FromStudent_PopulatesPrerequisiteFlagsAccurately()
    {
        var student = new Student { ID = Guid.NewGuid(), FullName = "Aluno X" };
        var q = CompleteQuestionnaire(student.ID);
        var s = new RegularTeacherScreening { ID = Guid.NewGuid(), StudentID = student.ID };

        var resp = RegularTeacherEvaluationDocumentMapper.FromStudent(student, "Incompleto", q, s);

        Assert.Equal(Guid.Empty, resp.ID);
        Assert.True(resp.HasQuestionnaire);
        Assert.Equal(q.ID, resp.QuestionnaireId);
        Assert.True(resp.IsQuestionnaireComplete);
        Assert.True(resp.HasScreening);
        Assert.Equal(s.ID, resp.ScreeningId);
        Assert.False(resp.IsScreeningComplete);
    }

    [Fact]
    public void StudentMapper_ToDocumentResponse_ComputesSigningFlags()
    {
        var pei = new PEI
        {
            ID = Guid.NewGuid(),
            UserID = "teacher-1",
            SignUrl = "https://sign.example/1",
            TeacherSign = false,
            DocumentStatus = Status.Pending
        };

        var canSign = StudentMapper.ToDocumentResponse(pei, "teacher-1", new[] { "Teacher" }, isReadyToSign: true);
        Assert.True(canSign.IsSignable);
        Assert.False(canSign.IsSigned);
        Assert.True(canSign.CanCurrentUserSign);

        var blocked = StudentMapper.ToDocumentResponse(pei, "teacher-1", new[] { "Teacher" }, isReadyToSign: false);
        Assert.False(blocked.CanCurrentUserSign);

        var portage = new PortageGuide { ID = Guid.NewGuid() };
        var support = StudentMapper.ToDocumentResponse(portage, "teacher-1", new[] { "Teacher" });
        Assert.False(support.IsSignable);
        Assert.False(support.CanCurrentUserSign);
    }

    [Fact]
    public async Task GetPendingSignatures_IncludesOldUnsignedAndExcludesIncompleteOrEmpty()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PendingSig_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var user = new ApplicationUser { Id = "t-user", UserName = "t@test.com", FullName = "Profa", TenantId = "ten-1" };
        var student = new Student { ID = Guid.NewGuid(), FullName = "Aluno Pendente", City = "São Paulo", State = "SP", TenantId = "ten-1", IsActive = true };

        var validPei = new PEI
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            UserID = user.Id,
            TenantId = "ten-1",
            CreatedAt = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc),
            SignUrl = "https://sign.example/pei",
            TeacherSign = false,
            Subjects = new List<PEI_Subject> { new() { Subject = Subject.Portuguese } }
        };

        var emptyPei = new PEI
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            UserID = user.Id,
            TenantId = "ten-1",
            SignUrl = "https://sign.example/empty",
            TeacherSign = false
        };

        var incompleteQ = new RegularTeacherQuestionnaire
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            ClassroomDevelopment = "",
            ClassroomBehavior = "",
            MainDifficulties = "",
            LearningCharacteristics = "",
            ReadingAndWritingDescription = "",
            LogicalMathematicalReasoningDescription = "",
            CompletesSchoolActivities = "",
            CompletesHomework = "",
            ReactionToFrustration = "",
            InappropriateBehaviorDescription = "",
            DifficultyWorkingInGroup = "",
            DifficultyOrganizingTasks = "",
            PeerAcceptance = "",
            BehaviorObservations = "",
            DevelopmentObservations = "",
            DevelopmentLevel = StudentDevelopmentComparison.None
        };
        var incompleteS = new RegularTeacherScreening { ID = Guid.NewGuid(), StudentID = student.ID };
        var incompleteEval = new RegularTeacherEvaluationDocument
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            UserID = user.Id,
            TenantId = "ten-1",
            RegularTeacherQuestionnaireID = incompleteQ.ID,
            RegularTeacherQuestionnaire = incompleteQ,
            RegularTeacherScreeningID = incompleteS.ID,
            RegularTeacherScreening = incompleteS,
            SignUrl = "https://sign.example/eval-inc",
            TeacherSign = false
        };

        var compQ = CompleteQuestionnaire(student.ID);
        var compS = CompleteScreening(student.ID);
        var completeEval = new RegularTeacherEvaluationDocument
        {
            ID = Guid.NewGuid(),
            StudentID = student.ID,
            UserID = user.Id,
            TenantId = "ten-1",
            RegularTeacherQuestionnaireID = compQ.ID,
            RegularTeacherQuestionnaire = compQ,
            RegularTeacherScreeningID = compS.ID,
            RegularTeacherScreening = compS,
            SignUrl = "https://sign.example/eval-ok",
            TeacherSign = false
        };

        db.Users.Add(user);
        db.Students.Add(student);
        db.PEIs.AddRange(validPei, emptyPei);
        db.RegularTeacherEvaluationDocuments.AddRange(incompleteEval, completeEval);
        await db.SaveChangesAsync();

        var sp = new ServiceCollection()
            .AddSingleton<UserManager<ApplicationUser>>(new FakeUserManager(user, new List<string> { "Teacher" }))
            .AddSingleton<ITenantContext>(new FakeTenantContext("ten-1"))
            .BuildServiceProvider();

        var controller = new DocumentsSignatureController(
            new FakeSignatureService(),
            new FakeSignedMediaResolver(),
            db,
            NullLogger<DocumentsSignatureController>.Instance);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = sp,
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Id),
                    new Claim(ClaimTypes.Role, "Teacher")
                }, "TestAuth"))
            }
        };

        var result = await controller.GetPendingSignatures();
        var ok = Assert.IsType<OkObjectResult>(result);
        var data = ok.Value!.GetType().GetProperty("Data")?.GetValue(ok.Value);
        Assert.NotNull(data);
        var total = (int)data!.GetType().GetProperty("TotalPending")!.GetValue(data)!;
        Assert.Equal(2, total);
    }
}
