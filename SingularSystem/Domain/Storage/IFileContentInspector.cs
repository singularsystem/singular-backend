using System.IO;

namespace SingularSystem.Domain.Storage
{
    public interface IFileContentInspector
    {
        (bool IsValid, string? ErrorMessage) Inspect(Stream content, string extension);
    }
}
