using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SingularSystem.Configuration;
using SingularSystem.Controllers;
using SingularSystem.Domain.Access;
using SingularSystem.Domain.Plans;
using SingularSystem.Domain.Tenancy;
using SingularSystem.DTOs.Attachments;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using SingularSystem.Tests.TestHelpers;
using Xunit;

namespace SingularSystem.Tests
{
    public sealed class FilesControllerSecurityTests
    {
        private sealed class DummyTenantContext : ITenantContext
        {
            public string? TenantId { get; set; }
            public bool IsPrivatePlan { get; set; }
            public PlanSubscription? Subscription => null;
        }

        private sealed class DummyFileStorageService : IFileStorageService
        {
            public Task<bool> DeleteFile(Guid id) => Task.FromResult(true);
            public Task<List<Models.Entities.File>> GetAllFiles(int page, int pageSize) => Task.FromResult(new List<Models.Entities.File>());
            public Task<Models.Entities.File> GetFileByID(Guid id) => Task.FromResult(new Models.Entities.File());
            public Task<Models.Entities.File> GetFileByFileName(string fileName) => Task.FromResult(new Models.Entities.File());
            public Task<List<Attachment>> GetFilesByStudent(Guid studentID) => Task.FromResult(new List<Attachment>());
            public Task<Guid> SaveFileInDatabase(IFormFile file) => Task.FromResult(Guid.NewGuid());
        }

        private static IFormFile CreateFormFile(string fileName, string contentType, long length)
        {
            var payload = length > 0 && length <= 4096
                ? new byte[length]
                : Array.Empty<byte>();
            var stream = new MemoryStream(payload);
            return new FormFile(stream, 0, length, "Files", fileName)
            {
                Headers = new HeaderDictionary(),
                ContentType = contentType
            };
        }

        private static async Task<(FilesController Controller, AppDbContext Db)> CreateControllerAsync(
            string userId,
            string role,
            ITenantContext tenantContext,
            AppDbContext? existingDb = null)
        {
            var db = existingDb ?? PdfServiceTestFactory.CreateDbContext();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase($"files-sec-{Guid.NewGuid()}"));
            services.AddIdentity<ApplicationUser, IdentityRole>()
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();
            services.AddSingleton<IStudentAccessPolicy, StudentAccessPolicy>();
            services.AddSingleton(tenantContext);

            var sp = services.BuildServiceProvider();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();

            if (!await roleManager.RoleExistsAsync(role))
            {
                await roleManager.CreateAsync(new IdentityRole(role));
            }

            var appUser = new ApplicationUser
            {
                Id = userId,
                UserName = userId,
                Email = $"{userId}@test.com",
                TenantId = tenantContext.TenantId
            };
            await userManager.CreateAsync(appUser);
            await userManager.AddToRoleAsync(appUser, role);

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3BucketAccessKey"] = "dummy-key",
                ["S3BucketSecretKey"] = "dummy-secret",
                ["S3BucketName"] = "dummy-bucket"
            }).Build();

            var controller = new FilesController(
                db,
                NullLogger<FilesController>.Instance,
                new DummyFileStorageService(),
                config);

            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, appUser.Id),
                new Claim(ClaimTypes.Role, role)
            }, "TestAuth"));

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = principal,
                    RequestServices = sp
                }
            };

            return (controller, db);
        }

        private static string FindBackendProjectDirectory()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var direct = Path.Combine(dir.FullName, "SingularSystem", "appsettings.json");
                if (System.IO.File.Exists(direct))
                {
                    return Path.GetDirectoryName(direct)!;
                }

                var nested = Path.Combine(dir.FullName, "singular-backend", "SingularSystem", "appsettings.json");
                if (System.IO.File.Exists(nested))
                {
                    return Path.GetDirectoryName(nested)!;
                }

                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate SingularSystem project directory containing appsettings.json");
        }

        [Fact]
        public async Task UploadFiles_Returns403_WhenStudentBelongsToAnotherTenant()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-B",
                City = "São Paulo",
                State = "SP"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-sec-A", "Secretary", tenantContext, db);

            var request = new AttachmentRequest
            {
                StudentID = studentId,
                Files = new List<IFormFile> { CreateFormFile("laudo.pdf", "application/pdf", 128) }
            };

            var result = await controller.UploadFiles(request);

            var objectResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(objectResult.Value);
            Assert.False(body.Success);
            Assert.Equal("Você não tem permissão para acessar este documento.", body.Message);
            Assert.Empty(db.Attachments);
        }

        [Fact]
        public async Task UploadStudentFiles_Returns403_WhenStudentBelongsToAnotherTenant()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-B",
                City = "São Paulo",
                State = "SP"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var request = new AttachmentRequest
            {
                StudentID = studentId,
                Files = new List<IFormFile> { CreateFormFile("laudo.pdf", "application/pdf", 128) }
            };

            var result = await controller.UploadStudentFiles(request);

            var objectResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(objectResult.Value);
            Assert.False(body.Success);
            Assert.Equal("Você não tem permissão para acessar este documento.", body.Message);
            Assert.Empty(db.Attachments);
        }

        [Theory]
        [InlineData("malware.exe", "application/octet-stream")]
        [InlineData("pagina.html", "text/html")]
        [InlineData("falso.pdf", "text/html")]
        public async Task UploadStudentFiles_Returns400_WhenExtensionOrMimeIsDisallowed(string fileName, string contentType)
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-A",
                City = "São Paulo",
                State = "SP"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var request = new AttachmentRequest
            {
                StudentID = studentId,
                Files = new List<IFormFile> { CreateFormFile(fileName, contentType, 256) }
            };

            var result = await controller.UploadStudentFiles(request);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            var body = Assert.IsType<ApiResponse<object>>(badRequest.Value);
            Assert.False(body.Success);
            Assert.Empty(db.Attachments);
        }

        [Fact]
        public async Task UploadStudentFiles_Returns400_WhenFileExceeds10Mb()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-A",
                City = "São Paulo",
                State = "SP"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var request = new AttachmentRequest
            {
                StudentID = studentId,
                Files = new List<IFormFile>
                {
                    CreateFormFile("grande.pdf", "application/pdf", FilesController.MaxUploadFileSizeBytes + 1)
                }
            };

            var result = await controller.UploadStudentFiles(request);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            var body = Assert.IsType<ApiResponse<object>>(badRequest.Value);
            Assert.False(body.Success);
            Assert.Contains("10 MB", body.Message);
            Assert.Empty(db.Attachments);
        }

        [Fact]
        public async Task UploadStudentFiles_Returns400_WhenFileIsEmpty()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-A",
                City = "São Paulo",
                State = "SP"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var request = new AttachmentRequest
            {
                StudentID = studentId,
                Files = new List<IFormFile> { CreateFormFile("vazio.pdf", "application/pdf", 0) }
            };

            var result = await controller.UploadStudentFiles(request);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            var body = Assert.IsType<ApiResponse<object>>(badRequest.Value);
            Assert.False(body.Success);
            Assert.Empty(db.Attachments);
        }

        [Theory]
        [InlineData("../../evil.pdf", "application/pdf", "evil.pdf", ".pdf")]
        [InlineData(@"C:\temp\laudo.png", "image/png", "laudo.png", ".png")]
        [InlineData("relatorio.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "relatorio.docx", ".docx")]
        [InlineData("foto.JPG", "image/jpeg", "foto.JPG", ".jpg")]
        public void ValidateUploadFile_And_BuildSafeS3Key_SanitizePathTraversal_AndAllowValidTypes(
            string inputName,
            string contentType,
            string expectedSafeName,
            string expectedExt)
        {
            var file = CreateFormFile(inputName, contentType, 512);
            var validation = FilesController.ValidateUploadFile(file);

            Assert.True(validation.IsValid);
            Assert.Null(validation.ErrorMessage);
            Assert.Equal(expectedSafeName, validation.SafeFileName);
            Assert.Equal(expectedExt, validation.SafeExtension);
            Assert.DoesNotContain("..", validation.SafeFileName);
            Assert.DoesNotContain("/", validation.SafeFileName);
            Assert.DoesNotContain("\\", validation.SafeFileName);

            var studentId = Guid.NewGuid();
            var studentKey = FilesController.BuildSafeS3Key(studentId, validation.SafeExtension);
            Assert.StartsWith($"{studentId}/", studentKey);
            Assert.EndsWith(expectedExt, studentKey);
            Assert.DoesNotContain("..", studentKey);
            Assert.DoesNotContain(Path.GetFileNameWithoutExtension(expectedSafeName), studentKey);

            var flatKey = FilesController.BuildSafeS3Key(null, validation.SafeExtension);
            Assert.DoesNotContain("/", flatKey);
            Assert.EndsWith(expectedExt, flatKey);
            Assert.DoesNotContain("..", flatKey);
        }

        [Fact]
        public async Task DeleteFile_Returns403_WhenAttachmentBelongsToAnotherTenant()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var studentId = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();

            db.Students.Add(new Student
            {
                ID = studentId,
                TenantId = "tenant-B",
                City = "São Paulo",
                State = "SP"
            });
            db.Attachments.Add(new Attachment
            {
                ID = attachmentId,
                StudentID = studentId,
                FileName = "sigiloso.pdf",
                S3Key = $"{studentId}/{Guid.NewGuid()}.pdf",
                S3Bucket = "dummy-bucket",
                Url = "https://dummy-bucket.s3.amazonaws.com/key"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var result = await controller.DeleteFile(attachmentId, confirmDeletion: true);

            var objectResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(objectResult.Value);
            Assert.False(body.Success);
            Assert.Equal("Você não tem permissão para acessar este documento.", body.Message);
            Assert.NotNull(await db.Attachments.FindAsync(attachmentId));
        }

        [Fact]
        public async Task DeleteFile_Returns403_WhenOrphanAttachmentAndCallerIsNotAdmin()
        {
            var db = PdfServiceTestFactory.CreateDbContext();
            var attachmentId = Guid.NewGuid();

            db.Attachments.Add(new Attachment
            {
                ID = attachmentId,
                StudentID = null,
                FileName = "orfao.pdf",
                S3Key = $"{Guid.NewGuid()}.pdf",
                S3Bucket = "dummy-bucket",
                Url = "https://dummy-bucket.s3.amazonaws.com/key"
            });
            await db.SaveChangesAsync();

            var tenantContext = new DummyTenantContext { IsPrivatePlan = true, TenantId = "tenant-A" };
            var (controller, _) = await CreateControllerAsync("user-prin-A", "Principal", tenantContext, db);

            var result = await controller.DeleteFile(attachmentId, confirmDeletion: true);

            var objectResult = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
            var body = Assert.IsType<ApiResponse<object>>(objectResult.Value);
            Assert.False(body.Success);
            Assert.Equal("Você não tem permissão para acessar este documento.", body.Message);
            Assert.NotNull(await db.Attachments.FindAsync(attachmentId));
        }

        [Fact]
        public void GetFileById_And_GetFileByName_RequireAdminOnlyPolicy()
        {
            var methods = typeof(FilesController)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.Name == nameof(FilesController.GetFile))
                .ToList();

            Assert.Equal(2, methods.Count);
            Assert.Contains(methods, m => m.GetParameters().SingleOrDefault()?.ParameterType == typeof(Guid));
            Assert.Contains(methods, m => m.GetParameters().SingleOrDefault()?.ParameterType == typeof(string));

            foreach (var method in methods)
            {
                var authorizeAttributes = method.GetCustomAttributes<AuthorizeAttribute>().ToList();
                Assert.Contains(authorizeAttributes, attr => string.Equals(attr.Policy, "AdminOnly", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void AppSettings_ProductionAndBase_DoNotContainHardcodedIntegrationApiKey()
        {
            var projectDir = FindBackendProjectDirectory();

            foreach (var fileName in new[] { "appsettings.json", "appsettings.Production.json" })
            {
                var json = System.IO.File.ReadAllText(Path.Combine(projectDir, fileName));
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("IntegrationSettings", out var section) &&
                    section.TryGetProperty("ApiKey", out var apiKeyProp))
                {
                    var value = apiKeyProp.GetString();
                    Assert.True(
                        string.IsNullOrWhiteSpace(value),
                        $"{fileName} não deve conter IntegrationSettings:ApiKey preenchida.");
                }
            }

            var devJson = System.IO.File.ReadAllText(Path.Combine(projectDir, "appsettings.Development.json"));
            using (var devDoc = JsonDocument.Parse(devJson))
            {
                static bool IsPlaceholderOrEmpty(string? v) =>
                    string.IsNullOrWhiteSpace(v)
                    || v.StartsWith("DEV_", StringComparison.Ordinal)
                    || v.StartsWith("DUMMY_", StringComparison.Ordinal)
                    || v.StartsWith("REPLACE_", StringComparison.Ordinal)
                    || v.StartsWith("dev-", StringComparison.OrdinalIgnoreCase);

                if (devDoc.RootElement.TryGetProperty("IntegrationSettings", out var devInt)
                    && devInt.TryGetProperty("ApiKey", out var devApiKey))
                {
                    Assert.True(IsPlaceholderOrEmpty(devApiKey.GetString()),
                        "appsettings.Development.json não deve conter IntegrationSettings:ApiKey real.");
                }

                if (devDoc.RootElement.TryGetProperty("JWTSecret", out var devJwt))
                {
                    Assert.True(IsPlaceholderOrEmpty(devJwt.GetString()),
                        "appsettings.Development.json não deve conter JWTSecret real.");
                }

                if (devDoc.RootElement.TryGetProperty("Smtp", out var devSmtp)
                    && devSmtp.TryGetProperty("Password", out var devSmtpPass))
                {
                    Assert.True(IsPlaceholderOrEmpty(devSmtpPass.GetString()),
                        "appsettings.Development.json não deve conter Smtp:Password real.");
                }
            }

            var configMissingKey = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=singular_test",
                ["JWTSecret"] = "a_very_secret_key_32_bytes_long_minimum!",
                ["JwtIssuer"] = "SingularSystem",
                ["JwtAudience"] = "SingularSystem",
                ["S3BucketAccessKey"] = "key",
                ["S3BucketSecretKey"] = "secret",
                ["S3BucketName"] = "bucket",
                ["S3SignedDocumentsBucketName"] = "signed-bucket",
                ["NeckSign:BaseUrl"] = "https://api.necksign.com",
                ["NeckSign:ApiKey"] = "nk_test",
                ["NeckSign:WebhookSecret"] = "whsec_test",
                ["NeckSign:WebhookUrl"] = "https://app.singularsystem.com.br/api/v1/necksign/webhook",
                ["Smtp:Host"] = "smtp.test.com",
                ["Smtp:Port"] = "587",
                ["Smtp:Username"] = "smtp_user",
                ["Smtp:Password"] = "smtp_pass",
                ["Smtp:FromAddress"] = "noreply@singularsystem.com.br",
                ["IntegrationSettings:ApiKey"] = "",
                ["PublicValidation:BaseUrl"] = "https://app.singularsystem.com.br",
                ["Checkout:Kiwify:WebhookToken"] = "kiwify_test",
                ["Checkout:Greenn:WebhookToken"] = "greenn_test"
            }).Build();

            var validation = ConfigValidator.Validate(configMissingKey);
            Assert.False(validation.IsValid);
            Assert.Contains("IntegrationSettings:ApiKey", validation.MissingOrInvalidKeys);
        }
    }
}
