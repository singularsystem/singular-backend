using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services
{
    public interface ICheckoutProductPlanResolver
    {
        Task<CheckoutProductPlanMap?> ResolveAsync(string gateway, string productId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Resolve o mapeamento <c>(Gateway, ProductId) -> PlanType/cotas/role</c> (Req 4.9, 4.10).
    /// Prioriza override por variável de ambiente <c>Checkout:ProductPlanMap</c> (JSON) e recorre
    /// à tabela <c>CheckoutProductPlanMaps</c> do banco de dados.
    /// </summary>
    public sealed class CheckoutProductPlanResolver : ICheckoutProductPlanResolver
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly AppDbContext _db;
        private readonly CheckoutOptions _options;

        public CheckoutProductPlanResolver(AppDbContext db, IOptions<CheckoutOptions> options)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _options = options?.Value ?? new CheckoutOptions();
        }

        public async Task<CheckoutProductPlanMap?> ResolveAsync(
            string gateway,
            string productId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(gateway) || string.IsNullOrWhiteSpace(productId))
            {
                return null;
            }

            var normalizedGateway = gateway.Trim();
            var normalizedProductId = productId.Trim();

            var fromEnv = TryResolveFromEnv(normalizedGateway, normalizedProductId);
            if (fromEnv is not null)
            {
                return fromEnv;
            }

            return await _db.CheckoutProductPlanMaps
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.Gateway == normalizedGateway && m.ProductId == normalizedProductId,
                    cancellationToken);
        }

        private CheckoutProductPlanMap? TryResolveFromEnv(string gateway, string productId)
        {
            if (string.IsNullOrWhiteSpace(_options.ProductPlanMap))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(_options.ProductPlanMap);
                var root = doc.RootElement;

                // Formato 1: objeto dicionário { "prod-id": "Standard" } ou { "prod-id": { ... } }
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (!string.Equals(prop.Name.Trim(), productId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            var planName = prop.Value.GetString();
                            if (Enum.TryParse<PlanType>(planName, ignoreCase: true, out var planType))
                            {
                                return BuildDefaultForPlan(gateway, productId, planType);
                            }
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            var mapped = ParseObjectEntry(prop.Value, gateway, productId);
                            if (mapped is not null)
                                return mapped;
                        }
                    }
                }
                // Formato 2: array de objetos [ { "gateway": "Kiwify", "productId": "...", "planType": "Standard", ... } ]
                else if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in root.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;

                        var itemGateway = item.TryGetProperty("gateway", out var g) && g.ValueKind == JsonValueKind.String
                            ? g.GetString()?.Trim()
                            : _options.GetEffectiveDefaultGateway();

                        var itemProductId = item.TryGetProperty("productId", out var p) && p.ValueKind == JsonValueKind.String
                            ? p.GetString()?.Trim()
                            : null;

                        if (string.Equals(itemGateway, gateway, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(itemProductId, productId, StringComparison.OrdinalIgnoreCase))
                        {
                            var mapped = ParseObjectEntry(item, gateway, productId);
                            if (mapped is not null)
                                return mapped;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Override malformado é ignorado sem interromper lookup no banco.
                return null;
            }

            return null;
        }

        private static CheckoutProductPlanMap? ParseObjectEntry(JsonElement elem, string gateway, string productId)
        {
            PlanType? planType = null;
            if (elem.TryGetProperty("planType", out var pt))
            {
                if (pt.ValueKind == JsonValueKind.String &&
                    Enum.TryParse<PlanType>(pt.GetString(), true, out var parsedStr))
                {
                    planType = parsedStr;
                }
                else if (pt.ValueKind == JsonValueKind.Number && pt.TryGetInt32(out var parsedInt) &&
                         Enum.IsDefined(typeof(PlanType), parsedInt))
                {
                    planType = (PlanType)parsedInt;
                }
            }

            if (planType is null)
                return null;

            var def = BuildDefaultForPlan(gateway, productId, planType.Value);

            if (elem.TryGetProperty("quotaDocuments", out var qd) && qd.ValueKind == JsonValueKind.Number && qd.TryGetInt32(out var qdVal))
                def.QuotaDocuments = qdVal;

            if (elem.TryGetProperty("defaultMaxUsers", out var mu) && mu.ValueKind == JsonValueKind.Number && mu.TryGetInt32(out var muVal))
                def.DefaultMaxUsers = muVal;

            if (elem.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                def.Role = r.GetString()!.Trim();

            if (elem.TryGetProperty("periodMonths", out var pm) && pm.ValueKind == JsonValueKind.Number && pm.TryGetInt32(out var pmVal) && pmVal > 0)
                def.PeriodMonths = pmVal;

            return def;
        }

        public static CheckoutProductPlanMap BuildDefaultForPlan(string gateway, string productId, PlanType planType) =>
            planType switch
            {
                PlanType.Standard => new CheckoutProductPlanMap
                {
                    Gateway = gateway,
                    ProductId = productId,
                    PlanType = PlanType.Standard,
                    QuotaDocuments = 5,
                    DefaultMaxUsers = 0,
                    Role = "AutonomousProfessional,Teacher",
                    PeriodMonths = 1
                },
                PlanType.Golden => new CheckoutProductPlanMap
                {
                    Gateway = gateway,
                    ProductId = productId,
                    PlanType = PlanType.Golden,
                    QuotaDocuments = 0,
                    DefaultMaxUsers = 0,
                    Role = "AutonomousProfessional,Teacher",
                    PeriodMonths = 1
                },
                PlanType.Empresa => new CheckoutProductPlanMap
                {
                    Gateway = gateway,
                    ProductId = productId,
                    PlanType = PlanType.Empresa,
                    QuotaDocuments = 0,
                    DefaultMaxUsers = 5,
                    Role = "SchoolAdmin",
                    PeriodMonths = 1
                },
                _ => new CheckoutProductPlanMap
                {
                    Gateway = gateway,
                    ProductId = productId,
                    PlanType = planType,
                    QuotaDocuments = 0,
                    DefaultMaxUsers = 0,
                    Role = "AutonomousProfessional,Teacher",
                    PeriodMonths = 1
                }
            };
    }
}
