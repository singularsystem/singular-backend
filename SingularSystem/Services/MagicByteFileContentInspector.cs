using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SingularSystem.Domain.Storage;

namespace SingularSystem.Services
{
    public sealed class MagicByteFileContentInspector : IFileContentInspector
    {
        private static readonly byte[] PdfMagic = { 0x25, 0x50, 0x44, 0x46, 0x2D }; // %PDF-
        private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly byte[] JpegMagic = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] ZipMagic = { 0x50, 0x4B, 0x03, 0x04 };

        public (bool IsValid, string? ErrorMessage) Inspect(Stream content, string extension)
        {
            if (content == null || !content.CanRead)
            {
                return (false, "Não foi possível ler o conteúdo do arquivo.");
            }

            if (string.IsNullOrWhiteSpace(extension))
            {
                return (false, "Extensão do arquivo inválida.");
            }

            var ext = extension.Trim().ToLowerInvariant();
            var originalPosition = content.CanSeek ? content.Position : 0;

            try
            {
                if (content.CanSeek)
                {
                    content.Position = 0;
                }

                var header = new byte[8];
                var read = ReadHeader(content, header);

                return ext switch
                {
                    ".pdf" => HasPrefix(header, read, PdfMagic)
                        ? (true, null)
                        : (false, "O conteúdo real do arquivo não corresponde a um PDF válido."),

                    ".png" => HasPrefix(header, read, PngMagic)
                        ? (true, null)
                        : (false, "O conteúdo real do arquivo não corresponde a um PNG válido."),

                    ".jpg" or ".jpeg" => HasPrefix(header, read, JpegMagic)
                        ? (true, null)
                        : (false, "O conteúdo real do arquivo não corresponde a um JPEG válido."),

                    ".docx" => ValidateDocx(content, header, read),

                    _ => (false, "Formato de arquivo não suportado pela inspeção de conteúdo.")
                };
            }
            finally
            {
                if (content.CanSeek)
                {
                    content.Position = originalPosition;
                }
            }
        }

        private static (bool IsValid, string? ErrorMessage) ValidateDocx(Stream content, byte[] header, int read)
        {
            if (!HasPrefix(header, read, ZipMagic))
            {
                return (false, "O conteúdo real do arquivo não corresponde a um DOCX válido.");
            }

            try
            {
                if (content.CanSeek)
                {
                    content.Position = 0;
                }

                using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
                var hasContentTypes = archive.Entries.Any(e =>
                    string.Equals(e.FullName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase));

                return hasContentTypes
                    ? (true, null)
                    : (false, "O arquivo DOCX não possui a estrutura OpenXML esperada.");
            }
            catch (InvalidDataException)
            {
                return (false, "O arquivo DOCX está corrompido ou é inválido.");
            }
        }

        private static int ReadHeader(Stream stream, byte[] buffer)
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        private static bool HasPrefix(byte[] buffer, int available, byte[] prefix)
        {
            if (available < prefix.Length) return false;
            for (var i = 0; i < prefix.Length; i++)
            {
                if (buffer[i] != prefix[i]) return false;
            }
            return true;
        }
    }
}
