using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SingularSystem.Configuration
{
    public static class DataProtectionStartupHelper
    {
        public static IDataProtectionBuilder ConfigurePersistentDataProtection(
            IServiceCollection services,
            IConfiguration configuration,
            IHostEnvironment environment)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(environment);

            var configuredDir = Environment.GetEnvironmentVariable("DATAPROTECTION_KEYS_DIR")
                ?? configuration["DataProtection:KeysDirectory"]
                ?? "/app/dataprotection-keys";

            var keysDirectory = new DirectoryInfo(configuredDir);
            var builder = services.AddDataProtection().SetApplicationName("SingularSystem");

            var dirExists = keysDirectory.Exists;
            if (!dirExists && environment.IsProduction())
            {
                throw new InvalidOperationException(
                    $"DataProtection fail-fast: diretório de chaves '{configuredDir}' não existe em Production.");
            }

            if (dirExists)
            {
                var probeFile = Path.Combine(keysDirectory.FullName, $".dp-write-check-{Guid.NewGuid():N}");
                try
                {
                    File.WriteAllText(probeFile, "ok");
                    File.Delete(probeFile);
                }
                catch (Exception ex) when (environment.IsProduction())
                {
                    throw new InvalidOperationException(
                        $"DataProtection fail-fast: diretório de chaves '{configuredDir}' não é gravável em Production.",
                        ex);
                }
                catch
                {
                    // Non-production fallback allows ephemeral keys if directory is read-only locally.
                    return builder;
                }

                builder.PersistKeysToFileSystem(keysDirectory);
            }

            var certPath = configuration["DataProtection:CertificatePath"];
            if (!string.IsNullOrWhiteSpace(certPath))
            {
                var certPassword = configuration["DataProtection:CertificatePassword"];
                var cert = string.IsNullOrEmpty(certPassword)
                    ? new X509Certificate2(certPath)
                    : new X509Certificate2(certPath, certPassword);
                builder.ProtectKeysWithCertificate(cert);
            }

            return builder;
        }
    }
}
