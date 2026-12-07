using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.DTOs;
using SingularSystem.Interfaces;

namespace SingularSystem.Controllers;

[ApiController]
[Route("api/v1/issuer-profile")]
[Authorize]
public class IssuerProfileController : BaseController
{
    private readonly IIssuerProfileService _service;

    public IssuerProfileController(IIssuerProfileService service)
    {
        _service = service;
    }

    [HttpGet]
    public async Task<ActionResult<IssuerProfileResponse>> GetProfile(CancellationToken ct)
    {
        var response = await _service.GetProfileAsync(CurrentUserId, ct);
        return Ok(response);
    }

    [HttpPut]
    public async Task<ActionResult<IssuerProfileResponse>> UpdateProfile(
        [FromBody] UpdateIssuerProfileRequest request,
        CancellationToken ct)
    {
        try
        {
            var response = await _service.UpsertProfileAsync(CurrentUserId, request, ct);
            return Ok(response);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("logo")]
    public async Task<ActionResult<IssuerLogoUploadResponse>> UploadLogo(
        IFormFile? file,
        CancellationToken ct)
    {
        try
        {
            var response = await _service.UploadLogoAsync(CurrentUserId, file!, ct);
            return Ok(response);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }
}
