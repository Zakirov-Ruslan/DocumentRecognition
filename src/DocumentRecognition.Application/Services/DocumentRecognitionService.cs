using DocumentRecognition.Core.Interfaces;
using DocumentRecognition.Core.Models.Options;
using DocumentRecognition.Core.Models.Results;
using System;
using System.IO;
using System.Threading.Tasks;

namespace DocumentRecognition.Application.Services
{
    /// <summary>
    /// Оркестратор распознавания документов.
    /// Сейчас поддерживается распознавание чертежей: PDF растеризуется в изображение,
    /// растровые изображения передаются в распознавание без изменения масштаба.
    /// </summary>
    /// <remarks>
    /// Задел на будущее: при появлении других видов документов (спецификации, ведомости и т.п.)
    /// здесь появится выбор распознавателя, а результаты будут возвращаться через базовый
    /// <see cref="RecognitionResult"/>. Существующий контракт менять не придётся —
    /// достаточно добавить отдельный метод (например, ProcessSpecificationAsync).
    /// </remarks>
    public class DocumentRecognitionService
    {
        private readonly IDocumentPageImageProvider _pageImageProvider;
        private readonly IRecognizer _drawingRecognizer;

        public DocumentRecognitionService(IDocumentPageImageProvider pageImageProvider, IRecognizer drawingRecognizer)
        {
            _pageImageProvider = pageImageProvider ?? throw new ArgumentNullException(nameof(pageImageProvider));
            _drawingRecognizer = drawingRecognizer ?? throw new ArgumentNullException(nameof(drawingRecognizer));
        }

        /// <summary>
        /// Распознаёт чертёж (первую страницу PDF или растровое изображение)
        /// и возвращает основную надпись и технические требования.
        /// </summary>
        /// <param name="inputStream">Поток с PDF-документом или растровым изображением.</param>
        /// <param name="options">Параметры обработки запроса (DPI, режим отладочного изображения).</param>
        public async Task<DrawingRecognitionResult> ProcessAsync(Stream inputStream, DrawingRecognitionOptions options)
        {
            if (inputStream == null)
                throw new ArgumentNullException(nameof(inputStream));

            if (options == null)
                options = new DrawingRecognitionOptions();

            options.Normalize();

            using (var pageImage = await _pageImageProvider.GetFirstPageImageAsync(inputStream, options.Dpi))
            {
                // TODO: Использовать встроенный текстовый слой PDF (IPdfDocument.ExtractText()),
                // когда понадобится гибридный режим распознавания.
                var recognitionOptions = options.Copy();
                recognitionOptions.IsRasterImage = pageImage.IsRasterImage;

                return await _drawingRecognizer.RecognizeDrawing(pageImage.ImageStream, recognitionOptions);
            }
        }

        /// <summary>
        /// Перегрузка для простых сценариев: распознавание с указанным DPI.
        /// </summary>
        public Task<DrawingRecognitionResult> ProcessAsync(Stream inputStream, int dpi = DrawingRecognitionOptions.DefaultDpi, bool cleanImage = true)
        {
            return ProcessAsync(inputStream, new DrawingRecognitionOptions
            {
                Dpi = dpi,
                CleanImage = cleanImage
            });
        }
    }
}