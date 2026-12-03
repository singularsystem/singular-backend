using System;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace SingularSystem.Security
{
    /// <summary>
    /// Serviço de cifragem em repouso para payloads brutos de checkout utilizando
    /// ASP.NET Core DataProtection (<see cref="IDataProtector"/>, configurado no Módulo 1 — Req 8.3, 10.4, Task 3.2).
    /// Garante autenticidade, IV único por operação e rotação automática de chaves sem env manual.
    /// </summary>
    public sealed class CheckoutPayloadProtector
    {
        public const string Purpose = "CheckoutAudit.Payload";

        private readonly IDataProtector _protector;

        public CheckoutPayloadProtector(IDataProtectionProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            _protector = provider.CreateProtector(Purpose);
        }

        public byte[] Protect(byte[] rawBody)
        {
            ArgumentNullException.ThrowIfNull(rawBody);
            return _protector.Protect(rawBody);
        }

        public byte[] ProtectString(string rawJson)
        {
            ArgumentNullException.ThrowIfNull(rawJson);
            return Protect(Encoding.UTF8.GetBytes(rawJson));
        }

        public byte[] Unprotect(byte[] encryptedPayload)
        {
            ArgumentNullException.ThrowIfNull(encryptedPayload);
            return _protector.Unprotect(encryptedPayload);
        }

        public string UnprotectToString(byte[] encryptedPayload)
        {
            var plainBytes = Unprotect(encryptedPayload);
            return Encoding.UTF8.GetString(plainBytes);
        }
    }
}
