using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Jaffar_Mall_Rent_Management_System.Utilities
{
    public static class FileUploadHelper
    {
        public const long DefaultMaxFileSizeBytes = 5 * 1024 * 1024; // 5 MB

        public static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];
        public static readonly string[] DocumentExtensions = [".jpg", ".jpeg", ".png", ".webp", ".pdf"];

        public static (bool IsValid, string ErrorMessage, string SafeFileName) ValidateAndSanitize(
            IFormFile? file,
            string[] allowedExtensions,
            long maxFileSizeBytes = DefaultMaxFileSizeBytes)
        {
            if (file == null || file.Length == 0)
            {
                return (false, "Please select a valid non-empty file to upload.", string.Empty);
            }

            if (file.Length > maxFileSizeBytes)
            {
                var maxMb = maxFileSizeBytes / (1024 * 1024);
                return (false, $"File size exceeds the maximum allowed limit of {maxMb} MB.", string.Empty);
            }

            var rawFileName = Path.GetFileName(file.FileName);
            var extension = Path.GetExtension(rawFileName).ToLowerInvariant();

            if (string.IsNullOrEmpty(extension) || !allowedExtensions.Contains(extension))
            {
                var allowedList = string.Join(", ", allowedExtensions);
                return (false, $"Invalid file type. Allowed types: {allowedList}.", string.Empty);
            }

            var baseName = Path.GetFileNameWithoutExtension(rawFileName);
            var sanitizedBase = Regex.Replace(baseName, @"[^a-zA-Z0-9_-]", "_").Trim('_');
            if (string.IsNullOrEmpty(sanitizedBase))
            {
                sanitizedBase = "file";
            }
            if (sanitizedBase.Length > 60)
            {
                sanitizedBase = sanitizedBase[..60];
            }

            var safeFileName = $"{Guid.NewGuid():N}_{sanitizedBase}{extension}";
            return (true, string.Empty, safeFileName);
        }
    }
}
