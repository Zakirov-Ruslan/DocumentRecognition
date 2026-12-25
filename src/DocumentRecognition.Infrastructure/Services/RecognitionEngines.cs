using DocumentRecognition.Infrastructure.Extensions;
using DocumentRecognition.OnnxRecognizer;
using Ocr;
using System;
using System.IO;
using System.Threading.Tasks;

namespace DocumentRecognition.Infrastructure.Services
{
    /// <summary>
    /// Набор inference-движков, собранный под конкретный снимок <see cref="Extensions.OcrSettings"/>.
    /// </summary>
    /// <remarks>
    /// При смене настроек пересоздаются только те движки, чьи модели/провайдер/потоки
    /// изменились; остальные переиспользуются вместе с уже загруженными сессиями.
    /// </remarks>
    internal sealed class RecognitionEngines : IDisposable
    {
        private readonly string _ocrSignature;
        private readonly string _layoutSignature;
        private readonly string _orientationSignature;
        private readonly string _tableSignature;
        private readonly string _postCorrectionSignature;
        private readonly string _perspectiveCorrectionSignature;

        private bool _disposed;

        private RecognitionEngines(
            OcrLite ocrLite,
            DrawingLayoutDetector layoutDetector,
            DocOrientationClassifier orientationClassifier,
            WiredTableCellDetector tableCellDetector,
            OcrPostCorrector postCorrector,
            DocumentPerspectiveCorrector perspectiveCorrector,
            string ocrSignature,
            string layoutSignature,
            string orientationSignature,
            string tableSignature,
            string postCorrectionSignature,
            string perspectiveCorrectionSignature)
        {
            OcrLite = ocrLite;
            LayoutDetector = layoutDetector;
            OrientationClassifier = orientationClassifier;
            TableCellDetector = tableCellDetector;
            PostCorrector = postCorrector;
            PerspectiveCorrector = perspectiveCorrector;

            _ocrSignature = ocrSignature;
            _layoutSignature = layoutSignature;
            _orientationSignature = orientationSignature;
            _tableSignature = tableSignature;
            _postCorrectionSignature = postCorrectionSignature;
            _perspectiveCorrectionSignature = perspectiveCorrectionSignature;
        }

        public OcrLite OcrLite { get; }

        public DrawingLayoutDetector LayoutDetector { get; }

        public DocOrientationClassifier OrientationClassifier { get; }

        public WiredTableCellDetector TableCellDetector { get; }

        /// <summary>
        /// Модель посткоррекции текста; <c>null</c>, если её файлы не найдены.
        /// </summary>
        public OcrPostCorrector PostCorrector { get; }

        /// <summary>
        /// Модель коррекции перспективы; <c>null</c>, если файл модели не найден.
        /// </summary>
        public DocumentPerspectiveCorrector PerspectiveCorrector { get; }

        public bool IsInitialized =>
            OcrLite.IsInitialized
            && LayoutDetector.IsInitialized
            && OrientationClassifier.IsInitialized
            && TableCellDetector.IsInitialized
            && (PostCorrector == null || PostCorrector.IsInitialized)
            && (PerspectiveCorrector == null || PerspectiveCorrector.IsInitialized);

        /// <summary>
        /// Создаёт набор движков под настройки, переиспользуя подходящие движки из <paramref name="previous"/>.
        /// Предыдущий набор при этом не освобождается — это делает вызывающая сторона
        /// после успешной инициализации нового.
        /// </summary>
        public static RecognitionEngines Create(OcrSettings settings, RecognitionEngines previous)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            GetSignatures(
                settings,
                out var ocrSignature,
                out var layoutSignature,
                out var orientationSignature,
                out var tableSignature,
                out var postCorrectionSignature,
                out var perspectiveCorrectionSignature);

            var modelsDirectory = settings.ResolveModelsDirectory();
            var postCorrectionDirectory = settings.ResolvePostCorrectionDirectory();
            var postCorrectorAvailable = OcrPostCorrector.IsModelAvailable(postCorrectionDirectory);
            var perspectiveModelPath = settings.ResolvePerspectiveCorrectionModelPath();
            var perspectiveCorrectorAvailable = !string.IsNullOrWhiteSpace(perspectiveModelPath)
                && File.Exists(perspectiveModelPath);

            var ocrLite = previous != null && previous._ocrSignature == ocrSignature
                ? previous.OcrLite
                : CreateOcrLite(settings, modelsDirectory);

            var layoutDetector = previous != null && previous._layoutSignature == layoutSignature
                ? previous.LayoutDetector
                : new DrawingLayoutDetector(
                    Path.Combine(modelsDirectory, settings.DrawingLayoutDetModel),
                    settings.Provider,
                    settings.Threads);

            var orientationClassifier = previous != null && previous._orientationSignature == orientationSignature
                ? previous.OrientationClassifier
                : new DocOrientationClassifier(
                    Path.Combine(modelsDirectory, settings.DocOrientationClsModel),
                    settings.Provider,
                    settings.Threads);

            var tableCellDetector = previous != null && previous._tableSignature == tableSignature
                ? previous.TableCellDetector
                : new WiredTableCellDetector(
                    Path.Combine(modelsDirectory, settings.WiredTableCellDetModel),
                    settings.Provider,
                    settings.Threads);

            OcrPostCorrector postCorrector;
            if (previous != null && previous._postCorrectionSignature == postCorrectionSignature)
            {
                postCorrector = previous.PostCorrector;
            }
            else if (postCorrectorAvailable)
            {
                postCorrector = new OcrPostCorrector(postCorrectionDirectory, settings.Threads);
            }
            else
            {
                postCorrector = null;
                Console.WriteLine($"[RecognitionEngines] Модель посткоррекции OCR не найдена: {postCorrectionDirectory ?? "<не задан каталог>"}. Посткоррекция отключена.");
            }

            DocumentPerspectiveCorrector perspectiveCorrector;
            if (previous != null && previous._perspectiveCorrectionSignature == perspectiveCorrectionSignature)
            {
                perspectiveCorrector = previous.PerspectiveCorrector;
            }
            else if (perspectiveCorrectorAvailable)
            {
                perspectiveCorrector = new DocumentPerspectiveCorrector(
                    perspectiveModelPath,
                    settings.Provider,
                    settings.Threads);
            }
            else
            {
                perspectiveCorrector = null;
                Console.WriteLine($"[RecognitionEngines] Модель коррекции перспективы не найдена: {perspectiveModelPath ?? "<не задан путь>"}. Коррекция перспективы отключена.");
            }

            return new RecognitionEngines(
                ocrLite,
                layoutDetector,
                orientationClassifier,
                tableCellDetector,
                postCorrector,
                perspectiveCorrector,
                ocrSignature,
                layoutSignature,
                orientationSignature,
                tableSignature,
                postCorrectionSignature,
                perspectiveCorrectionSignature);
        }

        /// <summary>
        /// <c>true</c>, если набор соответствует настройкам и пересоздание не требуется.
        /// </summary>
        public bool Matches(OcrSettings settings)
        {
            GetSignatures(
                settings,
                out var ocrSignature,
                out var layoutSignature,
                out var orientationSignature,
                out var tableSignature,
                out var postCorrectionSignature,
                out var perspectiveCorrectionSignature);

            return _ocrSignature == ocrSignature
                && _layoutSignature == layoutSignature
                && _orientationSignature == orientationSignature
                && _tableSignature == tableSignature
                && _postCorrectionSignature == postCorrectionSignature
                && _perspectiveCorrectionSignature == perspectiveCorrectionSignature;
        }

        /// <summary>
        /// Загружает модели. Повторные вызовы для уже загруженных движков — no-op.
        /// </summary>
        public Task InitializeAsync()
        {
            return Task.WhenAll(
                OcrLite.InitializeAsync(),
                LayoutDetector.InitializeAsync(),
                OrientationClassifier.InitializeAsync(),
                TableCellDetector.InitializeAsync(),
                PostCorrector != null ? PostCorrector.InitializeAsync() : Task.CompletedTask,
                PerspectiveCorrector != null ? PerspectiveCorrector.InitializeAsync() : Task.CompletedTask);
        }

        /// <summary>
        /// Освобождает движки, которые не входят в <paramref name="keep"/> (переиспользованные не трогает).
        /// </summary>
        public void DisposeExcept(RecognitionEngines keep)
        {
            if (_disposed)
                return;

            _disposed = true;

            if (!ReferenceEquals(OcrLite, keep?.OcrLite))
                OcrLite.Dispose();

            if (!ReferenceEquals(LayoutDetector, keep?.LayoutDetector))
                LayoutDetector.Dispose();

            if (!ReferenceEquals(OrientationClassifier, keep?.OrientationClassifier))
                OrientationClassifier.Dispose();

            if (!ReferenceEquals(TableCellDetector, keep?.TableCellDetector))
                TableCellDetector.Dispose();

            if (PostCorrector != null && !ReferenceEquals(PostCorrector, keep?.PostCorrector))
                PostCorrector.Dispose();

            if (PerspectiveCorrector != null && !ReferenceEquals(PerspectiveCorrector, keep?.PerspectiveCorrector))
                PerspectiveCorrector.Dispose();
        }

        public void Dispose()
        {
            DisposeExcept(null);
        }

        private static OcrLite CreateOcrLite(OcrSettings settings, string modelsDirectory)
        {
            return new OcrLite
            {
                DetPath = Path.Combine(modelsDirectory, settings.DetModel),
                ClsPath = Path.Combine(modelsDirectory, settings.ClsModel),
                RecPath = Path.Combine(modelsDirectory, settings.RecModel),
                KeyDicPath = Path.Combine(modelsDirectory, settings.DictFile),
                Provider = settings.Provider,
                ThreadNum = settings.Threads > 0
                    ? settings.Threads
                    : (int)(Environment.ProcessorCount * 0.7)
            };
        }

        /// <summary>
        /// Подписи конфигурации каждого движка: меняется хотя бы один параметр — движок пересоздаётся.
        /// </summary>
        private static void GetSignatures(
            OcrSettings settings,
            out string ocrSignature,
            out string layoutSignature,
            out string orientationSignature,
            out string tableSignature,
            out string postCorrectionSignature,
            out string perspectiveCorrectionSignature)
        {
            var modelsDirectory = settings.ResolveModelsDirectory();
            var postCorrectionDirectory = settings.ResolvePostCorrectionDirectory();
            var perspectiveModelPath = settings.ResolvePerspectiveCorrectionModelPath();

            ocrSignature = Signature(
                modelsDirectory,
                settings.DetModel,
                settings.ClsModel,
                settings.RecModel,
                settings.DictFile,
                settings.Provider,
                settings.Threads);

            layoutSignature = Signature(
                Path.Combine(modelsDirectory, settings.DrawingLayoutDetModel),
                settings.Provider,
                settings.Threads);

            orientationSignature = Signature(
                Path.Combine(modelsDirectory, settings.DocOrientationClsModel),
                settings.Provider,
                settings.Threads);

            tableSignature = Signature(
                Path.Combine(modelsDirectory, settings.WiredTableCellDetModel),
                settings.Provider,
                settings.Threads);

            postCorrectionSignature = Signature(
                postCorrectionDirectory,
                OcrPostCorrector.IsModelAvailable(postCorrectionDirectory),
                settings.Threads);

            perspectiveCorrectionSignature = Signature(
                perspectiveModelPath,
                !string.IsNullOrWhiteSpace(perspectiveModelPath) && File.Exists(perspectiveModelPath),
                settings.Provider,
                settings.Threads);
        }

        private static string Signature(params object[] parts)
        {
            return string.Join("|", parts);
        }
    }
}
