using System;
using System.Collections.Generic;
using SingularSystem.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace SingularSystem.Controllers
{
    [Route("api/v1/[controller]")]
    [ApiController]
    public class IBGEController : ControllerBase
    {
        private static readonly HashSet<string> ValidBrazilianUfs = new(StringComparer.OrdinalIgnoreCase)
        {
            "AC", "AL", "AP", "AM", "BA", "CE", "DF", "ES", "GO",
            "MA", "MT", "MS", "MG", "PA", "PB", "PR", "PE", "PI",
            "RJ", "RN", "RS", "RO", "RR", "SC", "SP", "SE", "TO"
        };

        private readonly IIBGEService _ibgeService;
        private readonly ILogger<IBGEController> _logger;

        public IBGEController(IIBGEService ibgeService, ILogger<IBGEController> logger)
        {
            _ibgeService = ibgeService;
            _logger = logger;
        }

        [HttpGet("by-uf/{uf}")]
        [AllowAnonymous]
        [EnableRateLimiting("public-ibge")]
        public async Task<IResult> CitiesByUF(string uf)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(uf))
                {
                    return Results.BadRequest("UF é obrigatória");
                }

                var normalizedUf = uf.Trim().ToUpperInvariant();
                if (!ValidBrazilianUfs.Contains(normalizedUf))
                {
                    return Results.BadRequest("UF inválida.");
                }

                var cities = await _ibgeService.GetCitiesByState(normalizedUf);

                return Results.Ok(cities);
            }
            catch (ApplicationException ex)
            {
                _logger.LogInformation(ex.ToString());
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }
    }
}
