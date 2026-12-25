namespace DocumentRecognition.WebApi.Models
{
    /// <summary>
    /// Параметры запроса распознавания чертежа (multipart/form-data).
    /// </summary>
    public sealed class RecognizeDrawingRequest
    {
        /// <summary>
        /// PDF-файл или растровое изображение с чертежом (поле формы <c>file</c>).
        /// </summary>
        public IFormFile? File { get; set; }

        /// <summary>
        /// DPI растеризации PDF. Обычно 200–900, по умолчанию 200.
        /// Для растровых изображений используется как запасной, если DPI не оценён по макету.
        /// </summary>
        public int? Dpi { get; set; }

        /// <summary>
        /// Не рисовать отладочные рамки детекций на изображении результата.
        /// По умолчанию <c>true</c>.
        /// </summary>
        public bool? CleanImage { get; set; }

        /// <summary>
        /// Применять посткоррекцию OCR к тексту технических требований. По умолчанию <c>true</c>.
        /// </summary>
        public bool? EnablePostCorrection { get; set; }

        /// <summary>
        /// Корректировать ориентацию документа классификатором ориентации. По умолчанию <c>true</c>.
        /// </summary>
        public bool? EnableOrientationCorrection { get; set; }

        /// <summary>
        /// Корректировать перспективу документа моделью UVDoc. По умолчанию <c>false</c>.
        /// Если файл модели не найден, шаг пропускается с предупреждением.
        /// </summary>
        public bool? EnablePerspectiveCorrection { get; set; }
    }
}
