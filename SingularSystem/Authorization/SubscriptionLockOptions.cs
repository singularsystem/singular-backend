namespace SingularSystem.Authorization
{
    public static class SubscriptionLockOptions
    {
        // Templates de rota (AttributeRouteInfo.Template, normalizados em minúsculas, sem barra final).
        // Limitado a autenticação, users/me e aceite de termos de uso.
        public static readonly IReadOnlySet<string> ExemptRouteTemplates =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "api/v1/users/login",
                "api/v1/users/logout",
                "api/v1/users/me",
                "api/v1/users/resend-first-access",
                "api/v1/users/complete-first-access",
                "api/v1/users/first-access/resend",
                "api/v1/users/forgot-password",
                "api/v1/users/reset-password-with-token",
                "api/v1/terms/active",
                "api/v1/terms/active/status",
                "api/v1/terms/active/accept"
            };
    }
}
