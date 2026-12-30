using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Domain.Tenancy;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services.TrialQuota;
using SingularSystem.Tests.Checkout;
using Xunit;

namespace SingularSystem.Tests.AntiAbuse
{
    public sealed class PdfControllerTrialQuotaTests : IDisposable
    {
        private readonly CheckoutTestHarness _harness = new();

        public void Dispose() => _harness.Dispose();

        private sealed class FakePdfService : IPDFService
        {
            public bool ThrowOnGenerate { get; set; }
            public DocumentPdfOutcome OutcomeToReturn { get; set; } = DocumentPdfOutcome.Success;
            public int GenerateCalls { get; private set; }

            public Task<DocumentPdfResult> GeneratePdfForUser(Guid documentId, PdfProfile profile, ApplicationUser user, IList<string> roles)
            {
                GenerateCalls++;
                if (ThrowOnGenerate)
                {
                    throw new InvalidOperationException("Falha simulada na geração de PDF");
                }

                if (OutcomeToReturn == DocumentPdfOutcome.NotFound)
                {
                    return Task.FromResult(DocumentPdfResult.Missing());
                }

                if (OutcomeToReturn == DocumentPdfOutcome.Forbidden)
                {
                    return Task.FromResult(DocumentPdfResult.Denied());
                }

                return Task.FromResult(DocumentPdfResult.Ok(new byte[] { 0x25, 0x50, 0x44, 0x46 }, "PEI"));
            }

            public Task<byte[]> GeneratePdf(Guid documentId, PdfProfile profile)
                => Task.FromResult(new byte[] { 0x25, 0x50, 0x44, 0x46 });

            public Task<string?> GetDocumentType(Guid documentId)
                => Task.FromResult<string?>("PEI");

            public Task<byte[]> GenerateStudentsPdf(string state, string city, string schoolID, string serie = "")
            {
                GenerateCalls++;
                if (ThrowOnGenerate) throw new InvalidOperationException("Falha simulada na lista");
                return Task.FromResult(new byte[] { 0x25, 0x50, 0x44, 0x46 });
            }

            public Task<byte[]> GenerateReportsAEEPdf(string state, string city, string schoolID, string disabilities, string disorders)
                => Task.FromResult(new byte[] { 0x25, 0x50, 0x44, 0x46 });

            public Task<byte[]> GenerateCaseStudiesTrackingPdf(string state, string city, string schoolID, string searchTerm, string status, int? year, int? month)
                => Task.FromResult(new byte[] { 0x25, 0x50, 0x44, 0x46 });

            public Task<byte[]> GenerateBiopsychosocialTrackingPdf(string state, string city, string schoolID, string searchTerm, string status, string pendingProfessional, int? year, int? month)
                => Task.FromResult(new byte[] { 0x25, 0x50, 0x44, 0x46 });
        }

        private sealed class FakeTenantContext(string tenantId, bool isPrivatePlan) : ITenantContext
        {
            public string? TenantId => tenantId;
            public bool IsPrivatePlan => isPrivatePlan;
            public PlanSubscription? Subscription => null;
        }

        private sealed class FailingConfirmQuotaDecorator : ITrialQuotaService
        {
            private readonly ITrialQuotaService _inner;
            public int ConfirmAttempts { get; private set; }
            public int ReleaseAttempts { get; private set; }

            public FailingConfirmQuotaDecorator(ITrialQuotaService inner) => _inner = inner;

            public Task<TrialQuotaReservationResult> ReserveAsync(string tenantId, TrialOperationType operationType, string? countingKey, CancellationToken cancellationToken = default)
                => _inner.ReserveAsync(tenantId, operationType, countingKey, cancellationToken);

            public Task<TrialConfirmOutcome> ConfirmAsync(Guid reservationId, CancellationToken cancellationToken = default)
            {
                ConfirmAttempts++;
                throw new InvalidOperationException("Falha simulada em ConfirmAsync");
            }

            public Task ReleaseAsync(Guid reservationId, CancellationToken cancellationToken = default)
            {
                ReleaseAttempts++;
                return _inner.ReleaseAsync(reservationId, cancellationToken);
            }
        }

        private async Task<(ApplicationUser User, PDFController Controller, FakePdfService FakePdf, MutableTimeProvider Clock)> CreateControllerAsync(
            bool createSubscription = true,
            ITrialQuotaService? quotaOverride = null)
        {
            var now = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now.AddHours(2), TimeSpan.Zero));
            var userId = Guid.NewGuid().ToString();
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = $"pdf-{userId}@escola.edu.br",
                Email = $"pdf-{userId}@escola.edu.br",
                EmailConfirmed = true,
                FullName = "Docente Teste",
                TenantId = userId,
                IsActive = true
            };

            var res = await _harness.UserManager.CreateAsync(user);
            Assert.True(res.Succeeded);

            if (createSubscription)
            {
                _harness.Db.PlanSubscriptions.Add(new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = userId,
                    PlanType = PlanType.Standard,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = 50,
                    MaxUsers = 0,
                    StartDate = now,
                    FirstActivatedAt = now,
                    CreatedAt = now
                });
                await _harness.Db.SaveChangesAsync();
            }

            var quotaService = quotaOverride ?? new TrialQuotaService(
                _harness.Db,
                new TrialWindowService(_harness.Db),
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                auditTrail: _harness.AuditTrail,
                timeProvider: clock);

            var fakePdf = new FakePdfService();
            var controller = new PDFController(
                NullLogger<PDFController>.Instance,
                _harness.Db,
                null!,
                fakePdf,
                _harness.UserManager,
                quotaService);

            var httpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton<ITenantContext>(new FakeTenantContext(userId, createSubscription))
                    .BuildServiceProvider(),
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim("tenant_id", userId)
                }, "TestAuth"))
            };
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

            return (user, controller, fakePdf, clock);
        }

        [Fact]
        public async Task Sixth_distinct_pdf_returns_403_TRIAL_QUOTA_EXCEEDED_while_repeated_key_and_download_succeed()
        {
            var (user, controller, fakePdf, _) = await CreateControllerAsync();

            var docIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();

            // 5 documentos distintos consomem as 5 unidades
            foreach (var docId in docIds)
            {
                var r = await controller.ViewDocumentPdf(docId);
                var file = Assert.IsType<FileContentResult>(r);
                Assert.Equal("application/pdf", file.ContentType);
            }

            // Rebaixar via /download o MESMO documento já contado continua permitido mesmo com 5 usados
            var downloadSame = await controller.DownloadDocument(docIds[0]);
            Assert.IsType<FileContentResult>(downloadSame);

            // 6º documento distinto -> 403 TRIAL_QUOTA_EXCEEDED com corpo completo do Req 2.1
            var sixthResult = await controller.ViewDocumentPdf(Guid.NewGuid());
            var obj = Assert.IsType<ObjectResult>(sixthResult);
            Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);

            var payload = Assert.IsType<TrialQuotaExceededResponse>(obj.Value);
            Assert.Equal(TrialQuotaExceededException.ErrorCodeValue, payload.Code);
            Assert.Equal("PDF", payload.OperationType);
            Assert.Equal(5, payload.Limit);
            Assert.Equal(5, payload.UsedCount);
            Assert.False(string.IsNullOrWhiteSpace(payload.Message));
            Assert.True(payload.Message.Length <= TrialQuotaMessageBuilder.MaxLength);
            Assert.EndsWith("Z", payload.TrialEndsAtUtc, StringComparison.Ordinal);

            // Não chamou geração para o 6º PDF recusado
            Assert.Equal(6, fakePdf.GenerateCalls);
        }

        [Fact]
        public async Task Generation_failure_releases_unit_so_subsequent_pdf_succeeds()
        {
            var (_, controller, fakePdf, _) = await CreateControllerAsync();

            // Consome 4 unidades
            for (var i = 0; i < 4; i++)
            {
                Assert.IsType<FileContentResult>(await controller.ViewDocumentPdf(Guid.NewGuid()));
            }

            // 5ª tentativa lança exceção durante geração -> 500, unidade devolvida!
            fakePdf.ThrowOnGenerate = true;
            var failedResult = await controller.ViewDocumentPdf(Guid.NewGuid());
            var status500 = Assert.IsType<ObjectResult>(failedResult);
            Assert.Equal(StatusCodes.Status500InternalServerError, status500.StatusCode);

            // Nova tentativa com sucesso usa a 5ª unidade normalmente
            fakePdf.ThrowOnGenerate = false;
            var okResult = await controller.ViewDocumentPdf(Guid.NewGuid());
            Assert.IsType<FileContentResult>(okResult);

            // 6ª distinta agora é recusada
            var denied = await controller.ViewDocumentPdf(Guid.NewGuid());
            var status403 = Assert.IsType<ObjectResult>(denied);
            Assert.Equal(StatusCodes.Status403Forbidden, status403.StatusCode);
        }

        [Fact]
        public async Task ConfirmAsync_failure_does_not_fail_pdf_delivery()
        {
            var now = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(now.AddHours(1), TimeSpan.Zero));
            var realQuota = new TrialQuotaService(
                _harness.Db,
                new TrialWindowService(_harness.Db),
                new MutableOptionsMonitor<CheckoutOptions>(new CheckoutOptions()),
                timeProvider: clock);
            var failingConfirm = new FailingConfirmQuotaDecorator(realQuota);

            var (_, controller, _, _) = await CreateControllerAsync(quotaOverride: failingConfirm);

            var result = await controller.ViewDocumentPdf(Guid.NewGuid());
            Assert.IsType<FileContentResult>(result);
            Assert.Equal(1, failingConfirm.ConfirmAttempts);
            Assert.Equal(1, failingConfirm.ReleaseAttempts);
        }

        [Fact]
        public async Task Tenant_without_subscription_is_never_refused_by_trial_quota()
        {
            var (_, controller, _, _) = await CreateControllerAsync(createSubscription: false);

            for (var i = 0; i < 8; i++)
            {
                var result = await controller.ViewDocumentPdf(Guid.NewGuid());
                Assert.IsType<FileContentResult>(result);
            }

            Assert.Empty(_harness.Db.TrialQuotaCounters.AsNoTracking().ToList());
            Assert.Empty(_harness.Db.TrialQuotaReservations.AsNoTracking().ToList());
        }

        [Fact]
        public async Task Management_list_routes_count_normalized_filters_and_refuse_sixth_distinct_list()
        {
            var (_, controller, _, _) = await CreateControllerAsync();

            // 5 listas distintas
            for (var i = 1; i <= 5; i++)
            {
                var r = await controller.ViewStudentsList("SP", "Campinas", $"school-{i}", "");
                Assert.IsType<FileContentResult>(r);
            }

            // Mesma lista com variação de caixa/espaços -> AlreadyCounted -> sucesso
            var sameNormalized = await controller.DownloadStudentsList(" sp ", " CAMPINAS ", "SCHOOL-1", "   ");
            Assert.IsType<FileContentResult>(sameNormalized);

            // 6ª combinação distinta -> 403 TRIAL_QUOTA_EXCEEDED
            var sixth = await controller.ViewStudentsList("RJ", "Niteroi", "school-99", "5A");
            var obj = Assert.IsType<ObjectResult>(sixth);
            Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
            var payload = Assert.IsType<TrialQuotaExceededResponse>(obj.Value);
            Assert.Equal(TrialQuotaExceededException.ErrorCodeValue, payload.Code);
        }

        [Fact]
        public void PlanService_CheckStudentQuotaAsync_contract_remains_unchanged()
        {
            var singleArg = typeof(SingularSystem.Services.PlanService)
                .GetMethod("CheckStudentQuotaAsync", new[] { typeof(string) });
            var twoArg = typeof(SingularSystem.Services.PlanService)
                .GetMethod("CheckStudentQuotaAsync", new[] { typeof(string), typeof(int) });
            Assert.NotNull(singleArg);
            Assert.NotNull(twoArg);
        }
    }
}
