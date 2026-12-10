using System;

namespace SingularSystem.Services.Antifraud
{
    /// <summary>
    /// Regra determinística de expiração da Retenção_Máxima de 12 meses (Req 13.1, 13.2, 13.3, Property 28):
    /// um registro expira se e somente se <c>referenceUtc.AddMonths(monthsToExpire) &lt;= nowUtc</c>.
    /// </summary>
    public static class RetentionPolicy
    {
        public const int DefaultMonthsToExpire = 12;

        public static bool IsExpired(DateTime referenceUtc, DateTime nowUtc, int monthsToExpire = DefaultMonthsToExpire)
        {
            var months = Math.Max(1, monthsToExpire);
            var normalizedRef = NormalizeUtc(referenceUtc);
            var normalizedNow = NormalizeUtc(nowUtc);
            return normalizedRef.AddMonths(months) <= normalizedNow;
        }

        public static DateTime NormalizeUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }
}
