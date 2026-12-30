using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Privacy;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    public sealed class S3DsarStorageCleaner : IDsarStorageCleaner
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<S3DsarStorageCleaner> _logger;

        public S3DsarStorageCleaner(IConfiguration configuration, ILogger<S3DsarStorageCleaner> logger)
        {
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<int> DeleteObjectsAsync(
            IReadOnlyCollection<string> objectKeys,
            CancellationToken cancellationToken = default)
        {
            var keys = objectKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();
            if (keys.Count == 0) return 0;

            var bucket = _configuration["S3BucketName"];
            if (string.IsNullOrWhiteSpace(bucket))
            {
                _logger.LogWarning("S3DsarStorageCleaner: S3BucketName não configurado; {Count} objeto(s) não puderam ser excluídos.", keys.Count);
                return 0;
            }

            using var s3Client = S3ClientFactory.CreateClient(_configuration);
            var deleted = 0;

            foreach (var key in keys)
            {
                try
                {
                    await s3Client.DeleteObjectAsync(new DeleteObjectRequest
                    {
                        BucketName = bucket,
                        Key = key
                    }, cancellationToken);
                    deleted++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "S3DsarStorageCleaner: falha ao remover objeto S3 ({Error}).",
                        LogSanitizer.SanitizeException(ex));
                }
            }

            return deleted;
        }
    }
}
