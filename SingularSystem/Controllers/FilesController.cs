using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using SingularSystem.Domain.Storage;
using SingularSystem.DTOs.Attachments;
using SingularSystem.DTOs.Files;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace SingularSystem.Controllers
{
    [Route("api/v1/[controller]")]
    [ApiController]
    public class FilesController : BaseController
    {
        private readonly AppDbContext _appDbContext;
        private readonly ILogger<FilesController> _logger;
        private readonly IFileStorageService _fileStorageService;
        private readonly string _accessKey;
        private readonly string _secretKey;
        private readonly string _bucketName;
        private readonly IConfiguration _configuration;
        private readonly IFileContentInspector _fileContentInspector;


        public FilesController(
            AppDbContext appDbContext,
            ILogger<FilesController> logger,
            IFileStorageService fileStorageService,
            IConfiguration configuration,
            IFileContentInspector? fileContentInspector = null)
        {
            _appDbContext = appDbContext;
            _logger = logger;
            _fileStorageService = fileStorageService;
            _accessKey = configuration["S3BucketAccessKey"]!;
            _secretKey = configuration["S3BucketSecretKey"]!;
            _bucketName = configuration["S3BucketName"]!;
            _configuration = configuration;
            _fileContentInspector = fileContentInspector ?? new MagicByteFileContentInspector();
        }

        internal const long MaxUploadFileSizeBytes = 10 * 1024 * 1024;

        private static readonly Dictionary<string, string> AllowedUploadMimeByExtension = new(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png"
        };

        internal static string SanitizeDisplayFileName(string? rawFileName)
        {
            if (string.IsNullOrWhiteSpace(rawFileName))
            {
                return "arquivo";
            }

            var normalized = rawFileName.Replace('\\', '/');
            var fileName = Path.GetFileName(normalized);
            var cleaned = new string(fileName.Where(c => !char.IsControl(c)).ToArray()).Trim();

            if (string.IsNullOrWhiteSpace(cleaned) || cleaned == "." || cleaned == "..")
            {
                return "arquivo";
            }

            return cleaned;
        }

        internal static (bool IsValid, string? ErrorMessage, string SafeFileName, string SafeExtension) ValidateUploadFile(IFormFile? file)
        {
            if (file == null || file.Length <= 0)
            {
                return (false, "Arquivo vazio não é permitido.", string.Empty, string.Empty);
            }

            if (file.Length > MaxUploadFileSizeBytes)
            {
                return (false, "O arquivo excede o limite máximo permitido de 10 MB.", string.Empty, string.Empty);
            }

            var safeFileName = SanitizeDisplayFileName(file.FileName);
            var ext = Path.GetExtension(safeFileName);

            if (string.IsNullOrWhiteSpace(ext) || !AllowedUploadMimeByExtension.TryGetValue(ext, out var expectedMime))
            {
                return (false, "Tipo de arquivo não permitido. Formatos aceitos: PDF, DOCX, JPG e PNG.", safeFileName, string.Empty);
            }

            var contentType = file.ContentType?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(contentType) || !string.Equals(contentType, expectedMime, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "O tipo MIME do arquivo não corresponde à extensão permitida.", safeFileName, string.Empty);
            }

            return (true, null, safeFileName, ext.ToLowerInvariant());
        }

        internal static string BuildSafeS3Key(Guid? studentId, string safeExtension)
        {
            if (string.IsNullOrWhiteSpace(safeExtension) ||
                !safeExtension.StartsWith('.') ||
                safeExtension.Contains('/') ||
                safeExtension.Contains('\\') ||
                safeExtension.Contains("..") ||
                !AllowedUploadMimeByExtension.ContainsKey(safeExtension))
            {
                throw new ArgumentException("Extensão de arquivo inválida para chave S3.", nameof(safeExtension));
            }

            var normalizedExt = safeExtension.ToLowerInvariant();
            return studentId.HasValue
                ? $"{studentId.Value}/{Guid.NewGuid()}{normalizedExt}"
                : $"{Guid.NewGuid()}{normalizedExt}";
        }

        private async Task<(IActionResult? ErrorResult, Student? Student)> AuthorizeStudentAccessAsync(Guid studentId)
        {
            if (studentId == Guid.Empty)
            {
                return (BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "StudentID inválido."
                }), null);
            }

            var student = await _appDbContext.Students.IgnoreQueryFilters().AsNoTracking()
                .Include(s => s.School)
                .FirstOrDefaultAsync(s => s.ID == studentId);

            if (student == null)
            {
                return (NotFound(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Estudante não encontrado."
                }), null);
            }

            var userManager = HttpContext?.RequestServices?.GetService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
            var user = userManager != null ? await userManager.FindByIdAsync(CurrentUserId) : null;
            if (user == null)
            {
                return (Unauthorized(), null);
            }

            var roles = await userManager!.GetRolesAsync(user);
            if (!HasStudentAccess(user, student, roles))
            {
                return (StatusCode(StatusCodes.Status403Forbidden, DocumentAccessDenied.Body()), null);
            }

            return (null, student);
        }

        private string GeneratePreSignedURL(string bucketName, string key, double durationMinutes = 5, string? downloadFileName = null)
        {
            using var s3Client = S3ClientFactory.CreateClient(_configuration);

            var request = new GetPreSignedUrlRequest
            {
                BucketName = bucketName,
                Key = key,
                Expires = DateTime.UtcNow.AddMinutes(durationMinutes),
                ResponseHeaderOverrides = new ResponseHeaderOverrides
                {
                    ContentDisposition = $"attachment; filename=\"{SanitizeDisplayFileName(downloadFileName ?? key)}\""
                }
            };

            string url = s3Client.GetPreSignedURL(request);
            return url;
        }

        private async Task CleanupUploadedS3ObjectsAsync(IAmazonS3 s3Client, IEnumerable<string> keys)
        {
            foreach (var key in keys)
            {
                try
                {
                    await s3Client.DeleteObjectAsync(new DeleteObjectRequest
                    {
                        BucketName = _bucketName,
                        Key = key
                    });
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(cleanupEx, "Falha ao limpar objeto órfão no S3 Key={Key}.", key);
                }
            }
        }

        [Authorize(Policy = "AdminOrSecretary")]
        [HttpPost]
        public async Task<IActionResult> UploadFiles([FromForm] AttachmentRequest model)
        {
            try
            {
                if (!ModelState.IsValid)
                    return ValidationProblem();

                if (model.Files == null || model.Files.Count == 0)
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Message = "Nenhum arquivo enviado",
                        Success = false
                    });
                }

                var (authError, _) = await AuthorizeStudentAccessAsync(model.StudentID);
                if (authError != null)
                {
                    return authError;
                }

                var validatedFiles = new List<(IFormFile File, string SafeFileName, string SafeExtension)>();
                foreach (var file in model.Files)
                {
                    var validation = ValidateUploadFile(file);
                    if (!validation.IsValid)
                    {
                        return BadRequest(new ApiResponse<object>
                        {
                            Message = validation.ErrorMessage ?? "Arquivo inválido.",
                            Success = false
                        });
                    }

                    using (var inspectStream = file.OpenReadStream())
                    {
                        var contentCheck = _fileContentInspector.Inspect(inspectStream, validation.SafeExtension);
                        if (!contentCheck.IsValid)
                        {
                            return BadRequest(new ApiResponse<object>
                            {
                                Message = contentCheck.ErrorMessage ?? "Conteúdo real do arquivo inválido.",
                                Success = false
                            });
                        }
                    }

                    validatedFiles.Add((file, validation.SafeFileName, validation.SafeExtension));
                }

                using var s3Client = S3ClientFactory.CreateClient(_configuration);
                var disablePayloadSigning = S3ClientFactory.IsCustomServiceUrl(_configuration);

                var attachments = new List<Models.Entities.Attachment>();
                var uploadedKeys = new List<string>();

                try
                {
                    foreach (var item in validatedFiles)
                    {
                        var fileKey = BuildSafeS3Key(null, item.SafeExtension);

                        using var stream = item.File.OpenReadStream();
                        var putRequest = new PutObjectRequest
                        {
                            BucketName = _bucketName,
                            Key = fileKey,
                            InputStream = stream,
                            ContentType = item.File.ContentType.Trim(),
                            DisablePayloadSigning = disablePayloadSigning
                        };
                        if (!disablePayloadSigning)
                        {
                            putRequest.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
                        }
                        await s3Client.PutObjectAsync(putRequest);
                        uploadedKeys.Add(fileKey);

                        var fileUrl = $"https://{_bucketName}.s3.amazonaws.com/{fileKey}";

                        attachments.Add(new Models.Entities.Attachment
                        {
                            StudentID = model.StudentID,
                            FileName = item.SafeFileName,
                            S3Key = fileKey,
                            S3Bucket = _bucketName,
                            Url = fileUrl
                        });
                    }

                    if (attachments.Count > 0)
                    {
                        _appDbContext.Attachments.AddRange(attachments);
                        await _appDbContext.SaveChangesAsync();
                    }
                }
                catch
                {
                    await CleanupUploadedS3ObjectsAsync(s3Client, uploadedKeys);
                    throw;
                }

                return StatusCode(201, new ApiResponse<object>
                {
                    Success = true,
                    Message = $"{attachments.Count} arquivo(s) salvo(s) com sucesso"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao enviar arquivo");
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Erro ao enviar arquivo"
                });
            }
        }

        [Authorize(Policy = "AdminOrSchool")]
        [HttpPost("students")]
        public async Task<IActionResult> UploadStudentFiles([FromForm] AttachmentRequest model)
        {
            try
            {
                if (!ModelState.IsValid)
                    return ValidationProblem();

                if (model.Files == null || model.Files.Count == 0)
                {
                    return BadRequest(new ApiResponse<object>
                    {
                        Message = "Nenhum arquivo enviado",
                        Success = false
                    });
                }

                var (authError, _) = await AuthorizeStudentAccessAsync(model.StudentID);
                if (authError != null)
                {
                    return authError;
                }

                var validatedFiles = new List<(IFormFile File, string SafeFileName, string SafeExtension)>();
                foreach (var file in model.Files)
                {
                    var validation = ValidateUploadFile(file);
                    if (!validation.IsValid)
                    {
                        return BadRequest(new ApiResponse<object>
                        {
                            Message = validation.ErrorMessage ?? "Arquivo inválido.",
                            Success = false
                        });
                    }

                    using (var inspectStream = file.OpenReadStream())
                    {
                        var contentCheck = _fileContentInspector.Inspect(inspectStream, validation.SafeExtension);
                        if (!contentCheck.IsValid)
                        {
                            return BadRequest(new ApiResponse<object>
                            {
                                Message = contentCheck.ErrorMessage ?? "Conteúdo real do arquivo inválido.",
                                Success = false
                            });
                        }
                    }

                    validatedFiles.Add((file, validation.SafeFileName, validation.SafeExtension));
                }

                using var s3Client = S3ClientFactory.CreateClient(_configuration);
                var disablePayloadSigning = S3ClientFactory.IsCustomServiceUrl(_configuration);

                var attachments = new List<Models.Entities.Attachment>();
                var uploadedKeys = new List<string>();

                try
                {
                    foreach (var item in validatedFiles)
                    {
                        var fileKey = BuildSafeS3Key(model.StudentID, item.SafeExtension);

                        using var stream = item.File.OpenReadStream();
                        var putRequest = new PutObjectRequest
                        {
                            BucketName = _bucketName,
                            Key = fileKey,
                            InputStream = stream,
                            ContentType = item.File.ContentType.Trim(),
                            DisablePayloadSigning = disablePayloadSigning
                        };
                        if (!disablePayloadSigning)
                        {
                            putRequest.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
                        }
                        await s3Client.PutObjectAsync(putRequest);
                        uploadedKeys.Add(fileKey);

                        var fileUrl = $"https://{_bucketName}.s3.amazonaws.com/{fileKey}";

                        attachments.Add(new Models.Entities.Attachment
                        {
                            StudentID = model.StudentID,
                            FileName = item.SafeFileName,
                            S3Key = fileKey,
                            S3Bucket = _bucketName,
                            Url = fileUrl
                        });
                    }

                    if (attachments.Count > 0)
                    {
                        _appDbContext.Attachments.AddRange(attachments);
                        await _appDbContext.SaveChangesAsync();
                    }
                }
                catch
                {
                    await CleanupUploadedS3ObjectsAsync(s3Client, uploadedKeys);
                    throw;
                }

                return StatusCode(201, new ApiResponse<object>
                {
                    Success = true,
                    Message = $"{attachments.Count} arquivo(s) salvo(s) com sucesso"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao enviar arquivo");
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = "Erro ao enviar arquivo"
                });
            }
        }

        [Authorize(Policy = "AdminOnly")]
        [HttpGet]
        public async Task<IActionResult> GetFiles([FromQuery] int page = 1, [FromQuery] int pageSize = 10)
        {
            try
            {
                var files = await _fileStorageService.GetAllFiles(page, pageSize);

                if (files == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = "Nenhum arquivo foi encontrado"
                    });
                }

                var response = new List<FileResponse>();

                foreach (var file in files)
                {
                    var fileToReturn = new FileResponse()
                    {
                        ID = file.ID,
                        OriginalFileName = file.OriginalFileName,
                        StoredFileName = file.StoredFileName,
                        ContentType = file.ContentType,
                        Content = file.Content,
                        CreatedAt = file.CreatedAt,
                        UpdatedAt = file.UpdatedAt,
                    };

                    response.Add(fileToReturn);
                }

                return Ok(new ApiResponse<List<FileResponse>>()
                {
                    Success = true,
                    Message = "Lista de arquivos retornada com sucesso",
                    Data = response
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar arquivos");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Erro ao buscar arquivos"
                });
            }
        }

        [Authorize]
        [HttpGet("students/{studentID}")]
        public async Task<IActionResult> GetStudentFiles(Guid studentID)
        {
            try
            {
                var (authError, _) = await AuthorizeStudentAccessAsync(studentID);
                if (authError != null)
                {
                    return authError;
                }

                var files = await _fileStorageService.GetFilesByStudent(studentID);

                if (files == null)
                {
                    return Ok(new ApiResponse<object>()
                    {
                        Success = true,
                        Message = "Nenhum arquivo foi encontrado"
                    });
                }

                var response = new List<AttachmentResponse>();

                foreach (var file in files)
                {
                    var url = GeneratePreSignedURL(file.S3Bucket, file.S3Key, downloadFileName: file.FileName);
                    var fileToReturn = new AttachmentResponse()
                    {
                        ID = file.ID,
                        FileName = file.FileName,
                        S3Bucket = file.S3Bucket,
                        S3Key = file.S3Key,
                        Url = url,
                        StudentID = file.StudentID,
                        CreatedAt = file.CreatedAt,
                        UpdatedAt = file.UpdatedAt,
                    };

                    response.Add(fileToReturn);
                }

                return Ok(new ApiResponse<List<AttachmentResponse>>()
                {
                    Success = true,
                    Message = "Lista de arquivos retornada com sucesso",
                    Data = response
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar arquivos");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Erro ao buscar arquivos"
                });
            }
        }

        [Authorize(Policy = "AdminOnly")]
        [HttpGet("{id}")]
        public async Task<IActionResult> GetFile(Guid id)
        {
            try
            {
                var file = await _fileStorageService.GetFileByID(id);

                if (file == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = $"Nenhum arquivo foi encontrado com ID {id}"
                    });
                }

                var fileResponse = new FileResponse()
                {
                    ID = file.ID,
                    OriginalFileName = file.OriginalFileName,
                    StoredFileName = file.StoredFileName,
                    ContentType = file.ContentType,
                    Content = file.Content,
                    CreatedAt = file.CreatedAt,
                    UpdatedAt = file.UpdatedAt,
                };

                return Ok(new ApiResponse<FileResponse>()
                {
                    Success = true,
                    Message = "Arquivo retornado retornada com sucesso",
                    Data = fileResponse
                });

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar arquivo");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Erro ao buscar arquivo"
                });
            }
        }

        [Authorize(Policy = "AdminOnly")]
        [HttpGet("name={name}")]
        public async Task<IActionResult> GetFile(string name)
        {
            try
            {
                var file = await _fileStorageService.GetFileByFileName(name);

                if (file == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = $"Nenhum arquivo foi encontrado contendo {name}"
                    });
                }

                var fileResponse = new FileResponse()
                {
                    ID = file.ID,
                    OriginalFileName = file.OriginalFileName,
                    StoredFileName = file.StoredFileName,
                    ContentType = file.ContentType,
                    Content = file.Content,
                    CreatedAt = file.CreatedAt,
                    UpdatedAt = file.UpdatedAt,
                };

                return Ok(new ApiResponse<FileResponse>()
                {
                    Success = true,
                    Message = "Arquivo retornado com sucesso",
                    Data = fileResponse
                });

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao buscar arquivo");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Erro ao buscar arquivo"
                });
            }
        }

        [Authorize(Policy = "AdminOrSchool")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteFile(Guid id, [FromQuery] bool confirmDeletion)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return ValidationProblem();
                }

                if (!confirmDeletion)
                {
                    return BadRequest(new ApiResponse<object>()
                    {
                        Success = false,
                        Message = "A confirmação da exclusão é obrigatória"
                    });
                }

                var attachment = await _appDbContext.Attachments.FirstOrDefaultAsync(temp => temp.ID == id);

                if (attachment == null)
                {
                    return NotFound(new ApiResponse<object>()
                    {
                        Message = $"Arquivo não encontrado com ID {id}",
                        Success = false
                    });
                }

                if (attachment.StudentID.HasValue)
                {
                    var (authError, _) = await AuthorizeStudentAccessAsync(attachment.StudentID.Value);
                    if (authError != null)
                    {
                        return authError;
                    }
                }
                else if (!User.IsInRole("Admin"))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, DocumentAccessDenied.Body());
                }

                using var s3Client = S3ClientFactory.CreateClient(_configuration);

                var deleteRequest = new DeleteObjectRequest
                {
                    BucketName = attachment.S3Bucket,
                    Key = attachment.S3Key
                };

                var response = await s3Client.DeleteObjectAsync(deleteRequest);

                if (response.HttpStatusCode == System.Net.HttpStatusCode.NoContent)
                {
                    _appDbContext.Attachments.Remove(attachment);
                    await _appDbContext.SaveChangesAsync();

                    return Ok(new ApiResponse<object>
                    {
                        Success = true,
                        Message = "Arquivo excluído com sucesso"
                    });
                }

                return BadRequest(new ApiResponse<Object>()
                {
                    Success = false,
                    Message = "Erro ao excluir arquivo"
                });

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao excluir arquivo");
                return BadRequest(new ApiResponse<object>()
                {
                    Success = false,
                    Message = "Erro ao excluir arquivo"
                });
            }
        }
    }
}
