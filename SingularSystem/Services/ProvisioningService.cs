using System;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Integrations.Checkout;
using SingularSystem.Jobs;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    /// <summary>
    /// Serviço de provisionamento automático zero-touch (Fluxo 1 compra nova e Fluxo 2 upgrade/reativação).
    /// Req 4.1–4.10, 5.1, 5.2, 5.5, 5.8, 6.6.
    /// - A decisão Fluxo 1 vs Fluxo 2 é feita EXCLUSIVAMENTE dentro da transação ativa via e-mail normalizado (Req 4.6).
    /// - Nunca cria IssuerProfile (escopo de onboarding pós-primeiro acesso — Req 4.1).
    /// - Token de primeiro acesso e disparo de e-mail ocorrem EXCLUSIVAMENTE pós-commit (Req 4.2, 5.1).
    /// - Nunca registra o token de primeiro acesso em log (Req 10.5).
    /// </summary>
    public sealed class ProvisioningService : IProvisioningService
    {
        private readonly AppDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly ICheckoutProductPlanResolver _planResolver;
        private readonly ICheckoutJobScheduler _jobScheduler;
        private readonly ILogger<ProvisioningService> _logger;
        private readonly IRoleProvisioningRule _roleProvisioningRule;
        private readonly CheckoutOptions _checkoutOptions;
        private readonly CheckoutPayloadProtector? _payloadProtector;

        public ProvisioningService(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            ICheckoutProductPlanResolver planResolver,
            ICheckoutJobScheduler jobScheduler,
            ILogger<ProvisioningService> logger,
            IRoleProvisioningRule? roleProvisioningRule = null,
            IOptions<CheckoutOptions>? checkoutOptions = null,
            CheckoutPayloadProtector? payloadProtector = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _roleManager = roleManager ?? throw new ArgumentNullException(nameof(roleManager));
            _planResolver = planResolver ?? throw new ArgumentNullException(nameof(planResolver));
            _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _roleProvisioningRule = roleProvisioningRule ?? new RoleProvisioningRule();
            _checkoutOptions = checkoutOptions?.Value ?? new CheckoutOptions();
            _payloadProtector = payloadProtector;
        }

        public Task<ProvisioningTransactionResult> ProvisionApprovedOrderInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
            => ProvisionApprovedOrderInTransactionAsync(
                checkoutEvent,
                preResolvedExistingUser: null,
                userAlreadyResolved: false,
                cancellationToken: cancellationToken);

        public Task<ProvisioningTransactionResult> ProvisionBlockedPurchaseInTransactionAsync(
            CheckoutEvent checkoutEvent,
            CancellationToken cancellationToken = default)
            => ProvisionApprovedOrderInTransactionAsync(
                checkoutEvent,
                preResolvedExistingUser: null,
                userAlreadyResolved: false,
                cancellationToken: cancellationToken);

        public async Task<ProvisioningTransactionResult> ProvisionApprovedOrderInTransactionAsync(
            CheckoutEvent checkoutEvent,
            ApplicationUser? preResolvedExistingUser,
            bool userAlreadyResolved,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);

            // 1. Validação sintática de e-mail (falha não-transitória — Req 9.3)
            var email = checkoutEvent.BuyerEmail?.Trim() ?? string.Empty;
            if (!IsValidEmailFormat(email))
            {
                throw new CheckoutNonTransientException(
                    "MALFORMED_EMAIL",
                    "Endereço de e-mail do comprador ausente ou malformado.");
            }

            // 1b. Regra de ExternalPaymentId por Gateway (Req 6.9, 6.12, 6.13, 6.16, 6.17):
            // Greenn usa ExternalSubscriptionId quando preenchido, senão ExternalOrderId; se ambos ausentes,
            // não provisiona e deixa elegível a nova tentativa sem criar Tenant, usuário nem PlanSubscription.
            var resolvedExternalPaymentId = ResolveExternalPaymentId(checkoutEvent);
            if (string.Equals(checkoutEvent.Gateway, GreennGatewayAdapter.CanonicalGatewayName, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(resolvedExternalPaymentId))
            {
                _logger.LogError(
                    "ProvisioningService: evento Greenn sem ExternalSubscriptionId nem ExternalOrderId; provisionamento abortado sem efeitos.");
                throw new InvalidOperationException(
                    "Evento da Greenn sem identificador de assinatura nem de pedido (ExternalSubscriptionId e ExternalOrderId ausentes).");
            }

            // 2. Resolução do mapeamento ProductId -> Plano/Cotas/Role (falha não-transitória se ausente — Req 4.9, 9.3)
            var mapping = await _planResolver.ResolveAsync(checkoutEvent.Gateway, checkoutEvent.ProductId, cancellationToken);
            if (mapping is null)
            {
                throw new CheckoutNonTransientException(
                    "UNMAPPED_PRODUCT",
                    $"Produto '{checkoutEvent.ProductId}' sem mapeamento de plano configurado para o gateway '{checkoutEvent.Gateway}'.");
            }

            // Garante que todas as roles destino existam no ASP.NET Identity (sem role com vírgula no nome)
            var mappingRoles = mapping.GetRoles();
            if (mappingRoles.Count == 0)
            {
                throw new CheckoutNonTransientException(
                    "INVALID_MAPPING_ROLES",
                    $"Mapeamento do produto '{checkoutEvent.ProductId}' não possui nenhuma role configurada.");
            }

            var ruleRoles = mapping.PlanType == PlanType.Publico
                ? mappingRoles
                : _roleProvisioningRule.RolesFor(mapping.PlanType);
            var targetRoles = !mappingRoles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(ruleRoles)
                ? mappingRoles
                : ruleRoles;

            foreach (var role in targetRoles)
            {
                await EnsureRoleExistsAsync(role);
            }

            var normalizedEmail = _userManager.NormalizeEmail(email);
            var now = DateTime.UtcNow;
            var periodMonths = CheckoutPeriodResolver.Resolve(mapping, checkoutEvent) ?? 1;
            var resolvedMaxUsers = ResolveMaxUsers(mapping, checkoutEvent);
            var isTrialStart = checkoutEvent.EventType == CheckoutEventType.SubscriptionTrialStarted;
            var periodEnd = isTrialStart
                ? (checkoutEvent.TrialEndUtc ?? now.AddDays(7))
                : now.AddMonths(periodMonths);

            // 3. Decisão de fluxo dentro da MESMA transação por e-mail normalizado (Req 4.6)
            var existingUser = userAlreadyResolved
                ? preResolvedExistingUser
                : await _db.Users
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, cancellationToken);

            if (existingUser is null)
            {
                // === FLUXO 1: Compra nova (Req 4.1, 4.7, 4.9, 4.10) ===
                var newUserId = Guid.NewGuid().ToString();
                var displayName = !string.IsNullOrWhiteSpace(checkoutEvent.BuyerName)
                    ? checkoutEvent.BuyerName.Trim()
                    : email.Split('@')[0];

                var newUser = new ApplicationUser
                {
                    Id = newUserId,
                    UserName = email,
                    Email = email,
                    EmailConfirmed = true,
                    FullName = displayName,
                    MustChangePassword = true,
                    IsActive = true,
                    TenantId = newUserId,
                    CreatedAt = now,
                    DateOfBirth = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Sex = Sex.None,
                    Address = string.Empty,
                    City = string.Empty,
                    State = string.Empty
                };

                // Sem senha definitiva — será definida pelo cliente via Token_Primeiro_Acesso (Req 4.1)
                var createResult = await _userManager.CreateAsync(newUser);
                if (!createResult.Succeeded)
                {
                    var errors = string.Join("; ", createResult.Errors.Select(e => e.Code));
                    throw new InvalidOperationException($"Falha ao criar usuário no ASP.NET Identity: {errors}");
                }

                foreach (var role in targetRoles)
                {
                    var addRoleResult = await _userManager.AddToRoleAsync(newUser, role);
                    if (!addRoleResult.Succeeded)
                    {
                        var errors = string.Join("; ", addRoleResult.Errors.Select(e => e.Code));
                        throw new InvalidOperationException($"Falha ao atribuir role '{role}': {errors}");
                    }
                }

                var subscription = new PlanSubscription
                {
                    ID = Guid.NewGuid(),
                    TenantId = newUser.Id,
                    PlanType = mapping.PlanType,
                    Status = SubscriptionStatus.Active,
                    QuotaDocuments = mapping.QuotaDocuments,
                    MaxUsers = resolvedMaxUsers,
                    ExternalPaymentId = resolvedExternalPaymentId,
                    StartDate = now,
                    EndDate = periodEnd,
                    FirstActivatedAt = now,
                    CreatedAt = now
                };

                _db.PlanSubscriptions.Add(subscription);

                return new ProvisioningTransactionResult(
                    UserId: newUser.Id,
                    TenantId: newUser.Id,
                    IsNewUser: true,
                    WasReactivated: false,
                    PlanName: mapping.PlanType.ToString(),
                    ActivatedAtUtc: now,
                    QuotaDocuments: subscription.QuotaDocuments,
                    MaxUsers: subscription.MaxUsers,
                    BuyerEmail: email,
                    BuyerName: newUser.FullName);
            }
            else
            {
                // === FLUXO 2: Upgrade ou Reativação de conta existente (Req 4.3, 6.6) ===
                if (!string.IsNullOrWhiteSpace(existingUser.TenantId) &&
                    !string.Equals(existingUser.TenantId, existingUser.Id, StringComparison.Ordinal))
                {
                    throw new CheckoutNonTransientException(
                        "SUBORDINATE_ACCOUNT_FORBIDDEN",
                        "Contas subordinadas a uma escola não podem alterar ou criar assinatura própria.");
                }

                var preCheckRoles = await _userManager.GetRolesAsync(existingUser);
                if (preCheckRoles.Any(r => r.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new CheckoutNonTransientException(
                        "ADMIN_ACCOUNT_FORBIDDEN",
                        "Contas administrativas da plataforma não podem ser alteradas por webhook de checkout.");
                }

                var tenantId = string.IsNullOrWhiteSpace(existingUser.TenantId)
                    ? existingUser.Id
                    : existingUser.TenantId;

                var existingSubscription = await _db.PlanSubscriptions
                    .Where(s => s.TenantId == tenantId)
                    .OrderByDescending(s => s.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);

                var isPublicNetworkRole = preCheckRoles.Any(r =>
                    r.Equals("Secretary", StringComparison.OrdinalIgnoreCase) ||
                    r.Equals("MunicipalManager", StringComparison.OrdinalIgnoreCase) ||
                    r.Equals("Principal", StringComparison.OrdinalIgnoreCase) ||
                    r.Equals("Coordinator", StringComparison.OrdinalIgnoreCase) ||
                    r.Equals("SocialWork", StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrWhiteSpace(existingUser.TenantId) &&
                    existingSubscription is null &&
                    isPublicNetworkRole)
                {
                    throw new CheckoutNonTransientException(
                        "PUBLIC_ACCOUNT_CONVERSION_FORBIDDEN",
                        "Contas da rede pública não podem ser convertidas em assinatura privada via checkout.");
                }

                if (string.IsNullOrWhiteSpace(existingUser.TenantId))
                {
                    existingUser.TenantId = tenantId;
                    existingUser.UpdatedAt = now;
                }

                // Conta desativada (ex.: cliente "apagou" a conta e comprou de novo): a compra reativa
                // o usuário e o trata como primeiro acesso, para que receba o token e o e-mail de boas-vindas.
                var reactivatedInactiveUser = !existingUser.IsActive;
                if (reactivatedInactiveUser)
                {
                    existingUser.IsActive = true;
                    existingUser.MustChangePassword = true;
                    existingUser.UpdatedAt = now;
                    _logger.LogInformation(
                        "ProvisioningService: usuário inativo {UserId} reativado por nova compra.",
                        existingUser.Id);
                }

                var wasReactivated = existingSubscription?.Status == SubscriptionStatus.Suspended;
                var isSamePlanContinuation = false;

                if (existingSubscription is not null)
                {
                    // Primeira cobrança pós-trial (order_id novo, mesma assinatura do gateway, mesmo plano):
                    // só estende o período, mantém o vínculo por subscription_id e não é upgrade.
                    isSamePlanContinuation = !isTrialStart
                        && existingSubscription.Status == SubscriptionStatus.Active
                        && existingSubscription.PlanType == mapping.PlanType
                        && !string.IsNullOrWhiteSpace(checkoutEvent.ExternalSubscriptionId)
                        && existingSubscription.ExternalPaymentId == checkoutEvent.ExternalSubscriptionId;

                    existingSubscription.PlanType = mapping.PlanType;
                    existingSubscription.QuotaDocuments = mapping.QuotaDocuments;
                    existingSubscription.MaxUsers = resolvedMaxUsers;
                    if (!isSamePlanContinuation)
                    {
                        existingSubscription.ExternalPaymentId = resolvedExternalPaymentId;
                    }
                    existingSubscription.StartDate = now;
                    existingSubscription.EndDate = isSamePlanContinuation && existingSubscription.EndDate > periodEnd
                        ? existingSubscription.EndDate
                        : periodEnd;
                    existingSubscription.Status = SubscriptionStatus.Active;
                    existingSubscription.UpdatedAt = now;
                }
                else
                {
                    existingSubscription = new PlanSubscription
                    {
                        ID = Guid.NewGuid(),
                        TenantId = tenantId,
                        PlanType = mapping.PlanType,
                        Status = SubscriptionStatus.Active,
                        QuotaDocuments = mapping.QuotaDocuments,
                        MaxUsers = resolvedMaxUsers,
                        ExternalPaymentId = resolvedExternalPaymentId,
                        StartDate = now,
                        EndDate = periodEnd,
                        CreatedAt = now
                    };
                    _db.PlanSubscriptions.Add(existingSubscription);
                }

                // Atualiza as roles quando houver mudança de tipo de plano de forma idempotente
                var currentRoles = await _userManager.GetRolesAsync(existingUser);
                foreach (var managedRole in _roleProvisioningRule.ManagedRoles)
                {
                    if (!targetRoles.Any(r => string.Equals(r, managedRole, StringComparison.OrdinalIgnoreCase)) &&
                        currentRoles.Any(r => string.Equals(r, managedRole, StringComparison.OrdinalIgnoreCase)))
                    {
                        await _userManager.RemoveFromRoleAsync(existingUser, managedRole);
                    }
                }

                foreach (var targetRole in targetRoles)
                {
                    if (!currentRoles.Any(r => string.Equals(r, targetRole, StringComparison.OrdinalIgnoreCase)))
                    {
                        var addRoleResult = await _userManager.AddToRoleAsync(existingUser, targetRole);
                        if (!addRoleResult.Succeeded)
                        {
                            var errors = string.Join("; ", addRoleResult.Errors.Select(e => e.Code));
                            throw new InvalidOperationException($"Falha ao atualizar role para '{targetRole}': {errors}");
                        }
                    }
                }

                return new ProvisioningTransactionResult(
                    UserId: existingUser.Id,
                    TenantId: tenantId,
                    // Usuário reativado após desativação segue o caminho de primeiro acesso (token + boas-vindas).
                    IsNewUser: reactivatedInactiveUser,
                    WasReactivated: wasReactivated,
                    PlanName: mapping.PlanType.ToString(),
                    ActivatedAtUtc: now,
                    QuotaDocuments: existingSubscription.QuotaDocuments,
                    MaxUsers: existingSubscription.MaxUsers,
                    BuyerEmail: existingUser.Email ?? email,
                    BuyerName: existingUser.FullName,
                    IsSamePlanContinuation: isSamePlanContinuation);
            }
        }

        public async Task ExecutePostCommitActionsAsync(
            CheckoutEvent checkoutEvent,
            Guid auditEventId,
            ProvisioningTransactionResult result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(checkoutEvent);
            ArgumentNullException.ThrowIfNull(result);

            if (result.IsNewUser)
            {
                // Req 4.2, 5.1, 5.4, 10.5: gera Token_Primeiro_Acesso APÓS commit e enfileira e-mail de boas-vindas
                // sem jamais registrar o token em log.
                var user = await _userManager.FindByIdAsync(result.UserId);
                if (user is null)
                {
                    _logger.LogError(
                        "ProvisioningService: usuário {UserId} não localizado pós-commit para geração de token.",
                        result.UserId);
                    return;
                }

                var firstAccessToken = await _userManager.GeneratePasswordResetTokenAsync(user);
                var queuedToken = _payloadProtector is not null
                    ? _payloadProtector.ProtectToken(firstAccessToken)
                    : firstAccessToken;

                _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                    Gateway: checkoutEvent.Gateway,
                    ExternalOrderId: checkoutEvent.ExternalOrderId,
                    EmailType: CheckoutEmailType.Welcome,
                    RecipientEmail: result.BuyerEmail,
                    RecipientName: result.BuyerName,
                    PlanName: result.PlanName,
                    ActivatedAtUtc: result.ActivatedAtUtc,
                    QuotaDocuments: result.QuotaDocuments,
                    MaxUsers: result.MaxUsers,
                    FirstAccessToken: queuedToken,
                    AuditEventId: auditEventId));
            }
            else if (result.WasReactivated)
            {
                // Req 6.6: verifica status Active após reativação e envia e-mail de notificação de reativação
                var sub = await _db.PlanSubscriptions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == result.TenantId && s.Status == SubscriptionStatus.Active, cancellationToken);

                if (sub is not null)
                {
                    _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                        Gateway: checkoutEvent.Gateway,
                        ExternalOrderId: checkoutEvent.ExternalOrderId,
                        EmailType: CheckoutEmailType.Reactivation,
                        RecipientEmail: result.BuyerEmail,
                        RecipientName: result.BuyerName,
                        PlanName: result.PlanName,
                        ActivatedAtUtc: result.ActivatedAtUtc,
                        QuotaDocuments: result.QuotaDocuments,
                        MaxUsers: result.MaxUsers,
                        AuditEventId: auditEventId));
                }
            }
            else if (!result.IsSamePlanContinuation)
            {
                // Req 5.2: e-mail de confirmação de upgrade
                _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                    Gateway: checkoutEvent.Gateway,
                    ExternalOrderId: checkoutEvent.ExternalOrderId,
                    EmailType: CheckoutEmailType.UpgradeConfirmation,
                    RecipientEmail: result.BuyerEmail,
                    RecipientName: result.BuyerName,
                    PlanName: result.PlanName,
                    ActivatedAtUtc: result.ActivatedAtUtc,
                    QuotaDocuments: result.QuotaDocuments,
                    MaxUsers: result.MaxUsers,
                    AuditEventId: auditEventId));
            }
        }

        public async Task<(bool Found, string? Error)> ResendFirstAccessAsync(
            string userEmailOrId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(userEmailOrId))
            {
                return (false, "Identificador de usuário não informado.");
            }

            var trimmed = userEmailOrId.Trim();
            var user = await _userManager.FindByIdAsync(trimmed)
                ?? await _userManager.FindByEmailAsync(trimmed);

            if (user is null || !user.IsActive || string.IsNullOrWhiteSpace(user.Email))
            {
                return (false, "Usuário não encontrado.");
            }

            var tenantId = string.IsNullOrWhiteSpace(user.TenantId) ? user.Id : user.TenantId;
            var sub = await _db.PlanSubscriptions
                .AsNoTracking()
                .Where(s => s.TenantId == tenantId)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            // Req 4.3, 5.5, 5.8: invalida tokens anteriores antes de emitir o novo token de uso único
            await _userManager.UpdateSecurityStampAsync(user);
            var freshToken = await _userManager.GeneratePasswordResetTokenAsync(user);
            var queuedFreshToken = _payloadProtector is not null
                ? _payloadProtector.ProtectToken(freshToken)
                : freshToken;
            var orderCorrelation = sub?.ExternalPaymentId ?? $"resend-{user.Id}";

            _jobScheduler.EnqueueEmail(new CheckoutEmailDispatchRequest(
                Gateway: _checkoutOptions.GetEffectiveDefaultGateway(),
                ExternalOrderId: orderCorrelation,
                EmailType: CheckoutEmailType.ResendFirstAccess,
                RecipientEmail: user.Email,
                RecipientName: user.FullName,
                PlanName: sub?.PlanType.ToString() ?? "Singular",
                ActivatedAtUtc: sub?.StartDate ?? DateTime.UtcNow,
                QuotaDocuments: sub?.QuotaDocuments,
                MaxUsers: sub?.MaxUsers,
                FirstAccessToken: queuedFreshToken,
                ResendNonce: Guid.NewGuid().ToString("N")));

            return (true, null);
        }

        internal static string? ResolveExternalPaymentId(CheckoutEvent checkoutEvent)
        {
            if (string.Equals(checkoutEvent.Gateway, GreennGatewayAdapter.CanonicalGatewayName, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(checkoutEvent.ExternalSubscriptionId))
                {
                    return checkoutEvent.ExternalSubscriptionId.Trim();
                }

                if (!string.IsNullOrWhiteSpace(checkoutEvent.ExternalOrderId))
                {
                    return checkoutEvent.ExternalOrderId.Trim();
                }

                return null;
            }

            // Kiwify (e demais gateways): preserva exatamente o comportamento anterior.
            return checkoutEvent.ExternalOrderId;
        }

        private async Task EnsureRoleExistsAsync(string roleName)
        {
            if (!await _roleManager.RoleExistsAsync(roleName))
            {
                await _roleManager.CreateAsync(new IdentityRole(roleName));
            }
        }

        private static int ResolveMaxUsers(CheckoutProductPlanMap mapping, CheckoutEvent checkoutEvent)
        {
            if (mapping.PlanType == PlanType.Empresa)
            {
                if (checkoutEvent.MaxUsers.HasValue && checkoutEvent.MaxUsers.Value > 0)
                    return checkoutEvent.MaxUsers.Value;

                if (mapping.DefaultMaxUsers.HasValue && mapping.DefaultMaxUsers.Value > 0)
                    return mapping.DefaultMaxUsers.Value;

                return 5;
            }

            return 0;
        }

        public static bool IsValidEmailFormat(string? email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return false;

            var trimmed = email.Trim();
            if (trimmed.Contains(' '))
                return false;

            var at = trimmed.IndexOf('@');
            if (at <= 0 || at != trimmed.LastIndexOf('@') || at >= trimmed.Length - 3)
                return false;

            var domain = trimmed[(at + 1)..];
            if (!domain.Contains('.') || domain.StartsWith('.') || domain.EndsWith('.'))
                return false;

            return MailAddress.TryCreate(trimmed, out _);
        }
    }
}
