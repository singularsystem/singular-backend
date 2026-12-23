using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace SingularSystem.Configuration
{
    /// <summary>
    /// Configura <see cref="ForwardedHeadersOptions"/> de forma segura:
    /// - Por padrão aceita apenas proxies em redes privadas RFC1918 + loopback (Docker / EasyPanel / Traefik),
    ///   rejeitando cabeçalhos X-Forwarded-For enviados diretamente por clientes públicos.
    /// - Permite sobrescrita explícita via <c>ForwardedHeaders:KnownProxies</c> e <c>ForwardedHeaders:KnownNetworks</c>.
    /// - Permite opt-in explícito para <c>ForwardedHeaders:TrustAllProxies=true</c> apenas quando estritamente necessário.
    /// </summary>
    internal static class ForwardedHeadersConfigurator
    {
        private static readonly (string Ip, int PrefixLength)[] DefaultTrustedNetworks =
        {
            ("127.0.0.0", 8),
            ("10.0.0.0", 8),
            ("172.16.0.0", 12),
            ("192.168.0.0", 16),
            ("::1", 128)
        };

        internal static void Configure(ForwardedHeadersOptions options, IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(configuration);

            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();

            var trustAll = string.Equals(
                configuration["ForwardedHeaders:TrustAllProxies"]?.Trim(),
                "true",
                StringComparison.OrdinalIgnoreCase);

            if (trustAll)
            {
                return;
            }

            var configuredProxies = ReadListValues(configuration, "ForwardedHeaders:KnownProxies");
            var configuredNetworks = ReadListValues(configuration, "ForwardedHeaders:KnownNetworks");
            var addedAny = false;

            foreach (var rawIp in configuredProxies)
            {
                if (IPAddress.TryParse(rawIp, out var ip))
                {
                    options.KnownProxies.Add(ip);
                    addedAny = true;
                }
            }

            foreach (var rawCidr in configuredNetworks)
            {
                if (TryParseNetwork(rawCidr, out var network))
                {
                    options.KnownNetworks.Add(network);
                    addedAny = true;
                }
            }

            if (!addedAny)
            {
                foreach (var (ipStr, prefixLength) in DefaultTrustedNetworks)
                {
                    options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(IPAddress.Parse(ipStr), prefixLength));
                }
            }
        }

        private static IEnumerable<string> ReadListValues(IConfiguration configuration, string key)
        {
            var section = configuration.GetSection(key);
            var children = section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
            if (children.Count > 0)
            {
                return children
                    .SelectMany(v => v!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            var single = configuration[key];
            if (string.IsNullOrWhiteSpace(single))
            {
                return Array.Empty<string>();
            }

            return single.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static bool TryParseNetwork(string cidr, out Microsoft.AspNetCore.HttpOverrides.IPNetwork network)
        {
            network = null!;
            var parts = cidr.Split('/', StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
            {
                return false;
            }

            if (!IPAddress.TryParse(parts[0], out var prefixIp))
            {
                return false;
            }

            if (!int.TryParse(parts[1], out var prefixLength))
            {
                return false;
            }

            var maxPrefix = prefixIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            if (prefixLength < 0 || prefixLength > maxPrefix)
            {
                return false;
            }

            network = new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefixIp, prefixLength);
            return true;
        }
    }
}
