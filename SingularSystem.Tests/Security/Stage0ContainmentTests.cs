using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SingularSystem.DTOs.NeckBook;
using SingularSystem.Extensions;
using SingularSystem.Hubs;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;
using File = System.IO.File;

namespace SingularSystem.Tests.Security
{
    public sealed class Stage0ContainmentTests
    {
        private sealed class FakeHostEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Production;
            public string ApplicationName { get; set; } = "SingularSystem";
            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private static string FindBackendRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "SingularSystem.sln")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Não foi possível localizar SingularSystem.sln.");
        }

        [Fact]
        public void NotificationHub_RequiresAuthorization_And_ExposesNoClientCallablePushMethods()
        {
            var hubType = typeof(NotificationHub);
            var authAttr = hubType.GetCustomAttribute<AuthorizeAttribute>(inherit: true);
            Assert.NotNull(authAttr);

            var declaredPublicMethods = hubType.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.Empty(declaredPublicMethods);
        }

        [Fact]
        public void Seeders_ShouldSeedDevelopmentFixtures_OnlyInDevelopment()
        {
            Assert.True(Seeders.ShouldSeedDevelopmentFixtures(new FakeHostEnvironment { EnvironmentName = Environments.Development }));
            Assert.False(Seeders.ShouldSeedDevelopmentFixtures(new FakeHostEnvironment { EnvironmentName = Environments.Production }));
            Assert.False(Seeders.ShouldSeedDevelopmentFixtures(new FakeHostEnvironment { EnvironmentName = Environments.Staging }));
        }

        [Fact]
        public void NeckBookPayloadAssembler_MinimizesMinorPii_OmitsCpfAddressParentNameAndSurname()
        {
            var assembler = new NeckBookPayloadAssembler();
            var student = new Student
            {
                ID = Guid.NewGuid(),
                FullName = "Maria Clara Silva",
                CPF = "12345678901",
                NameOfPersonResponsible = "João Silva Responsável",
                Address = "Rua das Flores, 999 - Centro",
                Serie = Serie.FirstYear
            };

            var form = new BookForm
            {
                StudentId = student.ID,
                Disciplina = Subject.Portuguese.ToString()
            };

            var payload = assembler.Assemble(form, student);
            var json = NeckBookPayloadAssembler.Serialize(payload);
            using var doc = JsonDocument.Parse(json);
            var sp = doc.RootElement.GetProperty("student_profile");

            Assert.Equal("Maria", sp.GetProperty("student_name").GetString());
            Assert.False(sp.TryGetProperty("cpf", out _));
            Assert.False(sp.TryGetProperty("parent_name", out _));
            Assert.False(sp.TryGetProperty("address", out _));
            Assert.DoesNotContain("12345678901", json);
            Assert.DoesNotContain("Rua das Flores", json);
            Assert.DoesNotContain("João Silva", json);
            Assert.DoesNotContain("Clara", json);
            Assert.DoesNotContain("Silva", json);
        }

        [Fact]
        public void StudentsController_DoesNotLogRawStudentRequestModel()
        {
            var repoRoot = FindBackendRepoRoot();
            var filePath = Path.Combine(repoRoot, "SingularSystem", "Controllers", "StudentsController.cs");
            var content = File.ReadAllText(filePath);

            Assert.DoesNotContain("{@Model}", content, StringComparison.Ordinal);
        }

        [Fact]
        public void AppSettings_LogLevels_AreNotDebugInBaseAndAreWarningInProduction()
        {
            var repoRoot = FindBackendRepoRoot();

            using var baseDoc = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(repoRoot, "SingularSystem", "appsettings.json")));
            var baseDefault = baseDoc.RootElement
                .GetProperty("Logging")
                .GetProperty("LogLevel")
                .GetProperty("Default")
                .GetString();
            Assert.Equal("Information", baseDefault);

            using var prodDoc = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(repoRoot, "SingularSystem", "appsettings.Production.json")));
            var prodDefault = prodDoc.RootElement
                .GetProperty("Logging")
                .GetProperty("LogLevel")
                .GetProperty("Default")
                .GetString();
            Assert.Equal("Warning", prodDefault);
        }

        [Fact]
        public void BrunoEnvironments_DoNotContainTrackedSecretFiles_AndHaveExampleTemplates()
        {
            var repoRoot = FindBackendRepoRoot();
            var envDir = Path.Combine(repoRoot, "bruno", "environments");

            Assert.False(File.Exists(Path.Combine(envDir, "Local.bru")));
            Assert.False(File.Exists(Path.Combine(envDir, "Producao.bru")));

            foreach (var template in new[] { "Local.example.bru", "Producao.example.bru" })
            {
                var path = Path.Combine(envDir, template);
                Assert.True(File.Exists(path), $"Template ausente: {template}");
                var lines = File.ReadAllLines(path);
                foreach (var secretKey in new[] { "webhookToken", "adminEmail", "adminPassword", "buyerEmail", "greennWebhookToken" })
                {
                    var line = lines.SingleOrDefault(l => l.TrimStart().StartsWith($"{secretKey}:", StringComparison.Ordinal));
                    Assert.NotNull(line);
                    var value = line!.Split(':', 2)[1].Trim();
                    Assert.Equal(string.Empty, value);
                }
            }
        }
    }
}
