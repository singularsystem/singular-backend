using System;
using System.Collections.Generic;
using MailKit.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Extensions;
using SingularSystem.Services;
using Xunit;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage4AuthCookieAndSmtpTests
    {
        private sealed class FakeHostEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Production;
            public string ApplicationName { get; set; } = "SingularSystem";
            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private static MessageReceivedContext CreateMessageReceivedContext(HttpContext httpContext)
        {
            var scheme = new AuthenticationScheme("Bearer", "Bearer", typeof(JwtBearerHandler));
            return new MessageReceivedContext(httpContext, scheme, new JwtBearerOptions());
        }

        [Fact]
        public void ApplyAuthTokenFromCookie_reads_singular_auth_cookie_when_header_absent()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Headers.Cookie = $"{IdentityExtensions.AuthCookieName}=cookie-jwt-value";

            var ctx = CreateMessageReceivedContext(httpContext);
            IdentityExtensions.ApplyAuthTokenFromCookie(ctx);

            Assert.Equal("cookie-jwt-value", ctx.Token);
        }

        [Fact]
        public void ApplyAuthTokenFromCookie_ignores_query_string_access_token_on_signalr_hub()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Path = "/api/hub/notifications";
            httpContext.Request.QueryString = new QueryString("?access_token=leaked-query-jwt");

            var ctx = CreateMessageReceivedContext(httpContext);
            IdentityExtensions.ApplyAuthTokenFromCookie(ctx);

            Assert.Null(ctx.Token);
        }

        [Fact]
        public void ApplyAuthTokenFromCookie_prefers_authorization_header_over_cookie()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Headers.Authorization = "Bearer header-jwt-value";
            httpContext.Request.Headers.Cookie = $"{IdentityExtensions.AuthCookieName}=cookie-jwt-value";

            var ctx = CreateMessageReceivedContext(httpContext);
            IdentityExtensions.ApplyAuthTokenFromCookie(ctx);

            Assert.Null(ctx.Token); // JWT Bearer handler will read Authorization header
        }

        [Fact]
        public void SmtpEmailService_rejects_port_25_in_production()
        {
            var opts = Options.Create(new SmtpOptions
            {
                Host = "smtp.example.test",
                Port = 25,
                Username = "u",
                Password = "p",
                FromAddress = "noreply@example.test"
            });

            var service = new SmtpEmailService(
                opts,
                NullLogger<SmtpEmailService>.Instance,
                new FakeHostEnvironment { EnvironmentName = Environments.Production });

            Assert.Throws<InvalidOperationException>(() => service.ResolveSocketOptions());
        }

        [Fact]
        public void SmtpEmailService_uses_StartTls_for_587_and_SslOnConnect_for_465()
        {
            var env = new FakeHostEnvironment { EnvironmentName = Environments.Production };

            var svc587 = new SmtpEmailService(
                Options.Create(new SmtpOptions { Host = "smtp.example.test", Port = 587, FromAddress = "a@b.test" }),
                NullLogger<SmtpEmailService>.Instance,
                env);
            Assert.Equal(SecureSocketOptions.StartTls, svc587.ResolveSocketOptions());

            var svc465 = new SmtpEmailService(
                Options.Create(new SmtpOptions { Host = "smtp.example.test", Port = 465, FromAddress = "a@b.test" }),
                NullLogger<SmtpEmailService>.Instance,
                env);
            Assert.Equal(SecureSocketOptions.SslOnConnect, svc465.ResolveSocketOptions());
        }
    }
}
