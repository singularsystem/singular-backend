using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Audit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Interfaces;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;

namespace SingularSystem.Services
{
    /// <summary>
    /// Serviço de operações administrativas sobre assinaturas do Painel_Admin (Req 5–9).
    /// Modo_Plataforma: nunca injeta nem depende de ITenantContext do chamador.
    /// </summary>
    public sealed class AdminSubscriptionService : IAdminSubscriptionService
    {
        private readonly AppDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly IRoleProvisioningRule _roleRule;
        private readonly ISubscriptionTransitionCore _transitionCore;
        private readonly IAdminAuditService _auditService;
        private readonly IPlatformTenantReader _tenantReader;
        private readonly ICheckoutEmailService? _checkoutEmailService;
        private readonly IEmailService? _emailService;
        private readonly ILogger<AdminSubscriptionService> _logger;

        public AdminSubscriptionService(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            IRoleProvisioningRule roleRule,
            ISubscriptionTransitionCore transitionCore,
            IAdminAuditService auditService,
            IPlatformTenantReader tenantReader,
            ILogger<AdminSubscriptionService> logger,
            ICheckoutEmailService? checkoutEmailService = null,
            IEmailService? emailService = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _roleManager = roleManager ?? throw new ArgumentNullException(nameof(roleManager));
            _roleRule = roleRule ?? throw new ArgumentNullException(nameof(roleRule));
            _transitionCore = transitionCore ?? throw new ArgumentNullException(nameof(transitionCore));
            _auditService = auditService ?? throw new ArgumentNullException(nameof(auditService));
            _tenantReader = tenantReader ?? throw new ArgumentNullException(nameof(tenantReader));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _checkoutEmailService = checkoutEmailService;
            _emailService = emailService;
        }

        public Task<AdminOperationResult> SuspendAsync(
            string tenantId,
            StatusActionRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
            => ExecuteStatusTransitionAsync(
                tenantId,
                SubscriptionStatus.Suspended,
                request,
                "Suspend",
                actorUserId,
                correlationId,
                ct);

        public Task<AdminOperationResult> ReactivateAsync(
            string tenantId,
            StatusActionRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
            => ExecuteStatusTransitionAsync(
                tenantId,
                SubscriptionStatus.Active,
                request,
                "Reactivate",
                actorUserId,
                correlationId,
                ct);

        public Task<AdminOperationResult> CancelAsync(
            string tenantId,
            StatusActionRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
            => ExecuteStatusTransitionAsync(
                tenantId,
                SubscriptionStatus.Cancelled,
                request,
                "Cancel",
                actorUserId,
                correlationId,
                ct);

        public async Task<AdminOperationResult> ExtendAsync(
            string tenantId,
            ExtendRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
        {
            const string actionName = "Extend";
            ValidateReason(request.Reason, actionName, tenantId);
            ValidateConcurrencyStamp(request.ConcurrencyStamp, actionName, tenantId);

            var sub = await LoadCurrentSubscriptionTrackedAsync(tenantId, actionName, ct);

            if (sub.Status == SubscriptionStatus.Cancelled)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status409Conflict,
                    "SUBSCRIPTION_CANCELLED",
                    "Assinatura cancelada não pode ter a vigência estendida.");
            }

            var now = DateTime.UtcNow;
            if (request.NewEndDate <= sub.StartDate || request.NewEndDate <= now)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status400BadRequest,
                    "INVALID_END_DATE",
                    "A nova data de término deve ser posterior à data de início e à data/hora atual.",
                    new { invalidFields = new[] { "newEndDate" } });
            }

            var actorEmail = await ResolveActorEmailAsync(actorUserId, ct);
            var before = new { endDate = sub.EndDate, status = sub.Status.ToString() };

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;

            try
            {
                _db.Entry(sub).Property(x => x.ConcurrencyStamp).OriginalValue = request.ConcurrencyStamp;

                sub.EndDate = request.NewEndDate;
                sub.UpdatedAt = now;

                var after = new { endDate = sub.EndDate, status = sub.Status.ToString() };
                _auditService.Append(
                    actorUserId,
                    actorEmail,
                    tenantId,
                    actionName,
                    before,
                    after,
                    request.Reason.Trim(),
                    correlationId);

                await _db.SaveChangesAsync(ct);

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await RollbackAndClearAsync(tx, ct);
                _logger.LogWarning(
                    "Rejeição de ação administrativa: Action={Action}, TenantId={TenantId}, ErrorCode={ErrorCode}",
                    actionName, tenantId, "CONCURRENT_MODIFICATION");
                throw new AdminOperationException(
                    StatusCodes.Status409Conflict,
                    "CONCURRENT_MODIFICATION",
                    "Esta assinatura foi alterada por outra sessão. Recarregue os dados e tente novamente.",
                    innerException: ex);
            }
            catch
            {
                await RollbackAndClearAsync(tx, ct);
                throw;
            }

            var detail = await _tenantReader.GetDetailAsync(tenantId, ct)
                ?? throw new AdminOperationException(StatusCodes.Status404NotFound, "TENANT_NOT_FOUND", "Tenant não encontrado.");

            return new AdminOperationResult(Tenant: detail.Current);
        }

        public async Task<AdminOperationResult> ChangeQuotaAsync(
            string tenantId,
            ChangeQuotaRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
        {
            const string actionName = "ChangeQuota";
            ValidateReason(request.Reason, actionName, tenantId);
            ValidateConcurrencyStamp(request.ConcurrencyStamp, actionName, tenantId);

            var invalidFields = new List<string>();
            if (request.QuotaDocuments < 0) invalidFields.Add("quotaDocuments");
            if (request.MaxUsers < 0) invalidFields.Add("maxUsers");
            if (invalidFields.Count > 0)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status400BadRequest,
                    "INVALID_QUOTA",
                    "Cota de alunos e limite de usuários não podem ser negativos.",
                    new { invalidFields });
            }

            var sub = await LoadCurrentSubscriptionTrackedAsync(tenantId, actionName, ct);

            if (sub.Status == SubscriptionStatus.Cancelled)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status409Conflict,
                    "SUBSCRIPTION_CANCELLED",
                    "Assinatura cancelada não pode ter a cota alterada.");
            }

            var usedStudents = await _db.Students
                .AsNoTracking()
                .CountAsync(s => s.IsActive && s.TenantId == tenantId, ct);

            var userCount = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .CountAsync(u => u.IsActive && u.TenantId == tenantId && u.Id != tenantId, ct);

            var quotaExceeded = request.QuotaDocuments > 0 && request.QuotaDocuments < usedStudents;
            var usersExceeded = request.MaxUsers > 0 && request.MaxUsers < userCount;

            var actorEmail = await ResolveActorEmailAsync(actorUserId, ct);
            var before = new { quotaDocuments = sub.QuotaDocuments, maxUsers = sub.MaxUsers };
            var isGoldenException = sub.PlanType == PlanType.Golden && request.QuotaDocuments > 0;

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;

            try
            {
                _db.Entry(sub).Property(x => x.ConcurrencyStamp).OriginalValue = request.ConcurrencyStamp;

                sub.QuotaDocuments = request.QuotaDocuments;
                sub.MaxUsers = request.MaxUsers;
                sub.UpdatedAt = DateTime.UtcNow;

                var after = new
                {
                    quotaDocuments = sub.QuotaDocuments,
                    maxUsers = sub.MaxUsers,
                    goldenQuotaException = isGoldenException
                };

                _auditService.Append(
                    actorUserId,
                    actorEmail,
                    tenantId,
                    actionName,
                    before,
                    after,
                    request.Reason.Trim(),
                    correlationId);

                await _db.SaveChangesAsync(ct);

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await RollbackAndClearAsync(tx, ct);
                _logger.LogWarning(
                    "Rejeição de ação administrativa: Action={Action}, TenantId={TenantId}, ErrorCode={ErrorCode}",
                    actionName, tenantId, "CONCURRENT_MODIFICATION");
                throw new AdminOperationException(
                    StatusCodes.Status409Conflict,
                    "CONCURRENT_MODIFICATION",
                    "Esta assinatura foi alterada por outra sessão. Recarregue os dados e tente novamente.",
                    innerException: ex);
            }
            catch
            {
                await RollbackAndClearAsync(tx, ct);
                throw;
            }

            var detail = await _tenantReader.GetDetailAsync(tenantId, ct)
                ?? throw new AdminOperationException(StatusCodes.Status404NotFound, "TENANT_NOT_FOUND", "Tenant não encontrado.");

            return new AdminOperationResult(
                Tenant: detail.Current,
                QuotaExceeded: quotaExceeded,
                UsedStudents: quotaExceeded ? usedStudents : null,
                QuotaLimit: quotaExceeded ? request.QuotaDocuments : null,
                UsersExceeded: usersExceeded,
                UserCount: usersExceeded ? userCount : null,
                MaxUsersLimit: usersExceeded ? request.MaxUsers : null);
        }

        public async Task<AdminOperationResult> ChangePlanAsync(
            string tenantId,
            ChangePlanRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
        {
            const string actionName = "ChangePlan";
            ValidateReason(request.Reason, actionName, tenantId);
            ValidateConcurrencyStamp(request.ConcurrencyStamp, actionName, tenantId);

            var invalidFields = new List<string>();
            if (!Enum.IsDefined(typeof(PlanType), request.NewPlanType) || request.NewPlanType == PlanType.Publico)
            {
                invalidFields.Add("newPlanType");
            }
            if (request.QuotaDocuments.HasValue && request.QuotaDocuments.Value < 0)
            {
                invalidFields.Add("quotaDocuments");
            }
            if (request.MaxUsers.HasValue && request.MaxUsers.Value < 0)
            {
                invalidFields.Add("maxUsers");
            }

            if (invalidFields.Count > 0)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status400BadRequest,
                    "VALIDATION_ERROR",
                    "Parâmetros inválidos para troca de plano.",
                    new { invalidFields });
            }

            var sub = await LoadCurrentSubscriptionTrackedAsync(tenantId, actionName, ct);

            if (sub.Status == SubscriptionStatus.Cancelled)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status409Conflict,
                    "SUBSCRIPTION_CANCELLED",
                    "Assinatura cancelada não pode trocar de plano.");
            }

            if (sub.PlanType == request.NewPlanType)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status409Conflict,
                    "SAME_PLAN",
                    $"O tenant já está no plano {request.NewPlanType}.");
            }

            var (defaultQuota, defaultMaxUsers) = await ResolvePlanDefaultsAsync(request.NewPlanType, ct);
            var newQuota = request.QuotaDocuments ?? defaultQuota;
            var newMaxUsers = request.MaxUsers ?? defaultMaxUsers;

            var usedStudents = await _db.Students
                .AsNoTracking()
                .CountAsync(s => s.IsActive && s.TenantId == tenantId, ct);

            var userCount = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .CountAsync(u => u.IsActive && u.TenantId == tenantId && u.Id != tenantId, ct);

            var quotaExceeded = newQuota > 0 && newQuota < usedStudents;
            var usersExceeded = newMaxUsers > 0 && newMaxUsers < userCount;
            var oldPlan = sub.PlanType;
            var subordinatesRetained = oldPlan == PlanType.Empresa &&
                                       (request.NewPlanType == PlanType.Standard || request.NewPlanType == PlanType.Golden) &&
                                       userCount > 0;

            var targetRoles = _roleRule.RolesFor(request.NewPlanType);
            await EnsureRolesExistAsync(targetRoles);

            var actorEmail = await ResolveActorEmailAsync(actorUserId, ct);
            var before = new
            {
                planType = sub.PlanType.ToString(),
                quotaDocuments = sub.QuotaDocuments,
                maxUsers = sub.MaxUsers
            };

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;

            try
            {
                // Atualiza somente as roles e TenantId do titular dentro da transação; subordinados permanecem intactos (Req 6.2, 6.9, 6.11).
                var owner = await _db.Users
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(u => u.Id == tenantId, ct);

                if (owner is not null)
                {
                    owner.TenantId = request.NewPlanType == PlanType.Empresa ? tenantId : null;
                    owner.UpdatedAt = DateTime.UtcNow;
                    await SyncOwnerRolesAsync(owner, targetRoles);
                }

                _db.Entry(sub).Property(x => x.ConcurrencyStamp).OriginalValue = request.ConcurrencyStamp;

                sub.PlanType = request.NewPlanType;
                sub.QuotaDocuments = newQuota;
                sub.MaxUsers = newMaxUsers;
                sub.UpdatedAt = DateTime.UtcNow;

                var after = new
                {
                    planType = sub.PlanType.ToString(),
                    quotaDocuments = sub.QuotaDocuments,
                    maxUsers = sub.MaxUsers
                };

                _auditService.Append(
                    actorUserId,
                    actorEmail,
                    tenantId,
                    actionName,
                    before,
                    after,
                    request.Reason.Trim(),
                    correlationId);

                await _db.SaveChangesAsync(ct);

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await RollbackAndClearAsync(tx, ct);
                _logger.LogWarning(
                    "Rejeição de ação administrativa: Action={Action}, TenantId={TenantId}, ErrorCode={ErrorCode}",
                    actionName, tenantId, "CONCURRENT_MODIFICATION");
                throw new AdminOperationException(
                    StatusCodes.Status409Conflict,
                    "CONCURRENT_MODIFICATION",
                    "Esta assinatura foi alterada por outra sessão. Recarregue os dados e tente novamente.",
                    innerException: ex);
            }
            catch
            {
                await RollbackAndClearAsync(tx, ct);
                throw;
            }

            var detail = await _tenantReader.GetDetailAsync(tenantId, ct)
                ?? throw new AdminOperationException(StatusCodes.Status404NotFound, "TENANT_NOT_FOUND", "Tenant não encontrado.");

            return new AdminOperationResult(
                Tenant: detail.Current,
                QuotaExceeded: quotaExceeded,
                UsedStudents: quotaExceeded ? usedStudents : null,
                QuotaLimit: quotaExceeded ? newQuota : null,
                UsersExceeded: usersExceeded,
                UserCount: usersExceeded ? userCount : null,
                MaxUsersLimit: usersExceeded ? newMaxUsers : null,
                SubordinatesRetained: subordinatesRetained,
                SubordinateCount: subordinatesRetained ? userCount : null);
        }

        public async Task<AdminOperationResult> CreateAsync(
            CreateTenantRequest request,
            string actorUserId,
            string correlationId,
            CancellationToken ct = default)
        {
            const string actionName = "CreateTenant";
            var invalidFields = new List<string>();

            var email = request.Email?.Trim() ?? string.Empty;
            if (!ProvisioningService.IsValidEmailFormat(email))
            {
                invalidFields.Add("email");
            }

            var buyerName = request.BuyerName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(buyerName))
            {
                invalidFields.Add("buyerName");
            }

            if (!Enum.IsDefined(typeof(PlanType), request.PlanType) || request.PlanType == PlanType.Publico)
            {
                invalidFields.Add("planType");
            }

            if (request.EndDate.HasValue && request.EndDate.Value <= request.StartDate)
            {
                invalidFields.Add("endDate");
            }

            if (request.QuotaDocuments.HasValue && request.QuotaDocuments.Value < 0)
            {
                invalidFields.Add("quotaDocuments");
            }

            if (request.MaxUsers.HasValue && request.MaxUsers.Value < 0)
            {
                invalidFields.Add("maxUsers");
            }

            var trimmedReason = request.Reason?.Trim() ?? string.Empty;
            if (trimmedReason.Length < 10 || trimmedReason.Length > 500)
            {
                invalidFields.Add("reason");
            }

            if (invalidFields.Count > 0)
            {
                Reject(
                    actionName,
                    email,
                    StatusCodes.Status400BadRequest,
                    "VALIDATION_ERROR",
                    "Dados inválidos para criação manual de assinatura.",
                    new { invalidFields });
            }

            var normalizedEmail = _userManager.NormalizeEmail(email);
            var existingUser = await _db.Users
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);

            string tenantId;
            bool isNewUser;

            if (existingUser is not null)
            {
                var existingRoles = await _userManager.GetRolesAsync(existingUser);
                if (existingRoles.Any(r => r.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                {
                    Reject(
                        actionName,
                        existingUser.Id,
                        StatusCodes.Status409Conflict,
                        "ADMIN_ACCOUNT_FORBIDDEN",
                        "Contas administrativas da plataforma não podem ser convertidas em assinatura de tenant.");
                }

                if (!string.IsNullOrWhiteSpace(existingUser.TenantId) &&
                    !string.Equals(existingUser.TenantId, existingUser.Id, StringComparison.Ordinal))
                {
                    Reject(
                        actionName,
                        existingUser.TenantId,
                        StatusCodes.Status409Conflict,
                        "SUBORDINATE_ACCOUNT_FORBIDDEN",
                        "Contas subordinadas a uma escola não podem receber assinatura própria.");
                }

                var candidateTenantId = string.IsNullOrWhiteSpace(existingUser.TenantId)
                    ? existingUser.Id
                    : existingUser.TenantId;

                var existingSubs = await _db.PlanSubscriptions
                    .AsNoTracking()
                    .Where(s => s.TenantId == candidateTenantId)
                    .ToListAsync(ct);

                if (existingSubs.Count == 0)
                {
                    Reject(
                        actionName,
                        existingUser.Id,
                        StatusCodes.Status409Conflict,
                        "PUBLIC_USER_CONVERSION_FORBIDDEN",
                        "Este e-mail pertence a uma conta da rede pública sem assinatura cancelada prévia.");
                }

                var hasBlockingSub = existingSubs.Any(s =>
                    s.Status == SubscriptionStatus.Active ||
                    s.Status == SubscriptionStatus.PastDue ||
                    s.Status == SubscriptionStatus.Suspended);

                if (hasBlockingSub)
                {
                    Reject(
                        actionName,
                        candidateTenantId,
                        StatusCodes.Status409Conflict,
                        "EMAIL_ALREADY_SUBSCRIBED",
                        "Este e-mail já possui uma assinatura ativa, vencida ou suspensa.");
                }

                // Reaproveita titular Cancelled sem duplicar usuário nem alterar senha (Req 5.5).
                tenantId = existingSubs.Select(s => s.TenantId).FirstOrDefault() ?? candidateTenantId;
                isNewUser = false;
            }
            else
            {
                tenantId = Guid.NewGuid().ToString();
                isNewUser = true;
            }

            var (defaultQuota, defaultMaxUsers) = await ResolvePlanDefaultsAsync(request.PlanType, ct);
            var quota = request.QuotaDocuments ?? defaultQuota;
            var maxUsers = request.MaxUsers ?? defaultMaxUsers;

            var targetRoles = _roleRule.RolesFor(request.PlanType);
            await EnsureRolesExistAsync(targetRoles);

            var actorEmail = await ResolveActorEmailAsync(actorUserId, ct);
            var now = DateTime.UtcNow;
            ApplicationUser ownerUser;

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;

            try
            {
                if (isNewUser)
                {
                    ownerUser = new ApplicationUser
                    {
                        Id = tenantId,
                        UserName = email,
                        Email = email,
                        EmailConfirmed = true,
                        FullName = buyerName,
                        MustChangePassword = true,
                        IsActive = true,
                        TenantId = request.PlanType == PlanType.Empresa ? tenantId : null,
                        CreatedAt = now,
                        DateOfBirth = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        Sex = Sex.None,
                        Address = string.Empty,
                        City = string.Empty,
                        State = string.Empty
                    };

                    var createResult = await _userManager.CreateAsync(ownerUser);
                    if (!createResult.Succeeded)
                    {
                        var errors = string.Join("; ", createResult.Errors.Select(e => e.Code));
                        throw new InvalidOperationException($"Falha ao criar titular: {errors}");
                    }
                }
                else
                {
                    ownerUser = existingUser!;
                    // Req 5.2: fora de Empresa, impõe TenantId nulo e ausência de SchoolAdmin; não altera senha existente.
                    ownerUser.TenantId = request.PlanType == PlanType.Empresa ? tenantId : null;
                    ownerUser.UpdatedAt = now;
                }

                await SyncOwnerRolesAsync(ownerUser, targetRoles);

                var effectiveEndDate = request.EndDate ?? request.StartDate.AddDays(30);

                var subscription = new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = tenantId,
                    PlanType = request.PlanType,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = quota,
                    MaxUsers = maxUsers,
                    StartDate = request.StartDate,
                    EndDate = effectiveEndDate,
                    FirstActivatedAt = now,
                    CreatedAt = now
                };

                _db.PlanSubscriptions.Add(subscription);

                var after = new
                {
                    tenantId,
                    email,
                    buyerName,
                    planType = request.PlanType.ToString(),
                    status = SubscriptionStatus.Active.ToString(),
                    quotaDocuments = quota,
                    maxUsers,
                    startDate = request.StartDate,
                    endDate = effectiveEndDate,
                    reusedCancelledUser = !isNewUser
                };

                _auditService.Append(
                    actorUserId,
                    actorEmail,
                    tenantId,
                    actionName,
                    before: null,
                    after: after,
                    reason: trimmedReason,
                    correlationId: correlationId);

                await _db.SaveChangesAsync(ct);

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            catch
            {
                await RollbackAndClearAsync(tx, ct);
                throw;
            }

            // Pós-commit: e-mail de primeiro acesso apenas para titular novo, sem token em log (Req 5.7).
            var firstAccessEmailSent = true;
            if (isNewUser)
            {
                try
                {
                    var token = await _userManager.GeneratePasswordResetTokenAsync(ownerUser);
                    if (_checkoutEmailService is not null && _emailService is not null)
                    {
                        var rendered = _checkoutEmailService.Render(new CheckoutEmailDispatchRequest(
                            Gateway: "Manual",
                            ExternalOrderId: $"manual-{tenantId}",
                            EmailType: CheckoutEmailType.Welcome,
                            RecipientEmail: email,
                            RecipientName: buyerName,
                            PlanName: request.PlanType.ToString(),
                            ActivatedAtUtc: request.StartDate,
                            QuotaDocuments: quota,
                            MaxUsers: maxUsers,
                            FirstAccessToken: token));

                        await _emailService.SendEmailAsync(email, rendered.Subject, rendered.HtmlBody, isHtml: true);
                    }
                }
                catch (Exception ex)
                {
                    firstAccessEmailSent = false;
                    _logger.LogError(
                        ex,
                        "Falha ao enviar e-mail de primeiro acesso pós-commit na criação manual do TenantId={TenantId}.",
                        tenantId);

                    try
                    {
                        await _auditService.AppendAndSaveAsync(
                            actorUserId,
                            actorEmail,
                            tenantId,
                            "FirstAccessEmailFailed",
                            before: null,
                            after: new { firstAccessEmailSent = false, error = ex.GetType().Name },
                            reason: $"Falha pós-commit no envio de e-mail de primeiro acesso ({ex.GetType().Name}).",
                            correlationId: correlationId,
                            ct: ct);
                    }
                    catch (Exception auditEx)
                    {
                        _logger.LogCritical(
                            auditEx,
                            "Falha crítica ao registrar evento FirstAccessEmailFailed para TenantId={TenantId}.",
                            tenantId);
                    }
                }
            }
            else
            {
                firstAccessEmailSent = false;
            }

            var detail = await _tenantReader.GetDetailAsync(tenantId, ct)
                ?? throw new AdminOperationException(StatusCodes.Status404NotFound, "TENANT_NOT_FOUND", "Tenant não encontrado.");

            return new AdminOperationResult(
                Tenant: detail.Current,
                FirstAccessEmailSent: firstAccessEmailSent);
        }

        private async Task<(int QuotaDocuments, int MaxUsers)> ResolvePlanDefaultsAsync(PlanType planType, CancellationToken ct)
        {
            var map = await _db.CheckoutProductPlanMaps
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.PlanType == planType, ct);

            if (map is not null)
            {
                var maxUsers = planType == PlanType.Empresa ? (map.DefaultMaxUsers ?? 5) : 0;
                return (map.QuotaDocuments, maxUsers);
            }

            return planType switch
            {
                PlanType.Standard => (5, 0),
                PlanType.Golden => (0, 0),
                PlanType.Empresa => (0, 5),
                _ => (0, 0)
            };
        }

        private async Task EnsureRolesExistAsync(IReadOnlyList<string> roles)
        {
            foreach (var role in roles)
            {
                if (!await _roleManager.RoleExistsAsync(role))
                {
                    await _roleManager.CreateAsync(new IdentityRole(role));
                }
            }
        }

        private async Task SyncOwnerRolesAsync(ApplicationUser owner, IReadOnlyList<string> targetRoles)
        {
            var currentRoles = await _userManager.GetRolesAsync(owner);

            foreach (var managedRole in _roleRule.ManagedRoles)
            {
                if (!targetRoles.Contains(managedRole, StringComparer.OrdinalIgnoreCase) &&
                    currentRoles.Contains(managedRole, StringComparer.OrdinalIgnoreCase))
                {
                    var remRes = await _userManager.RemoveFromRoleAsync(owner, managedRole);
                    if (!remRes.Succeeded)
                    {
                        throw new InvalidOperationException($"Falha ao remover role '{managedRole}'.");
                    }
                }
            }

            foreach (var targetRole in targetRoles)
            {
                if (!currentRoles.Contains(targetRole, StringComparer.OrdinalIgnoreCase))
                {
                    var addRes = await _userManager.AddToRoleAsync(owner, targetRole);
                    if (!addRes.Succeeded)
                    {
                        throw new InvalidOperationException($"Falha ao atribuir role '{targetRole}'.");
                    }
                }
            }
        }

        private async Task<AdminOperationResult> ExecuteStatusTransitionAsync(
            string tenantId,
            SubscriptionStatus targetStatus,
            StatusActionRequest request,
            string actionName,
            string actorUserId,
            string correlationId,
            CancellationToken ct)
        {
            ValidateReason(request.Reason, actionName, tenantId);
            ValidateConcurrencyStamp(request.ConcurrencyStamp, actionName, tenantId);

            var sub = await LoadCurrentSubscriptionTrackedAsync(tenantId, actionName, ct);

            var decision = _transitionCore.Evaluate(sub.Status, targetStatus, TransitionTrigger.AdminAction);
            if (!decision.Allowed)
            {
                Reject(
                    actionName,
                    tenantId,
                    StatusCodes.Status409Conflict,
                    "INVALID_TRANSITION",
                    decision.DenialReason ?? $"Transição de {sub.Status} para {targetStatus} não é permitida.",
                    new { currentStatus = sub.Status.ToString(), requestedStatus = targetStatus.ToString() });
            }

            var now = DateTime.UtcNow;
            if (targetStatus == SubscriptionStatus.Active)
            {
                var effectiveEndDate = request.NewEndDate ?? sub.EndDate;
                if (effectiveEndDate.HasValue && effectiveEndDate.Value <= now)
                {
                    Reject(
                        actionName,
                        tenantId,
                        StatusCodes.Status409Conflict,
                        "END_DATE_IN_PAST",
                        "Não é possível reativar uma assinatura com vigência vencida. Informe uma nova data de término futura.");
                }
            }

            var actorEmail = await ResolveActorEmailAsync(actorUserId, ct);
            var before = new { status = sub.Status.ToString(), endDate = sub.EndDate };

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;

            try
            {
                _db.Entry(sub).Property(x => x.ConcurrencyStamp).OriginalValue = request.ConcurrencyStamp;

                sub.Status = targetStatus;
                sub.UpdatedAt = now;
                if (targetStatus == SubscriptionStatus.Active && request.NewEndDate.HasValue)
                {
                    sub.EndDate = request.NewEndDate.Value;
                }

                var after = new { status = sub.Status.ToString(), endDate = sub.EndDate };
                _auditService.Append(
                    actorUserId,
                    actorEmail,
                    tenantId,
                    actionName,
                    before,
                    after,
                    request.Reason.Trim(),
                    correlationId);

                await _db.SaveChangesAsync(ct);

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await RollbackAndClearAsync(tx, ct);
                _logger.LogWarning(
                    "Rejeição de ação administrativa: Action={Action}, TenantId={TenantId}, ErrorCode={ErrorCode}",
                    actionName, tenantId, "CONCURRENT_MODIFICATION");
                throw new AdminOperationException(
                    StatusCodes.Status409Conflict,
                    "CONCURRENT_MODIFICATION",
                    "Esta assinatura foi alterada por outra sessão. Recarregue os dados e tente novamente.",
                    innerException: ex);
            }
            catch
            {
                await RollbackAndClearAsync(tx, ct);
                throw;
            }

            var detail = await _tenantReader.GetDetailAsync(tenantId, ct)
                ?? throw new AdminOperationException(StatusCodes.Status404NotFound, "TENANT_NOT_FOUND", "Tenant não encontrado.");

            return new AdminOperationResult(Tenant: detail.Current);
        }

        private void ValidateReason(string? reason, string action, string tenantId)
        {
            var trimmed = reason?.Trim() ?? string.Empty;
            if (trimmed.Length < 10 || trimmed.Length > 500)
            {
                Reject(
                    action,
                    tenantId,
                    StatusCodes.Status400BadRequest,
                    "INVALID_REASON",
                    "O motivo deve ter entre 10 e 500 caracteres.",
                    new { invalidFields = new[] { "reason" } });
            }
        }

        private void ValidateConcurrencyStamp(Guid stamp, string action, string tenantId)
        {
            if (stamp == Guid.Empty)
            {
                Reject(
                    action,
                    tenantId,
                    StatusCodes.Status400BadRequest,
                    "MISSING_CONCURRENCY_STAMP",
                    "O campo concurrencyStamp é obrigatório.",
                    new { invalidFields = new[] { "concurrencyStamp" } });
            }
        }

        private async Task<PlanSubscription> LoadCurrentSubscriptionTrackedAsync(
            string tenantId,
            string action,
            CancellationToken ct)
        {
            var sub = await _db.PlanSubscriptions
                .Where(s => s.TenantId == tenantId)
                .OrderBy(s => s.Status == SubscriptionStatus.Active ? 0 : 1)
                .ThenByDescending(s => s.StartDate)
                .ThenByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(ct);

            if (sub is null)
            {
                Reject(
                    action,
                    tenantId,
                    StatusCodes.Status404NotFound,
                    "TENANT_NOT_FOUND",
                    "Tenant não encontrado ou sem assinatura.");
            }

            return sub!;
        }

        private async Task<string> ResolveActorEmailAsync(string actorUserId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(actorUserId))
            {
                return string.Empty;
            }

            var email = await _db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(u => u.Id == actorUserId)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(ct);

            return email ?? string.Empty;
        }

        private void Reject(
            string action,
            string tenantId,
            int statusCode,
            string errorCode,
            string message,
            object? details = null)
        {
            _logger.LogWarning(
                "Ação administrativa rejeitada: Action={Action}, TenantId={TenantId}, ErrorCode={ErrorCode}",
                action,
                tenantId,
                errorCode);

            throw new AdminOperationException(statusCode, errorCode, message, details);
        }

        private async Task RollbackAndClearAsync(IDbContextTransaction? tx, CancellationToken ct)
        {
            if (tx is not null)
            {
                try { await tx.RollbackAsync(ct); } catch { }
            }
            _db.ChangeTracker.Clear();
        }
    }
}
