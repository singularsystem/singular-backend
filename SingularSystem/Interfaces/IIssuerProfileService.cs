using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using SingularSystem.DTOs;

namespace SingularSystem.Interfaces;

public interface IIssuerProfileService
{
    Task<IssuerProfileResponse> GetProfileAsync(
        string userId,
        CancellationToken ct = default);

    Task<IssuerProfileResponse> UpsertProfileAsync(
        string userId,
        UpdateIssuerProfileRequest request,
        CancellationToken ct = default);

    Task<IssuerLogoUploadResponse> UploadLogoAsync(
        string userId,
        IFormFile file,
        CancellationToken ct = default);
}
