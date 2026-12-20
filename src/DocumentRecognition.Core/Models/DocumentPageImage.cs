using System;
using System.IO;

namespace DocumentRecognition.Core.Models
{
    /// <summary>
    /// Изображение первой страницы документа вместе с признаком растрового источника.
    /// Владеет переданным потоком и освобождает его при <see cref="Dispose"/>.
    /// </summary>
    public sealed class DocumentPageImage : IDisposable
    {
        public DocumentPageImage(Stream imageStream, bool isRasterImage)
        {
            ImageStream = imageStream ?? throw new ArgumentNullException(nameof(imageStream));
            IsRasterImage = isRasterImage;
        }

        /// <summary>
        /// Поток с изображением страницы (JPEG для PDF либо исходные байты растра).
        /// </summary>
        public Stream ImageStream { get; }

        /// <summary>
        /// <c>true</c>, если документ изначально был растровым изображением
        /// и не растеризовался из PDF.
        /// </summary>
        public bool IsRasterImage { get; }

        public void Dispose()
        {
            ImageStream.Dispose();
        }
    }
}
