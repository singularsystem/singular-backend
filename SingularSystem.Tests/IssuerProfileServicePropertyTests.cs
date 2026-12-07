using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SingularSystem.DTOs;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;

namespace SingularSystem.Tests;

public sealed class IssuerProfileServicePropertyTests
{
    private sealed class FakeLogoStore : IIssuerLogoStore
    {
        public int SaveCount { get; private set; }

        public Task<string> SaveAsync(Guid issuerProfileId, ValidatedLogo logo, CancellationToken ct = default)
        {
            SaveCount++;
            return Task.FromResult($"logos/{issuerProfileId}/{SaveCount}.png");
        }

        public Task<byte[]?> TryReadAsync(string objectKey, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);

        public string GetPreviewUrl(string objectKey, TimeSpan ttl)
            => $"https://example.local/{objectKey}";
    }

    private sealed class StubUserStore : IUserStore<ApplicationUser>
    {
        private readonly Dictionary<string, ApplicationUser> _users = new();

        public void Add(ApplicationUser user) => _users[user.Id] = user;

        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken)
        {
            _users[user.Id] = user;
            return Task.FromResult(IdentityResult.Success);
        }

        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken)
            => Task.FromResult(IdentityResult.Success);

        public void Dispose() { }

        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken)
        {
            _users.TryGetValue(userId, out var user);
            return Task.FromResult(user);
        }

        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken)
            => Task.FromResult<ApplicationUser?>(null);

        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken)
            => Task.FromResult(user.NormalizedUserName);

        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken)
            => Task.FromResult(user.Id);

        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken)
            => Task.FromResult(user.UserName);

        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken)
            => Task.FromResult(IdentityResult.Success);
    }

    private static (IssuerProfileService Service, AppDbContext Db, FakeLogoStore Store) CreateSut()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"issuer-profile-test-{Guid.NewGuid()}")
            .Options;
        var db = new AppDbContext(options);
        var store = new FakeLogoStore();
        var userStore = new StubUserStore();
        var userManager = new UserManager<ApplicationUser>(
            userStore,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Issuer:LogoMaxBytes"] = LogoValidator.DefaultMaxBytes.ToString(),
                ["Issuer:LogoMinWidthPx"] = LogoValidator.DefaultMinWidthPx.ToString(),
            })
            .Build();

        var service = new IssuerProfileService(
            db,
            store,
            userManager,
            config,
            NullLogger<IssuerProfileService>.Instance);

        return (service, db, store);
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static byte[] BuildPngHeaderBytes(int width, int height, int totalSize)
    {
        var size = Math.Max(24, totalSize);
        var bytes = new byte[size];
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        // Big-endian width at offset 16..19, height at 20..23
        bytes[16] = (byte)((width >> 24) & 0xFF);
        bytes[17] = (byte)((width >> 16) & 0xFF);
        bytes[18] = (byte)((width >> 8) & 0xFF);
        bytes[19] = (byte)(width & 0xFF);
        bytes[20] = (byte)((height >> 24) & 0xFF);
        bytes[21] = (byte)((height >> 16) & 0xFF);
        bytes[22] = (byte)((height >> 8) & 0xFF);
        bytes[23] = (byte)(height & 0xFF);
        return bytes;
    }

    // Feature: issuer-profile-onboarding, Property 1: Upsert preserva os dados informados
    // Validates: Requirements 1.3, 1.4
    [Property(MaxTest = 100)]
    public Property Upsert_preserves_submitted_data_on_create_and_update(
        NonEmptyString displayNameRaw,
        string? regRaw,
        string? phoneRaw,
        string? emailRaw,
        bool preExisting)
    {
        var displayName = displayNameRaw.Get;
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = "Profissional " + Guid.NewGuid().ToString("N")[..6];
        }

        var (service, db, _) = CreateSut();
        using (db)
        {
            var userId = Guid.NewGuid().ToString();

            if (preExisting)
            {
                db.IssuerProfiles.Add(new IssuerProfile
                {
                    UserId = userId,
                    DisplayName = "Nome Anterior",
                    ProfessionalRegistration = "CRP 00/0000",
                    Phone = "0000000000",
                    Email = "old@example.com",
                    UpdatedAt = DateTime.UtcNow.AddDays(-1)
                });
                db.SaveChanges();
            }

            var request = new UpdateIssuerProfileRequest(
                DisplayName: displayName,
                ProfessionalRegistration: regRaw,
                Phone: phoneRaw,
                Email: emailRaw);

            var response = service.UpsertProfileAsync(userId, request).GetAwaiter().GetResult();
            var stored = db.IssuerProfiles.AsNoTracking().FirstOrDefault(p => p.UserId == userId);

            var expectedDisplayName = displayName.Trim();
            var expectedReg = NormalizeOptional(regRaw);
            var expectedPhone = NormalizeOptional(phoneRaw);
            var expectedEmail = NormalizeOptional(emailRaw);

            var storedMatches = stored != null
                && stored.DisplayName == expectedDisplayName
                && stored.ProfessionalRegistration == expectedReg
                && stored.Phone == expectedPhone
                && stored.Email == expectedEmail;

            var responseMatches = response.DisplayName == expectedDisplayName
                && response.ProfessionalRegistration == expectedReg
                && response.Phone == expectedPhone
                && response.Email == expectedEmail;

            var singleRow = db.IssuerProfiles.Count(p => p.UserId == userId) == 1;

            return (storedMatches && responseMatches && singleRow).ToProperty();
        }
    }

    // Feature: issuer-profile-onboarding, Property 2: DisplayName vazio rejeita sem persistir
    // Validates: Requirements 1.5
    [Property(MaxTest = 100)]
    public Property Empty_or_whitespace_display_name_is_rejected_without_persisting(
        NonNegativeInt spaceCount,
        NonNegativeInt tabCount,
        bool useNull,
        bool preExisting)
    {
        var (service, db, _) = CreateSut();
        using (db)
        {
            var userId = Guid.NewGuid().ToString();
            const string originalName = "Perfil Original";

            if (preExisting)
            {
                db.IssuerProfiles.Add(new IssuerProfile
                {
                    UserId = userId,
                    DisplayName = originalName,
                    UpdatedAt = DateTime.UtcNow.AddHours(-1)
                });
                db.SaveChanges();
            }

            var countBefore = db.IssuerProfiles.Count();

            string invalidDisplayName = useNull
                ? null!
                : new string(' ', spaceCount.Get % 10) + new string('\t', tabCount.Get % 5);

            var request = new UpdateIssuerProfileRequest(
                DisplayName: invalidDisplayName,
                ProfessionalRegistration: "CRP 12/3456",
                Phone: "11999999999",
                Email: "test@example.com");

            bool threwArgumentException = false;
            try
            {
                service.UpsertProfileAsync(userId, request).GetAwaiter().GetResult();
            }
            catch (ArgumentException)
            {
                threwArgumentException = true;
            }

            var countAfter = db.IssuerProfiles.Count();
            var existingUnchanged = !preExisting
                || db.IssuerProfiles.AsNoTracking().Single(p => p.UserId == userId).DisplayName == originalName;

            return (threwArgumentException && countBefore == countAfter && existingUnchanged).ToProperty();
        }
    }

    // Feature: issuer-profile-onboarding, Property 3: Arquivo inválido rejeitado sem persistir
    // Validates: Requirements 1.7
    [Property(MaxTest = 100)]
    public Property Invalid_logo_file_is_rejected_without_persisting(
        NonNegativeInt caseSelector,
        NonNegativeInt widthSeed,
        NonNegativeInt extraBytesSeed)
    {
        var (service, db, store) = CreateSut();
        using (db)
        {
            var userId = Guid.NewGuid().ToString();
            const string initialLogoKey = "logos/existing/original.png";

            db.IssuerProfiles.Add(new IssuerProfile
            {
                UserId = userId,
                DisplayName = "Dra. Maria",
                LogoObjectKey = initialLogoKey,
                LogoContentType = "image/png",
                UpdatedAt = DateTime.UtcNow.AddHours(-1)
            });
            db.SaveChanges();

            byte[] payload;
            string contentType;
            int mode = caseSelector.Get % 3;

            if (mode == 0)
            {
                // Invalid magic header (not PNG nor JPEG)
                payload = new byte[64];
                payload[0] = 0x25; // '%' (PDF-like)
                payload[1] = 0x50;
                payload[2] = 0x44;
                payload[3] = 0x46;
                contentType = "application/pdf";
            }
            else if (mode == 1)
            {
                // Valid PNG header and width >= 300, but size > 2MB
                int oversized = (int)LogoValidator.DefaultMaxBytes + 1 + (extraBytesSeed.Get % 1024);
                payload = BuildPngHeaderBytes(400, 200, oversized);
                contentType = "image/png";
            }
            else
            {
                // Valid PNG header and size <= 2MB, but width < 300px
                int narrowWidth = 1 + (widthSeed.Get % (LogoValidator.DefaultMinWidthPx - 1));
                payload = BuildPngHeaderBytes(narrowWidth, 100, 64);
                contentType = "image/png";
            }

            using var stream = new MemoryStream(payload);
            IFormFile formFile = new FormFile(stream, 0, payload.Length, "file", "logo.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = contentType
            };

            bool threwInvalidOperation = false;
            try
            {
                service.UploadLogoAsync(userId, formFile).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                threwInvalidOperation = true;
            }

            var stored = db.IssuerProfiles.AsNoTracking().Single(p => p.UserId == userId);
            var keyUnchanged = stored.LogoObjectKey == initialLogoKey;
            var storeNotCalled = store.SaveCount == 0;

            return (threwInvalidOperation && keyUnchanged && storeNotCalled).ToProperty();
        }
    }
}
