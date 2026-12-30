using System;
using System.Collections.Generic;
using System.IO;
using MailKit.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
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

        [Theory]
        [InlineData("api.singularsystem.com.br", ".singularsystem.com.br")]
        [InlineData("singularsystem.com.br", ".singularsystem.com.br")]
        [InlineData("localhost", null)]
        public void BuildAuthCookieOptionsCore_applies_domain_only_when_request_host_matches(string requestHost, string? expectedDomain)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AuthCookie:SameSite"] = "Lax",
                    ["AuthCookie:Domain"] = ".singularsystem.com.br"
                })
                .Build();

            var opts = UsersController.BuildAuthCookieOptionsCore(config, isHttps: true, requestHost: requestHost);

            Assert.True(opts.HttpOnly);
            Assert.True(opts.Secure);
            Assert.Equal(SameSiteMode.Lax, opts.SameSite);
            Assert.Equal(expectedDomain, opts.Domain);
        }

        [Fact]
        public void Dockerfile_healthcheck_sets_allowed_host_header()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? dockerfilePath = null;
            while (dir != null)
            {
                var c1 = Path.Combine(dir.FullName, "SingularSystem", "Dockerfile");
                if (File.Exists(c1)) { dockerfilePath = c1; break; }
                var c2 = Path.Combine(dir.FullName, "singular-backend", "SingularSystem", "Dockerfile");
                if (File.Exists(c2)) { dockerfilePath = c2; break; }
                dir = dir.Parent;
            }

            Assert.NotNull(dockerfilePath);
            var content = File.ReadAllText(dockerfilePath!);
            Assert.Contains("-H \"Host: api.singularsystem.com.br\"", content);
        }

        [Fact]
        public void Program_maps_healthcheck_as_allow_anonymous()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? programPath = null;
            while (dir != null)
            {
                var c1 = Path.Combine(dir.FullName, "SingularSystem", "Program.cs");
                if (File.Exists(c1)) { programPath = c1; break; }
                var c2 = Path.Combine(dir.FullName, "singular-backend", "SingularSystem", "Program.cs");
                if (File.Exists(c2)) { programPath = c2; break; }
                dir = dir.Parent;
            }

            Assert.NotNull(programPath);
            var content = File.ReadAllText(programPath!);
            Assert.Contains("app.MapHealthChecks(\"/health\").AllowAnonymous();", content);
        }
    }
}
