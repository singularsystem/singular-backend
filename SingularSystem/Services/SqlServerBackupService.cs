using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SingularSystem.Domain.Backup;
using SingularSystem.Security;

namespace SingularSystem.Services
{
    /// <summary>
    /// Implementação real de backup/DR para SQL Server (VULN-14).
    /// - Executa BACKUP DATABASE com CHECKSUM (e COMPRESSION quando suportado pela edição ou configurado).
    /// - Executa RESTORE VERIFYONLY WITH CHECKSUM.
    /// - Empacota chaves DataProtection se o diretório existir.
    /// - Envia offsite para S3/R2 com SSE AES256 quando Backup:S3BucketName estiver configurado.
    /// </summary>
    public sealed class SqlServerBackupService : IDatabaseBackupProvider, IBackupService
    {
        private static readonly Regex SafeDatabaseNameRegex = new(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);

        private readonly IConfiguration _configuration;
        private readonly ILogger<SqlServerBackupService> _logger;
        private readonly IBackupNotificationChannel? _notificationChannel;
        private readonly IBackupAlertFallbackChannel? _fallbackChannel;

        public SqlServerBackupService(
            IConfiguration configuration,
            ILogger<SqlServerBackupService> logger,
            IBackupNotificationChannel? notificationChannel = null,
            IBackupAlertFallbackChannel? fallbackChannel = null)
        {
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _notificationChannel = notificationChannel;
            _fallbackChannel = fallbackChannel;
        }

        public static bool IsSafeDatabaseName(string? databaseName) =>
            !string.IsNullOrWhiteSpace(databaseName) && SafeDatabaseNameRegex.IsMatch(databaseName);

        public (IReadOnlyList<BackupDump> Keep, IReadOnlyList<BackupDump> Remove) PruneExpiredBackups(
            IEnumerable<BackupDump> currentDumps,
            DateTime referenceTime)
        {
            return BackupRetentionPolicy.ApplyRetention(currentDumps, referenceTime);
        }

        public Task<BackupDump?> TriggerDailyDumpAsync(CancellationToken cancellationToken = default) =>
            ExecuteBackupAsync(cancellationToken);

        public async Task<BackupDump?> ExecuteBackupAsync(CancellationToken cancellationToken = default)
        {
            var connectionString = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                await NotifyFailureAsync("ConnectionStrings:DefaultConnection ausente para backup.", new InvalidOperationException("ConnectionString ausente."));
                return null;
            }

            var csb = new SqlConnectionStringBuilder(connectionString);
            var dbName = csb.InitialCatalog;
            if (!IsSafeDatabaseName(dbName))
            {
                var ex = new InvalidOperationException("Nome de banco de dados inválido para execução segura de backup.");
                await NotifyFailureAsync(ex.Message, ex);
                return null;
            }

            var now = DateTime.UtcNow;
            var stamp = $"{now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
            string? backupPath = null;
            string? dpArchivePath = null;

            try
            {
                await using var conn = new SqlConnection(connectionString);
                await conn.OpenAsync(cancellationToken);

                var backupDir = _configuration["Backup:Directory"];
                if (string.IsNullOrWhiteSpace(backupDir))
                {
                    await using var pathCmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(512))", conn);
                    backupDir = (await pathCmd.ExecuteScalarAsync(cancellationToken))?.ToString();
                }

                if (string.IsNullOrWhiteSpace(backupDir))
                {
                    backupDir = Path.GetTempPath();
                }

                backupPath = Path.Combine(backupDir, $"{dbName}_{stamp}.bak");

                var useCompression = await ShouldUseCompressionAsync(conn, cancellationToken);
                var backupSql = useCompression
                    ? $"BACKUP DATABASE [{dbName}] TO DISK = @backupPath WITH COMPRESSION, CHECKSUM, INIT, STATS = 25;"
                    : $"BACKUP DATABASE [{dbName}] TO DISK = @backupPath WITH CHECKSUM, INIT, STATS = 25;";

                await using (var backupCmd = new SqlCommand(backupSql, conn) { CommandTimeout = 600 })
                {
                    backupCmd.Parameters.AddWithValue("@backupPath", backupPath);
                    await backupCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                var isRestorable = await VerifyBackupAsync(backupPath, cancellationToken);
                if (!isRestorable)
                {
                    throw new InvalidOperationException($"Falha em RESTORE VERIFYONLY para o backup {Path.GetFileName(backupPath)}.");
                }

                long sizeBytes = 0;
                try
                {
                    if (File.Exists(backupPath))
                    {
                        sizeBytes = new FileInfo(backupPath).Length;
                    }
                }
                catch
                {
                    // App identity may not have direct NTFS read permission to SQL Server's default backup folder.
                }

                if (sizeBytes <= 0)
                {
                    await using var sizeCmd = new SqlCommand(
                        "SELECT TOP 1 CAST(backup_size AS bigint) FROM msdb.dbo.backupset WHERE database_name = @dbName ORDER BY backup_finish_date DESC;",
                        conn);
                    sizeCmd.Parameters.AddWithValue("@dbName", dbName);
                    var scalar = await sizeCmd.ExecuteScalarAsync(cancellationToken);
                    if (scalar is long l) sizeBytes = l;
                    else if (scalar is not null && long.TryParse(scalar.ToString(), out var parsed)) sizeBytes = parsed;
                }
                dpArchivePath = TryArchiveDataProtectionKeys(backupDir, stamp);

                var storagePath = backupPath;
                var backupBucket = _configuration["Backup:S3BucketName"];
                if (!string.IsNullOrWhiteSpace(backupBucket))
                {
                    storagePath = await UploadOffsiteAndPruneAsync(backupBucket, backupPath, dpArchivePath, now, cancellationToken);
                }

                _logger.LogInformation(
                    "Backup SQL Server concluído e verificado com sucesso. Db={DbName}, SizeBytes={SizeBytes}, Path={Path}",
                    LogSanitizer.Sanitize(dbName),
                    sizeBytes,
                    LogSanitizer.Sanitize(storagePath));

                return new BackupDump(
                    Id: $"dump_{stamp}",
                    GeneratedAt: now,
                    SizeBytes: sizeBytes,
                    IsRestorable: true,
                    StoragePath: storagePath);
            }
            catch (Exception ex)
            {
                await NotifyFailureAsync($"Falha no backup diário SQL Server ({dbName}): {ex.GetType().Name}", ex);
                return null;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(dpArchivePath) && File.Exists(dpArchivePath) && !string.IsNullOrWhiteSpace(_configuration["Backup:S3BucketName"]))
                {
                    TryDeleteFile(dpArchivePath);
                }
            }
        }

        public async Task<bool> VerifyBackupAsync(string backupFilePath, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(backupFilePath))
                return false;

            var connectionString = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
                return false;

            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(cancellationToken);

            await using var verifyCmd = new SqlCommand(
                "RESTORE VERIFYONLY FROM DISK = @backupPath WITH CHECKSUM;",
                conn) { CommandTimeout = 600 };
            verifyCmd.Parameters.AddWithValue("@backupPath", backupFilePath);
            await verifyCmd.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }

        private async Task<bool> ShouldUseCompressionAsync(SqlConnection conn, CancellationToken ct)
        {
            if (bool.TryParse(_configuration["Backup:UseCompression"], out var configured))
            {
                return configured;
            }

            await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(256))", conn);
            var edition = (await cmd.ExecuteScalarAsync(ct))?.ToString() ?? string.Empty;
            return !edition.Contains("Express", StringComparison.OrdinalIgnoreCase);
        }

        private string? TryArchiveDataProtectionKeys(string backupDir, string stamp)
        {
            var keysDir = Environment.GetEnvironmentVariable("DATAPROTECTION_KEYS_DIR")
                ?? _configuration["DataProtection:KeysDirectory"]
                ?? "/app/dataprotection-keys";

            if (!Directory.Exists(keysDir))
                return null;

            var zipPath = Path.Combine(backupDir, $"dataprotection_keys_{stamp}.zip");
            ZipFile.CreateFromDirectory(keysDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            return zipPath;
        }

        private async Task<string> UploadOffsiteAndPruneAsync(
            string bucketName,
            string backupPath,
            string? dpArchivePath,
            DateTime now,
            CancellationToken ct)
        {
            using var s3Client = S3ClientFactory.CreateClient(_configuration);
            var isCustom = S3ClientFactory.IsCustomServiceUrl(_configuration);
            var prefix = "backups/sql/";

            var dbKey = $"{prefix}{Path.GetFileName(backupPath)}";
            var putDb = new PutObjectRequest
            {
                BucketName = bucketName,
                Key = dbKey,
                FilePath = backupPath,
                ContentType = "application/octet-stream"
            };
            if (!isCustom) putDb.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
            await s3Client.PutObjectAsync(putDb, ct);

            if (!string.IsNullOrWhiteSpace(dpArchivePath) && File.Exists(dpArchivePath))
            {
                var putDp = new PutObjectRequest
                {
                    BucketName = bucketName,
                    Key = $"backups/dataprotection/{Path.GetFileName(dpArchivePath)}",
                    FilePath = dpArchivePath,
                    ContentType = "application/zip"
                };
                if (!isCustom) putDp.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
                await s3Client.PutObjectAsync(putDp, ct);
            }

            // Retenção de 30 dias no bucket offsite
            var listResp = await s3Client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucketName,
                Prefix = "backups/"
            }, ct);

            var remoteDumps = (listResp.S3Objects ?? new List<S3Object>())
                .Select(o => new BackupDump(o.Key, o.LastModified ?? now, o.Size ?? 0, true, o.Key))
                .ToList();

            var (_, expired) = BackupRetentionPolicy.ApplyRetention(remoteDumps, now);
            foreach (var old in expired)
            {
                await s3Client.DeleteObjectAsync(bucketName, old.StoragePath, ct);
            }

            return $"s3://{bucketName}/{dbKey}";
        }

        private void TryDeleteFile(string path)
        {
            try { File.Delete(path); } catch { /* ignore cleanup failure */ }
        }

        private async Task NotifyFailureAsync(string message, Exception ex)
        {
            LogSanitizer.LogSanitizedException(_logger, message, ex);

            try
            {
                if (_notificationChannel != null)
                {
                    await _notificationChannel.NotifyFailureAsync(message, ex);
                    return;
                }
            }
            catch (Exception notifyEx)
            {
                LogSanitizer.LogSanitizedException(_logger, "Falha no canal principal de notificação de backup.", notifyEx);
            }

            try
            {
                if (_fallbackChannel != null)
                {
                    await _fallbackChannel.SendEmergencyAlertAsync(message, ex);
                }
                else
                {
                    Console.Error.WriteLine($"[EMERGENCY_BACKUP_ALERT] {LogSanitizer.Sanitize(message)}");
                }
            }
            catch (Exception fallbackEx)
            {
                Console.Error.WriteLine($"[CRITICAL] Falha no canal alternativo de alerta: {LogSanitizer.Sanitize(fallbackEx.GetType().Name)}");
            }
        }
    }
}
