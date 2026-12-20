using DocumentRecognition.Core.Interfaces;
using DocumentRecognition.Core.Models;
using System;
using System.IO;
using System.Threading.Tasks;

namespace DocumentRecognition.Infrastructure.Services
{
    /// <summary>
    /// Определяет формат входного документа по сигнатуре: PDF растеризуется через MuPDF,
    /// растровые изображения передаются в распознавание как есть.
    /// </summary>
    public sealed class DocumentPageImageProvider : IDocumentPageImageProvider
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly byte[] JpegSignature = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] BmpSignature = { 0x42, 0x4D };
        private static readonly byte[] TiffLittleEndianSignature = { 0x49, 0x49, 0x2A, 0x00 };
        private static readonly byte[] TiffBigEndianSignature = { 0x4D, 0x4D, 0x00, 0x2A };

        private readonly IPdfServiceFactory _pdfFactory;

        public DocumentPageImageProvider(IPdfServiceFactory pdfFactory)
        {
            _pdfFactory = pdfFactory ?? throw new ArgumentNullException(nameof(pdfFactory));
        }

        public async Task<DocumentPageImage> GetFirstPageImageAsync(Stream inputStream, int pdfRasterizationDpi)
        {
            if (inputStream == null)
                throw new ArgumentNullException(nameof(inputStream));

            byte[] content;

            using (var memory = new MemoryStream())
            {
                await inputStream.CopyToAsync(memory).ConfigureAwait(false);
                content = memory.ToArray();
            }

            if (content.Length == 0)
                throw new InvalidDataException("Входной файл пуст.");

            if (IsPdf(content))
            {
                using (var pdfStream = new MemoryStream(content, writable: false))
                using (var pdfDocument = await _pdfFactory.OpenDocumentAsync(pdfStream).ConfigureAwait(false))
                {
                    return new DocumentPageImage(
                        pdfDocument.ConvertPageToJpegAsync(0, pdfRasterizationDpi),
                        isRasterImage: false);
                }
            }

            if (IsSupportedRaster(content))
                return new DocumentPageImage(new MemoryStream(content, writable: false), isRasterImage: true);

            throw new NotSupportedException(
                "Неподдерживаемый формат файла. Ожидается PDF или растровое изображение " +
                "(PNG, JPEG, BMP, TIFF, WebP).");
        }

        private static bool IsPdf(byte[] content)
        {
            const int headerLength = 5;
            var limit = Math.Min(content.Length - headerLength, 1024 - headerLength);

            for (var offset = 0; offset <= limit; offset++)
            {
                if (content[offset] == '%' &&
                    content[offset + 1] == 'P' &&
                    content[offset + 2] == 'D' &&
                    content[offset + 3] == 'F' &&
                    content[offset + 4] == '-')
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSupportedRaster(byte[] content)
        {
            return StartsWith(content, PngSignature)
                || StartsWith(content, JpegSignature)
                || StartsWith(content, BmpSignature)
                || StartsWith(content, TiffLittleEndianSignature)
                || StartsWith(content, TiffBigEndianSignature)
                || IsWebP(content);
        }

        private static bool IsWebP(byte[] content)
        {
            return content.Length >= 12 &&
                content[0] == 'R' &&
                content[1] == 'I' &&
                content[2] == 'F' &&
                content[3] == 'F' &&
                content[8] == 'W' &&
                content[9] == 'E' &&
                content[10] == 'B' &&
                content[11] == 'P';
        }

        private static bool StartsWith(byte[] content, byte[] signature)
        {
            if (content.Length < signature.Length)
                return false;

            for (var i = 0; i < signature.Length; i++)
            {
                if (content[i] != signature[i])
                    return false;
            }

            return true;
        }
    }
}
