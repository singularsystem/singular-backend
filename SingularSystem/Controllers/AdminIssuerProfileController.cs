using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using SingularSystem.DTOs;
using SingularSystem.Interfaces;
using SingularSystem.Models.Entities;

namespace SingularSystem.Controllers;

[Authorize(Policy = "AdminOnly")]
[ApiController]
[Route("api/v1/admin/users/{userId}/issuer-profile")]
public class AdminIssuerProfileController : BaseController
{
    private readonly IIssuerProfileService _service;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<AdminIssuerProfileController> _logger;

    public AdminIssuerProfileController(
        IIssuerProfileService service,
        UserManager<ApplicationUser> userManager,
        ILogger<AdminIssuerProfileController> logger)
    {
        _service = service;
        _userManager = userManager;
        _logger = logger;
    }

    private static bool IsValidUserIdFormat(string? userId)
        => !string.IsNullOrWhiteSpace(userId) && Guid.TryParse(userId, out _);

    [HttpGet]
    public async Task<ActionResult<IssuerProfileResponse>> GetProfile(
        string userId,
        CancellationToken ct)
    {
        if (!IsValidUserIdFormat(userId))
        {
            return BadRequest(new { message = "Formato do identificador de usuário inválido." });
        }

        var targetUser = await _userManager.FindByIdAsync(userId);
        if (targetUser == null)
        {
            return NotFound(new { message = "Usuário não encontrado." });
        }

        var response = await _service.GetProfileAsync(userId, ct);
        return Ok(response);
    }

    [HttpPut]
    [SingularSystem.Filters.AdminAudited("AdminUpdateIssuerProfile")]
    public async Task<ActionResult<IssuerProfileResponse>> UpdateProfile(
        string userId,
        [FromBody] UpdateIssuerProfileRequest request,
        CancellationToken ct)
    {
        if (!IsValidUserIdFormat(userId))
        {
            return BadRequest(new { message = "Formato do identificador de usuário inválido." });
        }

        if (string.Equals(userId, CurrentUserId, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Use os endpoints normais para gerenciar seu próprio perfil." });
        }

        var targetUser = await _userManager.FindByIdAsync(userId);
        if (targetUser == null)
        {
            return NotFound(new { message = "Usuário não encontrado." });
        }

        try
        {
            var response = await _service.UpsertProfileAsync(userId, request, ct);
            _logger.LogInformation("Admin {AdminId} atualizou o IssuerProfile do usuário {TargetUserId}", CurrentUserId, userId);
            return Ok(response);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("logo")]
    [SingularSystem.Filters.AdminAudited("AdminUploadIssuerLogo")]
    public async Task<ActionResult<IssuerLogoUploadResponse>> UploadLogo(
        string userId,
        IFormFile? file,
        CancellationToken ct)
    {
        if (!IsValidUserIdFormat(userId))
        {
            return BadRequest(new { message = "Formato do identificador de usuário inválido." });
        }

        if (string.Equals(userId, CurrentUserId, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Use os endpoints normais para gerenciar seu próprio perfil." });
        }

        var targetUser = await _userManager.FindByIdAsync(userId);
        if (targetUser == null)
        {
            return NotFound(new { message = "Usuário não encontrado." });
        }

        try
        {
            var response = await _service.UploadLogoAsync(userId, file!, ct);
            _logger.LogInformation("Admin {AdminId} atualizou o logotipo do IssuerProfile do usuário {TargetUserId}", CurrentUserId, userId);
            return Ok(response);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }
}
