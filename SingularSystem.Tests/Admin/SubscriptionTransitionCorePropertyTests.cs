using System.Collections.Generic;
using FsCheck;
using FsCheck.Xunit;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Services;

namespace SingularSystem.Tests.Admin
{
    public sealed class SubscriptionTransitionCorePropertyTests
    {
        private static readonly SubscriptionStatus[] AllStatuses =
        {
            SubscriptionStatus.Active,
            SubscriptionStatus.PastDue,
            SubscriptionStatus.Suspended,
            SubscriptionStatus.Cancelled
        };

        private static readonly HashSet<(SubscriptionStatus From, SubscriptionStatus To)> AdminMatrix = new()
        {
            (SubscriptionStatus.Active, SubscriptionStatus.Suspended),
            (SubscriptionStatus.PastDue, SubscriptionStatus.Suspended),
            (SubscriptionStatus.Suspended, SubscriptionStatus.Active),
            (SubscriptionStatus.PastDue, SubscriptionStatus.Active),
            (SubscriptionStatus.Active, SubscriptionStatus.Cancelled),
            (SubscriptionStatus.PastDue, SubscriptionStatus.Cancelled),
            (SubscriptionStatus.Suspended, SubscriptionStatus.Cancelled),
        };

        // Feature: modulo-5-painel-admin-plataforma, Property 3: A Matriz_Transicoes é a única fonte de transições permitidas pelo painel
        // Validates: Requirements 8.1, 8.5
        [Property(MaxTest = 100)]
        public Property Matriz_Transicoes_governs_all_admin_transitions(PositiveInt fromIdx, PositiveInt toIdx)
        {
            var current = AllStatuses[fromIdx.Get % AllStatuses.Length];
            var requested = AllStatuses[toIdx.Get % AllStatuses.Length];
            var core = new SubscriptionTransitionCore();

            var decision = core.Evaluate(current, requested, TransitionTrigger.AdminAction);
            var expectedAllowed = AdminMatrix.Contains((current, requested));

            var matchesAllowed = decision.Allowed == expectedAllowed;
            var statusConsistent = expectedAllowed
                ? decision.NewStatus == requested && string.IsNullOrEmpty(decision.DenialReason)
                : decision.NewStatus is null && !string.IsNullOrWhiteSpace(decision.DenialReason);

            return (matchesAllowed && statusConsistent).ToProperty()
                .Label($"({current} -> {requested}) allowed={decision.Allowed}, expected={expectedAllowed}, reason={decision.DenialReason}");
        }
    }
}
