using DocumentRecognition.Core.Models;
using System.IO;
using System.Threading.Tasks;

namespace DocumentRecognition.Core.Interfaces
{
    /// <summary>
    /// Получает изображение первой страницы документа: PDF растеризуется в JPEG,
    /// растровое изображение передаётся без изменения масштаба.
    /// </summary>
    public interface IDocumentPageImageProvider
    {
        /// <summary>
        /// Загружает изображение первой страницы документа.
        /// </summary>
        /// <param name="inputStream">Поток с PDF или растровым изображением.</param>
        /// <param name="pdfRasterizationDpi">DPI растеризации для PDF.</param>
        Task<DocumentPageImage> GetFirstPageImageAsync(Stream inputStream, int pdfRasterizationDpi);
    }
}
