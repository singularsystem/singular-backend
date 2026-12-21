using System;
using System.Collections.Generic;
using System.Linq;

namespace SingularSystem.Integrations.Checkout
{
    /// <summary>
    /// Seletor dinâmico de <see cref="ICheckoutGatewayAdapter"/> por nome de gateway (sem diferenciar maiúsculas — Req 5.1).
    /// Permite convivência simultânea de Kiwify e Greenn no controller, no job de processamento e no reprocessador.
    /// </summary>
    public interface ICheckoutGatewayAdapterSelector
    {
        /// <summary>
        /// Devolve o adapter cujo <see cref="ICheckoutGatewayAdapter.GatewayName"/> corresponde a <paramref name="gateway"/>
        /// (case-insensitive), ou <c>null</c> quando não registrado.
        /// </summary>
        ICheckoutGatewayAdapter? TryResolve(string? gateway);

        /// <summary>
        /// Devolve o adapter registrado para uma rota específica; lança <see cref="InvalidOperationException"/>
        /// caso o gateway não esteja registrado no container de DI.
        /// </summary>
        ICheckoutGatewayAdapter ResolveForRoute(string gatewayName);
    }

    public sealed class CheckoutGatewayAdapterSelector : ICheckoutGatewayAdapterSelector
    {
        private readonly Dictionary<string, ICheckoutGatewayAdapter> _adaptersByName;

        public CheckoutGatewayAdapterSelector(IEnumerable<ICheckoutGatewayAdapter> adapters)
        {
            ArgumentNullException.ThrowIfNull(adapters);

            _adaptersByName = new Dictionary<string, ICheckoutGatewayAdapter>(StringComparer.OrdinalIgnoreCase);
            foreach (var adapter in adapters)
            {
                if (adapter is null || string.IsNullOrWhiteSpace(adapter.GatewayName))
                {
                    continue;
                }

                _adaptersByName[adapter.GatewayName.Trim()] = adapter;
            }
        }

        public ICheckoutGatewayAdapter? TryResolve(string? gateway)
        {
            if (string.IsNullOrWhiteSpace(gateway))
            {
                return null;
            }

            return _adaptersByName.TryGetValue(gateway.Trim(), out var adapter)
                ? adapter
                : null;
        }

        public ICheckoutGatewayAdapter ResolveForRoute(string gatewayName)
        {
            var adapter = TryResolve(gatewayName);
            if (adapter is null)
            {
                throw new InvalidOperationException(
                    $"Nenhum ICheckoutGatewayAdapter registrado para o gateway '{gatewayName}'.");
            }

            return adapter;
        }
    }
}
