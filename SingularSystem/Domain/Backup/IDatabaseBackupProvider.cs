using System.Threading;
using System.Threading.Tasks;
using SingularSystem.Services;

namespace SingularSystem.Domain.Backup
{
    public interface IDatabaseBackupProvider
    {
        Task<BackupDump?> ExecuteBackupAsync(CancellationToken cancellationToken = default);
        Task<bool> VerifyBackupAsync(string backupFilePath, CancellationToken cancellationToken = default);
    }
}
