using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SingularSystem.Configuration;
using SingularSystem.Extensions;
using SingularSystem.Models.Entities;
using Xunit;

namespace SingularSystem.Tests
{
    public sealed class EdgeHardeningPhase3Tests
    {
        [Fact]
        public async Task IdentityPasswordPolicy_RejectsPasswordShorterThan8Chars_AndAccepts8OrMore()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase($"pwd-policy-{System.Guid.NewGuid()}"));
            services.AddIdentityHandlersAndStores()
                    .ConfigureIdentityOptions();

            var sp = services.BuildServiceProvider();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = "pwd@teste.com", Email = "pwd@teste.com" };

            var validator = userManager.PasswordValidators.First();

            var shortResult = await validator.ValidateAsync(userManager, user, "Aa1!234");
            Assert.False(shortResult.Succeeded);
            Assert.Contains(shortResult.Errors, e => e.Code == "PasswordTooShort");

            var validResult = await validator.ValidateAsync(userManager, user, "Aa1!2345");
            Assert.True(validResult.Succeeded);
        }

        [Fact]
        public void ForwardedHeadersConfigurator_DefaultsToPrivateNetworksAndLoopback()
        {
            var config = new ConfigurationBuilder().Build();
            var options = new ForwardedHeadersOptions();

            ForwardedHeadersConfigurator.Configure(options, config);

            Assert.Empty(options.KnownProxies);
            Assert.NotEmpty(options.KnownNetworks);
            Assert.Contains(options.KnownNetworks, n => n.Prefix.Equals(IPAddress.Parse("127.0.0.0")) && n.PrefixLength == 8);
            Assert.Contains(options.KnownNetworks, n => n.Prefix.Equals(IPAddress.Parse("10.0.0.0")) && n.PrefixLength == 8);
            Assert.Contains(options.KnownNetworks, n => n.Prefix.Equals(IPAddress.Parse("172.16.0.0")) && n.PrefixLength == 12);
            Assert.Contains(options.KnownNetworks, n => n.Prefix.Equals(IPAddress.Parse("192.168.0.0")) && n.PrefixLength == 16);
            Assert.Contains(options.KnownNetworks, n => n.Prefix.Equals(IPAddress.IPv6Loopback) && n.PrefixLength == 128);
        }

        [Fact]
        public void ForwardedHeadersConfigurator_UsesExplicitKnownProxiesAndNetworks_WhenConfigured()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ForwardedHeaders:KnownProxies:0"] = "203.0.113.10",
                    ["ForwardedHeaders:KnownNetworks:0"] = "198.51.100.0/24"
                })
                .Build();
            var options = new ForwardedHeadersOptions();

            ForwardedHeadersConfigurator.Configure(options, config);

            Assert.Single(options.KnownProxies);
            Assert.Equal(IPAddress.Parse("203.0.113.10"), options.KnownProxies[0]);
            Assert.Single(options.KnownNetworks);
            Assert.Equal(IPAddress.Parse("198.51.100.0"), options.KnownNetworks[0].Prefix);
            Assert.Equal(24, options.KnownNetworks[0].PrefixLength);
        }

        [Fact]
        public void ForwardedHeadersConfigurator_AllowsOptInTrustAllProxies()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ForwardedHeaders:TrustAllProxies"] = "true"
                })
                .Build();
            var options = new ForwardedHeadersOptions();

            ForwardedHeadersConfigurator.Configure(options, config);

            Assert.Empty(options.KnownProxies);
            Assert.Empty(options.KnownNetworks);
        }
    }
}
