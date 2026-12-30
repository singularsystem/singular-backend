using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SingularSystem.DTOs;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;

namespace SingularSystem.Services;

public class IssuerProfileService : IIssuerProfileService
{
    private readonly AppDbContext _context;
    private readonly IIssuerLogoStore _logoStore;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IConfiguration _configuration;
    private readonly ILogger<IssuerProfileService> _logger;

    public IssuerProfileService(
        AppDbContext context,
        IIssuerLogoStore logoStore,
        UserManager<ApplicationUser> userManager,
        IConfiguration configuration,
        ILogger<IssuerProfileService> logger)
    {
        _context = context;
        _logoStore = logoStore;
        _userManager = userManager;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<IssuerProfileResponse> GetProfileAsync(
        string userId,
        CancellationToken ct = default)
    {
        var profile = await _context.IssuerProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);

        if (profile == null)
        {
            var user = await _userManager.FindByIdAsync(userId);
            var defaultName = user?.FullName ?? user?.UserName ?? IssuerHeaderModelFactory.DefaultBrandName;

            return new IssuerProfileResponse(
                Id: Guid.Empty,
                DisplayName: defaultName,
                ProfessionalRegistration: null,
                Phone: null,
                Email: null,
                LogoUrl: null,
                UpdatedAt: DateTime.UtcNow);
        }

        string? logoUrl = null;
        if (!string.IsNullOrWhiteSpace(profile.LogoObjectKey))
        {
            logoUrl = _logoStore.GetPreviewUrl(profile.LogoObjectKey, TimeSpan.FromMinutes(60));
        }

        return new IssuerProfileResponse(
            Id: profile.Id,
            DisplayName: profile.DisplayName,
            ProfessionalRegistration: profile.ProfessionalRegistration,
            Phone: profile.Phone,
            Email: profile.Email,
            LogoUrl: logoUrl,
            UpdatedAt: profile.UpdatedAt);
    }

    public async Task<IssuerProfileResponse> UpsertProfileAsync(
        string userId,
        UpdateIssuerProfileRequest request,
        CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.DisplayName))
        {
            throw new ArgumentException("O nome de exibição (DisplayName) é obrigatório.", nameof(request));
        }

        var profile = await _context.IssuerProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);

        if (profile == null)
        {
            profile = new IssuerProfile
            {
                UserId = userId,
                DisplayName = request.DisplayName.Trim(),
                ProfessionalRegistration = string.IsNullOrWhiteSpace(request.ProfessionalRegistration) ? null : request.ProfessionalRegistration.Trim(),
                Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
                Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
                UpdatedAt = DateTime.UtcNow
            };
            _context.IssuerProfiles.Add(profile);
        }
        else
        {
            profile.DisplayName = request.DisplayName.Trim();
            profile.ProfessionalRegistration = string.IsNullOrWhiteSpace(request.ProfessionalRegistration) ? null : request.ProfessionalRegistration.Trim();
            profile.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim();
            profile.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
            profile.UpdatedAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync(ct);

        string? logoUrl = null;
        if (!string.IsNullOrWhiteSpace(profile.LogoObjectKey))
        {
            logoUrl = _logoStore.GetPreviewUrl(profile.LogoObjectKey, TimeSpan.FromMinutes(60));
        }

        return new IssuerProfileResponse(
            Id: profile.Id,
            DisplayName: profile.DisplayName,
            ProfessionalRegistration: profile.ProfessionalRegistration,
            Phone: profile.Phone,
            Email: profile.Email,
            LogoUrl: logoUrl,
            UpdatedAt: profile.UpdatedAt);
    }

    public async Task<IssuerLogoUploadResponse> UploadLogoAsync(
        string userId,
        IFormFile file,
        CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
        {
            throw new InvalidOperationException("Arquivo de logotipo ausente ou vazio.");
        }

        long maxBytes = LogoValidator.DefaultMaxBytes;
        if (long.TryParse(_configuration["Issuer:LogoMaxBytes"], out var cfgMax) && cfgMax > 0)
        {
            maxBytes = cfgMax;
        }

        if (file.Length > maxBytes)
        {
            throw new InvalidOperationException($"O logotipo excede o tamanho máximo permitido de {maxBytes} bytes.");
        }

        int minWidthPx = LogoValidator.DefaultMinWidthPx;
        if (int.TryParse(_configuration["Issuer:LogoMinWidthPx"], out var cfgMinW) && cfgMinW > 0)
        {
            minWidthPx = cfgMinW;
        }

        byte[] fileBytes;
        using (var ms = new MemoryStream())
        {
            await file.CopyToAsync(ms, ct);
            fileBytes = ms.ToArray();
        }

        var validation = LogoValidator.Validate(fileBytes, file.ContentType, maxBytes, minWidthPx);
        if (!validation.IsValid || validation.Logo == null)
        {
            throw new InvalidOperationException(validation.Error ?? "Logotipo inválido.");
        }

        var profile = await _context.IssuerProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);

        if (profile == null)
        {
            var user = await _userManager.FindByIdAsync(userId);
            var defaultName = user?.FullName ?? user?.UserName ?? IssuerHeaderModelFactory.DefaultBrandName;

            profile = new IssuerProfile
            {
                UserId = userId,
                DisplayName = defaultName,
                UpdatedAt = DateTime.UtcNow
            };
            _context.IssuerProfiles.Add(profile);
            await _context.SaveChangesAsync(ct);
        }

        var previousLogoKey = profile.LogoObjectKey;
        var objectKey = await _logoStore.SaveAsync(profile.Id, validation.Logo, ct);
        profile.LogoObjectKey = objectKey;
        profile.LogoContentType = validation.Logo.ContentType;
        profile.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(previousLogoKey) &&
            !string.Equals(previousLogoKey, objectKey, StringComparison.Ordinal))
        {
            try
            {
                await _logoStore.DeleteAsync(previousLogoKey, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao remover logotipo anterior {PreviousLogoKey} no S3.", previousLogoKey);
            }
        }

        _logger.LogInformation("Logotipo atualizado para o perfil de emissor do usuário {UserId}", userId);

        var previewUrl = _logoStore.GetPreviewUrl(objectKey, TimeSpan.FromMinutes(60));
        return new IssuerLogoUploadResponse(previewUrl);
    }
}
