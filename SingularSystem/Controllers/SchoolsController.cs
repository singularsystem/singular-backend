using SingularSystem.Authorization;
using SingularSystem.DTOs.Schools;
using SingularSystem.Mappers;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace SingularSystem.Controllers
{
    [Authorize]
    [Route("api/v1/[controller]")]
    [ApiController]
    public class SchoolsController : BaseController
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly AppDbContext _appDbContext;
        private readonly ILogger<SchoolsController> _logger;
        private readonly NotificationService _notificationService;

        public SchoolsController(AppDbContext appDbContext, ILogger<SchoolsController> logger, UserManager<ApplicationUser> userManager, NotificationService notificationService)
        {
            _userManager = userManager;
            _appDbContext = appDbContext;
            _logger = logger;
            _notificationService = notificationService;
        }

        [Authorize(Policy = "AdminOrSecretary")]
        [PlanFeatureAuthorize("Publico")]
        [HttpPost]
        public async Task<IActionResult> CreateSchool([FromBody] SchoolRequest model)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return ValidationProblem();
                }

                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var user = await _userManager.FindByIdAsync(userId ?? string.Empty);

                if (user == null)
                    return Unauthorized(new ApiResponse<object> { Success = false, Message = "Usuário não encontrado." });

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                if (!isAdmin)
                {
                    if (TenantContext?.IsPrivatePlan == true)
                    {
                        return Forbid();
                    }

                    if (!Helpers.CityMatches(user.City, model.City) ||
                        !Helpers.StateMatches(user.State, model.State))
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new ApiResponse<object>
                        {
                            Success = false,
                            Message = "Sem permissão para criar escolas fora da cidade e estado do seu cadastro."
                        });
                    }
                }

                if (!string.IsNullOrEmpty(model.PrincipalID))
                {
                    var schoolInDatabase = await _appDbContext.Schools.FirstOrDefaultAsync(temp => temp.PrincipalID == model.PrincipalID);

                    if (schoolInDatabase != null)
                    {
                        return BadRequest(new ApiResponse<object>()
                        {
                            Success = false,
                            Message = "Um usuário não pode ser diretor em mais de uma escola. Escolha outro(a) diretor(a)"
                        });
                    }
                }

                var school = SchoolMapper.ToEntity(model);

                await _appDbContext.Schools.AddAsync(school);
                await _appDbContext.SaveChangesAsync();

                await _appDbContext.Logs.AddAsync(new Log
                {
                    LogLevel = Models.Enums.LogLevel.Info.ToString(),
                    Message = $"Escola criada com sucesso com ID {school.ID}",
                    Source = "SchoolsController",
                    UserID = Guid.Parse(userId!),
                    EntityType = "School",
                    EntityID = school.ID,
                    Details = "",
                    Action = "Create"
                });
                await _appDbContext.SaveChangesAsync();

                await _notificationService.CreateNotificationAdmins(
                    type: TypeNotification.System,
                    title: "Nova escola criada!",
                    message: $"Escola {model.Name} foi criada em {model.City} - {model.State}.",
                    actionURL: "api/v1/schools"
                );

                return StatusCode(201, new ApiResponse<object>()
                {
                    Success = true,
                    Message = "Escola criada com sucesso",
                    Data = new
                    {
                        school.ID
                    }
                });

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao criar escola");
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Ocorreu um erro ao criar escola"
                });
            }
        }

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> GetAllSchools([FromQuery] int page = 1, [FromQuery] int pageSize = 10, [FromQuery] string searchTerm = "", [FromQuery] string? state = null, [FromQuery] string? city = null)
        {
            try
            {
                const int maxPageSize = 50;
                pageSize = Math.Min(pageSize, maxPageSize);
                page = Math.Max(page, 1);
                var skip = (page - 1) * pageSize;

                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized();
                }

                var user = await _userManager.FindByIdAsync(userId);
                if (user == null)
                {
                    return Unauthorized();
                }

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                if (!isAdmin && TenantContext?.IsPrivatePlan == true)
                {
                    return Ok(new ApiResponse<List<SchoolResponse>>
                    {
                        Success = true,
                        Message = "Lista de escolas retornada com sucesso",
                        Data = new List<SchoolResponse>(),
                        Total = 0
                    });
                }

                if (!isAdmin && (string.IsNullOrWhiteSpace(user.City) || string.IsNullOrWhiteSpace(user.State)))
                {
                    return Ok(new ApiResponse<List<SchoolResponse>>
                    {
                        Success = true,
                        Message = "Lista de escolas retornada com sucesso",
                        Data = new List<SchoolResponse>(),
                        Total = 0
                    });
                }

                var query = _appDbContext.Schools.Include(s => s.Students)
                                                 .AsNoTracking()
                                                 .Where(s => s.Name.Contains(searchTerm));

                if (!string.IsNullOrEmpty(state))
                {
                    query = query.Where(s => s.State == state);
                }

                if (!string.IsNullOrEmpty(city))
                {
                    query = query.Where(s => s.City == city);
                }

                int totalSchools;
                List<School> schools;

                if (!isAdmin)
                {
                    var candidates = await query.OrderBy(u => u.CreatedAt).AsSplitQuery().ToListAsync();
                    var scoped = candidates
                        .Where(p => Helpers.CityMatches(p.City, user.City) && Helpers.StateMatches(p.State, user.State))
                        .ToList();
                    totalSchools = scoped.Count;
                    schools = scoped.Skip(skip).Take(pageSize).ToList();
                }
                else
                {
                    totalSchools = await query.CountAsync();
                    schools = await query.OrderBy(u => u.CreatedAt)
                                         .Skip(skip)
                                         .Take(pageSize)
                                         .AsSplitQuery()
                                         .ToListAsync();
                }

                if (schools.Count == 0)
                {
                    return Ok(new ApiResponse<List<SchoolResponse>>
                    {
                        Success = true,
                        Message = "Nenhuma escola foi cadastrada ainda",
                        Data = new List<SchoolResponse>(),
                        Total = totalSchools
                    });
                }

                var response = schools.Select(SchoolMapper.ToResponse).ToList();

                return Ok(new ApiResponse<List<SchoolResponse>>()
                {
                    Success = true,
                    Message = "Lista de escolas retornada com sucesso",
                    Data = response,
                    Total = totalSchools
                });
            }
            catch (Exception ex)
            {
                SingularSystem.Security.LogSanitizer.LogSanitizedException(_logger, "SchoolsController.GetSchools", ex);
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Ocorreu um erro ao retornar escolas.",
                    Data = new { TraceId = HttpContext?.TraceIdentifier }
                });
            }
        }

        [Authorize]
        [HttpGet("city/{city}")]
        public async Task<IActionResult> GetAllSchoolsByCity(string city, [FromQuery] string? state = null)
        {
            try
            {
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized();
                }

                var user = await _userManager.FindByIdAsync(userId);
                if (user == null)
                {
                    return Unauthorized();
                }

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                if (!isAdmin && (TenantContext?.IsPrivatePlan == true || !Helpers.CityMatches(user.City, city)))
                {
                    return Ok(new ApiResponse<List<SchoolResponse>>
                    {
                        Success = true,
                        Message = $"Nenhuma escola foi cadastrada ainda para a cidade {city}",
                        Data = new List<SchoolResponse>(),
                        Total = 0
                    });
                }

                var query = _appDbContext.Schools.Include(s => s.Students)
                                                 .AsNoTracking()
                                                 .AsSplitQuery()
                                                 .Where(temp => temp.City == city);

                if (!string.IsNullOrEmpty(state))
                {
                    query = query.Where(temp => temp.State == state);
                }

                var schools = await query.ToListAsync();

                if (!isAdmin)
                {
                    schools = schools
                        .Where(s => Helpers.CityMatches(s.City, user.City) && Helpers.StateMatches(s.State, user.State))
                        .ToList();
                }

                if (schools == null || schools.Count == 0)
                {
                    return Ok(new ApiResponse<object>()
                    {
                        Success = true,
                        Message = $"Nenhuma escola foi cadastrada ainda para a cidade {city}"
                    });
                }

                var response = schools.Select(SchoolMapper.ToResponse).ToList();

                return Ok(new ApiResponse<List<SchoolResponse>>()
                {
                    Success = true,
                    Message = "Lista de escolas retornada com sucesso",
                    Data = response,
                    Total = response.Count
                });
            }
            catch (Exception ex)
            {
                SingularSystem.Security.LogSanitizer.LogSanitizedException(_logger, "SchoolsController.GetSchools", ex);
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Ocorreu um erro ao retornar escolas.",
                    Data = new { TraceId = HttpContext?.TraceIdentifier }
                });
            }
        }

        [Authorize]
        [HttpGet("{id}")]
        public async Task<IActionResult> GetSchool(Guid id)
        {
            try
            {
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var user = !string.IsNullOrEmpty(userId) ? await _userManager.FindByIdAsync(userId) : null;
                if (user == null) return Unauthorized();

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                if (!isAdmin && TenantContext?.IsPrivatePlan == true)
                {
                    return Forbid();
                }

                var school = await _appDbContext.Schools.Include(s => s.Students).AsNoTracking().AsSplitQuery().FirstOrDefaultAsync(temp => temp.ID == id);

                if (school == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = $"Escola com ID {id} não encontrada"
                    });
                }

                if (!isAdmin && (!Helpers.CityMatches(user.City, school.City) || !Helpers.StateMatches(user.State, school.State)))
                {
                    return Forbid();
                }

                var schoolResponse = SchoolMapper.ToResponse(school);

                return Ok(new ApiResponse<SchoolResponse>()
                {
                    Success = true,
                    Message = "Escola retornada com sucesso",
                    Data = schoolResponse
                });
            }
            catch (Exception ex)
            {
                SingularSystem.Security.LogSanitizer.LogSanitizedException(_logger, "SchoolsController.GetSchool", ex);
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Ocorreu um erro ao retornar escola.",
                    Data = new { TraceId = HttpContext?.TraceIdentifier }
                });
            }
        }

        [Authorize(Roles = "Admin,Secretary,Principal,Coordinator")]
        [PlanFeatureAuthorize("Publico")]
        [HttpPut]
        public async Task<IActionResult> UpdateSchool([FromBody] SchoolUpdateRequest model)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return ValidationProblem();
                }

                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var user = !string.IsNullOrEmpty(userId) ? await _userManager.FindByIdAsync(userId) : null;
                if (user == null) return Unauthorized();

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                var school = await _appDbContext.Schools.FirstOrDefaultAsync(s => s.ID == model.ID);

                if (school == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = $"Escola com ID {model.ID} não encontrada"
                    });
                }

                if (!isAdmin)
                {
                    if (TenantContext?.IsPrivatePlan == true ||
                        !Helpers.CityMatches(user.City, school.City) ||
                        !Helpers.StateMatches(user.State, school.State) ||
                        !Helpers.CityMatches(user.City, model.City) ||
                        !Helpers.StateMatches(user.State, model.State))
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new ApiResponse<object>
                        {
                            Success = false,
                            Message = "Sem permissão para atualizar escolas fora do seu município/estado."
                        });
                    }
                }

                if (model.Name == school.Name && model.City == school.City && model.State == school.State && model.PrincipalID == school.PrincipalID)
                {
                    return Ok(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = "Nenhuma alteração foi feita pois os dados já estavam atualizados.",
                        Data = new
                        {
                            school.ID,
                            school.Name,
                            school.City
                        }
                    });
                }

                SchoolMapper.UpdateEntity(school, model);
                
                _appDbContext.Schools.Update(school);
                await _appDbContext.SaveChangesAsync();

                await _appDbContext.Logs.AddAsync(new Log
                {
                    LogLevel = Models.Enums.LogLevel.Info.ToString(),
                    Message = $"Escola atualizada com sucesso com ID {school.ID}",
                    Source = "SchoolsController",
                    UserID = Guid.Parse(userId!),
                    EntityType = "School",
                    EntityID = school.ID,
                    Details = "",
                    Action = "Update"
                });
                await _appDbContext.SaveChangesAsync();

                await _notificationService.CreateNotificationAdmins(
                    type: TypeNotification.System,
                    title: "Escola atualizada!",
                    message: $"Escola {model.Name} em {model.City} - {model.State} foi atualizada com sucesso!",
                    actionURL: "api/v1/schools"
                );

                return Ok(new ApiResponse<object>()
                {
                    Success = true,
                    Message = "Escola atualizada com sucesso",
                    Data = new
                    {
                        school.ID,
                        school.Name,
                        school.PrincipalID,
                        school.City
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao atualizar dados de escola");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Ocorreu um erro ao atualizar a escola"
                });
            }
        }

        [Authorize(Roles = "Admin,Secretary,Principal,Coordinator")]
        [PlanFeatureAuthorize("Publico")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeactivateSchool(Guid id, [FromQuery] bool confirmDeletion)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return ValidationProblem();
                }

                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var user = !string.IsNullOrEmpty(userId) ? await _userManager.FindByIdAsync(userId) : null;
                if (user == null) return Unauthorized();

                var roles = await _userManager.GetRolesAsync(user);
                var isAdmin = roles.Contains("Admin");

                if (!confirmDeletion)
                {
                    return BadRequest(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = "A confirmação da exclusão é obrigatória"
                    });
                }

                var school = await _appDbContext.Schools.IgnoreQueryFilters().Include(s => s.Students).FirstOrDefaultAsync(temp => temp.ID == id);

                if (school == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = $"Escola com ID {id} não encontrada"
                    });
                }

                if (!isAdmin &&
                    (TenantContext?.IsPrivatePlan == true ||
                     !Helpers.CityMatches(user.City, school.City) ||
                     !Helpers.StateMatches(user.State, school.State)))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new ApiResponse<object>
                    {
                        Success = false,
                        Message = "Sem permissão para desativar escolas fora do seu município/estado."
                    });
                }

                if (!school.IsActive)
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Success = false,
                        Message = "Esta escola já está desativada"
                    });
                }

                if (school.Students.Any())
                {
                    return BadRequest(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = "Não é possivel excluir escola com estudantes ativos"
                    });
                }

                school.IsActive = false;
                school.DeactivatedAt = DateTime.UtcNow;

                _appDbContext.Schools.Update(school);
                await _appDbContext.SaveChangesAsync();

                await _appDbContext.Logs.AddAsync(new Log
                {
                    LogLevel = Models.Enums.LogLevel.Info.ToString(),
                    Message = $"Escola desativada com sucesso com ID {school.ID}",
                    Source = "SchoolsController",
                    UserID = Guid.Parse(userId!),
                    EntityType = "School",
                    EntityID = school.ID,
                    Details = "",
                    Action = "Deactivate"
                });
                await _appDbContext.SaveChangesAsync();

                await _notificationService.CreateNotificationAdmins(
                    type: TypeNotification.System,
                    title: "Escola desativada",
                    message: $"Escola {school.Name} foi desativada com sucesso!",
                    actionURL: "api/v1/schools"
                );

                return Ok(new ApiResponse<object>()
                {
                    Success = true,
                    Message = "Escola desativada com sucesso"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Erro ao desativar escola com id {id}");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = $"Ocorreu um erro ao desativar a escola {id}"
                });
            }
        }
    }
}
