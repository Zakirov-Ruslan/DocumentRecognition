using DocumentRecognition.Core.Enums;
using DocumentRecognition.Core.Interfaces;
using DocumentRecognition.Core.Models;
using DocumentRecognition.Core.Models.Options;
using DocumentRecognition.Core.Models.Results;
using DocumentRecognition.Infrastructure.Extensions;
using DocumentRecognition.OnnxRecognizer;
using Microsoft.Extensions.Options;
using Ocr;
using Ocr.Models;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DocumentRecognition.Infrastructure.Services
{
    public class RecognitionService : IRecognizer
    {
        private const int PostCorrectionBatchSize = 16;

        private readonly IOptionsMonitor<OcrSettings> _settingsMonitor;
        private readonly SemaphoreSlim _recognitionLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Активный набор движков. Пересоздаётся под новый снимок настроек
        /// при следующем распознавании — без перезапуска приложения.
        /// </summary>
        private RecognitionEngines _engines;

        /// <summary>
        /// Предупреждение об отсутствии модели перспективы выводится один раз, а не на каждый запрос.
        /// Изменяется только под <see cref="_recognitionLock"/>.
        /// </summary>
        private bool _perspectiveUnavailableWarned;

        public RecognitionService(IOptionsMonitor<OcrSettings> settingsMonitor)
        {
            _settingsMonitor = settingsMonitor ?? throw new ArgumentNullException(nameof(settingsMonitor));
        }

        /// <summary>
        /// Возвращает набор движков, соответствующий текущим настройкам.
        /// Вызывается под <see cref="_recognitionLock"/>, поэтому подмена движков
        /// не может произойти во время распознавания.
        /// </summary>
        private async Task<RecognitionEngines> GetEnginesAsync()
        {
            var settings = _settingsMonitor.CurrentValue;
            var current = _engines;

            if (current != null && current.Matches(settings))
                return current;

            var created = RecognitionEngines.Create(settings, current);

            try
            {
                // Загружаются только новые движки, переиспользованные — no-op.
                await created.InitializeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Новые модели поднялись неудачно — освобождаем только созданное,
                // старый набор продолжаем использовать.
                created.DisposeExcept(current);
                throw;
            }

            _engines = created;
            current?.DisposeExcept(created);

            Console.WriteLine("[RecognitionService] Набор inference-движков пересоздан под новые настройки.");

            return created;
        }

        public async Task<DrawingRecognitionResult> RecognizeDrawing(Stream jpegStream, DrawingRecognitionOptions options)
        {
            if (options == null)
                options = new DrawingRecognitionOptions();

            options.Normalize();

            // OcrLite и сессии ONNX не рассчитаны на параллельные вызовы,
            // поэтому распознавание сериализуется (актуально для WebApi).
            await _recognitionLock.WaitAsync().ConfigureAwait(false);

            try
            {
                var engines = await GetEnginesAsync().ConfigureAwait(false);

                return await RecognizeDrawingCore(jpegStream, options, engines).ConfigureAwait(false);
            }
            finally
            {
                _recognitionLock.Release();
            }
        }

        private async Task<DrawingRecognitionResult> RecognizeDrawingCore(
            Stream jpegStream,
            DrawingRecognitionOptions options,
            RecognitionEngines engines)
        {
            if (jpegStream.CanSeek)
            {
                jpegStream.Seek(0, SeekOrigin.Begin);
            }

            byte[] imageBytes;
            using (var ms = new MemoryStream())
            {
                await jpegStream.CopyToAsync(ms);
                imageBytes = ms.ToArray();
            }

            var cleanImage = options.CleanImage;

            using (Mat srcMat = DecodeImage(imageBytes))
            {
                Mat perspectiveMat = srcMat;
                Mat orientedMat = srcMat;

                try
                {
                    // Коррекция перспективы идёт до ориентации: UVDoc обучен на прямых документах,
                    // а классификатор ориентации устойчив к искажениям.
                    if (options.EnablePerspectiveCorrection)
                    {
                        if (engines.PerspectiveCorrector != null)
                        {
                            perspectiveMat = engines.PerspectiveCorrector.Unwarp(srcMat);
                        }
                        else if (!_perspectiveUnavailableWarned)
                        {
                            _perspectiveUnavailableWarned = true;
                            Console.WriteLine("[RecognitionService] Запрошена коррекция перспективы, но модель не найдена — шаг пропущен.");
                        }
                    }

                    orientedMat = options.EnableOrientationCorrection
                        ? engines.OrientationClassifier.EnsureImageOrientation(perspectiveMat)
                        : perspectiveMat;

                    var layoutDetections = engines.LayoutDetector.Detect(orientedMat);

                    var effectiveDpi = options.Dpi;

                    if (options.IsRasterImage)
                    {
                        var estimatedDpi = EstimateDpiFromTitleBlock(layoutDetections);

                        if (estimatedDpi.HasValue)
                            effectiveDpi = estimatedDpi.Value;
                    }

                    // mm to px scale
                    double scale = effectiveDpi / 25.4;

                    var detectionsDict = layoutDetections
                        .GroupBy(d => d.Label)
                        .ToDictionary(gr => gr.Key);

                    // Регионы результата: используются UI для подсветки и тултипов.
                    // Координаты всех регионов приводятся к системе полного изображения.
                    var regions = new List<RecognitionRegion>();
                    AddLayoutBlockRegions(regions, layoutDetections);

                    string[] techReqs = null;
                    if (detectionsDict.TryGetValue("technical_requirements", out var technicalRequirements))
                    {
                        var orderedTechnicalRequirements = technicalRequirements
                            .OrderByDescending(d => d.Box.X)
                            .ToList();

                        var technicalRequirementLines = new List<string>(orderedTechnicalRequirements.Count);

                        for (var requirementIndex = 0; requirementIndex < orderedTechnicalRequirements.Count; requirementIndex++)
                        {
                            var detection = orderedTechnicalRequirements[requirementIndex];

                            using (Mat roiMat = new Mat(orientedMat, detection.Box))
                            {
                                var detectOptions = new DetectOptions(
                                    padding: (int)(20 * scale),
                                    doAngle: false,
                                    mostAngle: false,
                                    unClipRatio: 1.5f,
                                    boxThresh: 0.2f,
                                    boxScoreThresh: 0.25f,
                                    maxSideLen: 1024,
                                    onlyHorizontalLines: true,
                                    useBatching: true,
                                    batchSize: 32
                                );

                                var ocrResult = engines.OcrLite.Detect(roiMat, detectOptions);

                                var requirementText = options.EnablePostCorrection
                                    ? ApplyPostCorrection(engines.PostCorrector, ocrResult)
                                    : ocrResult.StrRes;
                                technicalRequirementLines.Add(requirementText);

                                // Все OCR-строки одного блока требований получают общий ключ:
                                // он связывает наведение на изображение с пунктом списка в UI.
                                AddOcrLineRegions(
                                    regions,
                                    ocrResult,
                                    detection.Box.X,
                                    detection.Box.Y,
                                    label: "technical_requirements",
                                    key: $"technical_requirements:{requirementIndex}");
                            }
                        }

                        techReqs = technicalRequirementLines.ToArray();
                    }

                    Dictionary<string, CellMatchResult> matchedCells = null;
                    if (detectionsDict.TryGetValue("title_block_2", out var titleBlocks))
                    {
                        var titleBlock = titleBlocks.OrderByDescending(tb => tb.Box.X + tb.Box.Y).First();

                        using (Mat roiMat = new Mat(orientedMat, titleBlock.Box))
                        {
                            var ocrOptions = new DetectOptions(
                                padding: 50,
                                doAngle: false,
                                mostAngle: false,
                                unClipRatio: 1.5f, 
                                boxThresh: 0.3f,
                                boxScoreThresh: 0.3f,
                                maxSideLen: 1024,
                                onlyHorizontalLines: false,
                                useBatching: true,
                                batchSize: 32
                            );

                            using (var deskew = TitleBlockDeskew.TryCreate(roiMat))
                            {
                                var titleBlockRoi = deskew != null ? deskew.Image : roiMat;
                                var titleBlockOcrResult = engines.OcrLite.Detect(titleBlockRoi, ocrOptions);

                                var processor = new TitleBlockProcessor();
                                matchedCells = processor.ProcessTitleBlockWithOcr(titleBlockRoi, titleBlockOcrResult);

                                if (deskew != null)
                                {
                                    foreach (var cell in matchedCells.Values)
                                        cell.ExtractedRoi = deskew.MapRectToOriginal(cell.ExtractedRoi);

                                    if (titleBlockOcrResult?.TextBlocks != null)
                                    {
                                        foreach (var textBlock in titleBlockOcrResult.TextBlocks)
                                            textBlock.BoxPoints = deskew.MapPointsToOriginal(textBlock.BoxPoints);
                                    }
                                }

                                AddTitleBlockCellRegions(regions, matchedCells, titleBlock.Box.X, titleBlock.Box.Y);
                                AddOcrLineRegions(
                                    regions,
                                    titleBlockOcrResult,
                                    titleBlock.Box.X,
                                    titleBlock.Box.Y,
                                    label: "title_block",
                                    key: null);

                                if (!cleanImage)
                                    processor.DrawDebugOcr(roiMat, matchedCells, titleBlockOcrResult);

                                // Cv2.ImShow("Detected boxes", roiMat);
                            }
                        }
                    }

                    if (detectionsDict.TryGetValue("additional_graphs_left", out var additionalGraphsLeftGroup))
                    {
                        var additionalGraphs = additionalGraphsLeftGroup.OrderBy(gr => gr.Box.Y).First();

                        using (Mat roiMat = new Mat(orientedMat, additionalGraphs.Box))
                        {
                            var additionalGraphsLeftCells = engines.TableCellDetector.Detect(roiMat);

                            // Рамки рисуются только для отладочного изображения;
                            // при cleanImage координаты доступны через Regions.
                            if (!cleanImage)
                                engines.TableCellDetector.DrawDetections(roiMat, additionalGraphsLeftCells);

                            AddTableCellRegions(
                                regions,
                                additionalGraphsLeftCells,
                                additionalGraphs.Box.X,
                                additionalGraphs.Box.Y,
                                additionalGraphs.Label);
                        }
                    }

                    if (detectionsDict.TryGetValue("configuration_table", out var configurationTableGroup))
                    {
                        var configurationTable = configurationTableGroup.First();

                        using (Mat roiMat = new Mat(orientedMat, configurationTable.Box))
                        {
                            var configTableCells = engines.TableCellDetector.Detect(roiMat);

                            if (!cleanImage)
                                engines.TableCellDetector.DrawDetections(roiMat, configTableCells);

                            AddTableCellRegions(
                                regions,
                                configTableCells,
                                configurationTable.Box.X,
                                configurationTable.Box.Y,
                                configurationTable.Label);
                        }
                    }

                    if (detectionsDict.TryGetValue("parameter_table", out var parameterTableGroup))
                    {
                        var parameterTable = parameterTableGroup.First();

                        using (Mat roiMat = new Mat(orientedMat, parameterTable.Box))
                        {
                            var parameterTableCells = engines.TableCellDetector.Detect(roiMat);

                            if (!cleanImage)
                                engines.TableCellDetector.DrawDetections(roiMat, parameterTableCells);

                            AddTableCellRegions(
                                regions,
                                parameterTableCells,
                                parameterTable.Box.X,
                                parameterTable.Box.Y,
                                parameterTable.Label);
                        }
                    }

                    var debugImage = cleanImage
                        ? orientedMat
                        : engines.LayoutDetector.DrawDetections(orientedMat, layoutDetections);

                    List<Signature> signatures = new List<Signature>();
                    for (int row = 5; row <= 10; row++)
                    {
                        string signatoryText = matchedCells[$"left_r{row}_c{0}"].Text;

                        if (string.IsNullOrEmpty(signatoryText))
                            continue;

                        string name = matchedCells[$"left_r{row}_c{1}"].Text;
                        DateTime? signDate = null;

                        if (DateTime.TryParse(matchedCells[$"left_r{row}_c{3}"].Text, out var parsedDate))
                            signDate = parsedDate;

                        Signature signature = new Signature()
                        {
                            SignatoryText = signatoryText,
                            Name = name,
                            Date = signDate
                        };

                        signatures.Add(signature);
                    }

                    TitleBlock titleBlockResult = new TitleBlock()
                    { 
                        Designation = matchedCells.ContainsKey("designation") ? matchedCells["designation"].Text : default,
                        Name = matchedCells.ContainsKey("name") ? matchedCells["name"].Text : default,
                        Mass = matchedCells.ContainsKey("mass") ? matchedCells["mass"].Text : default,
                        Scale = matchedCells.ContainsKey("scale") ? matchedCells["scale"].Text : default,
                        Material = matchedCells.ContainsKey("material") ? matchedCells["material"].Text : default,
                        SheetNumber = matchedCells.ContainsKey("sheet_number") ? matchedCells["sheet_number"].Text : default,
                        TotalSheets = matchedCells.ContainsKey("total_sheets") ? matchedCells["total_sheets"].Text : default,

                        Signatures = signatures
                    };

                    DrawingRecognitionResult res = new DrawingRecognitionResult(
                        titleBlockResult,
                        techReqs,
                        debugImage.ToBytes(),
                        regions,
                        orientedMat.Width,
                        orientedMat.Height,
                        effectiveDpi);

                    return res;
                }
                finally
                {
                    if (!ReferenceEquals(orientedMat, srcMat) && !ReferenceEquals(orientedMat, perspectiveMat))
                        orientedMat.Dispose();

                    if (!ReferenceEquals(perspectiveMat, srcMat))
                        perspectiveMat.Dispose();
                }
            }
        }

        /// <summary>
        /// Декодирует растровое изображение в 8-битный BGR. Для PNG/WebP/TIFF с прозрачностью
        /// полупрозрачные пиксели накладываются на белый фон, чтобы фон чертежа не стал чёрным.
        /// </summary>
        private static Mat DecodeImage(byte[] imageBytes)
        {
            if (IsJpeg(imageBytes))
            {
                var jpeg = Cv2.ImDecode(imageBytes, ImreadModes.Color);

                if (jpeg.Empty())
                {
                    jpeg.Dispose();
                    throw new InvalidDataException("Не удалось декодировать JPEG-изображение.");
                }

                return jpeg;
            }

            var decoded = Cv2.ImDecode(imageBytes, ImreadModes.Unchanged);

            if (decoded.Empty())
            {
                decoded.Dispose();
                throw new InvalidDataException(
                    "Не удалось декодировать изображение. Ожидается PDF или растровое изображение " +
                    "(PNG, JPEG, BMP, TIFF, WebP).");
            }

            var type = decoded.Type();

            if (type == MatType.CV_8UC3)
                return decoded;

            if (type == MatType.CV_8UC1)
            {
                var bgr = new Mat();

                try
                {
                    Cv2.CvtColor(decoded, bgr, ColorConversionCodes.GRAY2BGR);
                }
                catch
                {
                    bgr.Dispose();
                    throw;
                }
                finally
                {
                    decoded.Dispose();
                }

                return bgr;
            }

            if (type == MatType.CV_8UC4)
            {
                try
                {
                    return FlattenAlphaOntoWhite(decoded);
                }
                finally
                {
                    decoded.Dispose();
                }
            }

            // 16-битные и прочие форматы: OpenCV приводит их к 8-битному BGR.
            decoded.Dispose();

            var fallback = Cv2.ImDecode(imageBytes, ImreadModes.Color);

            if (fallback.Empty())
            {
                fallback.Dispose();
                throw new InvalidDataException("Не удалось преобразовать изображение в 8-битный BGR.");
            }

            return fallback;
        }

        private static bool IsJpeg(byte[] imageBytes)
        {
            return imageBytes.Length >= 3 &&
                imageBytes[0] == 0xFF &&
                imageBytes[1] == 0xD8 &&
                imageBytes[2] == 0xFF;
        }

        private static Mat FlattenAlphaOntoWhite(Mat bgra)
        {
            Cv2.Split(bgra, out var channels);
            var invertedAlpha = new Mat();
            var bgrChannels = new Mat[3];

            try
            {
                Cv2.BitwiseNot(channels[3], invertedAlpha);

                for (var i = 0; i < 3; i++)
                {
                    var scaledColor = new Mat();

                    try
                    {
                        Cv2.Multiply(channels[i], channels[3], scaledColor, 1.0 / 255.0);

                        var blended = new Mat();

                        try
                        {
                            Cv2.Add(scaledColor, invertedAlpha, blended);
                            bgrChannels[i] = blended;
                        }
                        catch
                        {
                            blended.Dispose();
                            throw;
                        }
                    }
                    finally
                    {
                        scaledColor.Dispose();
                    }
                }

                var bgr = new Mat();
                Cv2.Merge(bgrChannels, bgr);
                return bgr;
            }
            finally
            {
                invertedAlpha.Dispose();

                foreach (var channel in channels)
                    channel?.Dispose();

                foreach (var channel in bgrChannels)
                    channel?.Dispose();
            }
        }

        /// <summary>
        /// Оценивает DPI растрового изображения по ширине основной надписи (185 мм по ГОСТ 2.104-68).
        /// Ширина используется как основной ориентир: ошибка bbox в пикселях даёт меньшую
        /// относительную погрешность, чем по высоте 55/63 мм.
        /// </summary>
        private static int? EstimateDpiFromTitleBlock(List<DrawingLayoutDetection> layoutDetections)
        {
            if (layoutDetections == null || layoutDetections.Count == 0)
                return null;

            DrawingLayoutDetection titleBlock = null;

            foreach (var detection in layoutDetections)
            {
                if (detection == null || detection.Box.Width <= 0 || detection.Box.Height <= 0)
                    continue;

                if (!string.Equals(detection.Label, "title_block_2", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(detection.Label, "title_block_2a", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (titleBlock == null ||
                    detection.Box.X + detection.Box.Y > titleBlock.Box.X + titleBlock.Box.Y)
                {
                    titleBlock = detection;
                }
            }

            if (titleBlock == null)
                return null;

            const double titleBlockWidthMm = 185.0;
            const double mmPerInch = 25.4;
            const double minEstimatedDpi = 50.0;
            const double maxEstimatedDpi = 1200.0;

            var dpi = titleBlock.Box.Width / titleBlockWidthMm * mmPerInch;

            if (double.IsNaN(dpi) || double.IsInfinity(dpi) || dpi <= 0.0)
                return null;

            if (dpi < minEstimatedDpi)
                dpi = minEstimatedDpi;
            else if (dpi > maxEstimatedDpi)
                dpi = maxEstimatedDpi;

            return (int)Math.Round(dpi);
        }

        /// <summary>
        /// Применяет посткоррекцию к OCR-строкам блока и пересобирает многострочный текст.
        /// Если модель отсутствует или вернула пустой результат, строка остаётся исходной.
        /// </summary>
        private static string ApplyPostCorrection(OcrPostCorrector postCorrector, OcrResult ocrResult)
        {
            if (ocrResult == null || ocrResult.TextBlocks == null)
                return ocrResult?.StrRes;

            if (postCorrector == null)
                return ocrResult.StrRes;

            var textBlocks = ocrResult.TextBlocks;
            var batchIndices = new List<int>(textBlocks.Count);
            var batchTexts = new List<string>(textBlocks.Count);

            for (var i = 0; i < textBlocks.Count; i++)
            {
                var text = textBlocks[i].Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    batchIndices.Add(i);
                    batchTexts.Add(text);
                }
            }

            if (batchTexts.Count > 0)
            {
                var correctedTexts = postCorrector.CorrectBatch(batchTexts, PostCorrectionBatchSize);
                for (var i = 0; i < batchIndices.Count; i++)
                {
                    var corrected = correctedTexts[i];
                    if (!string.IsNullOrWhiteSpace(corrected))
                        textBlocks[batchIndices[i]].Text = corrected;
                }
            }

            var builder = new StringBuilder();
            foreach (var textBlock in textBlocks)
                builder.AppendLine(textBlock.Text);

            return builder.ToString();
        }

        /// <summary>
        /// Добавляет регионы блоков разметки чертежа (координаты уже в полном изображении).
        /// </summary>
        private static void AddLayoutBlockRegions(List<RecognitionRegion> regions, List<DrawingLayoutDetection> detections)
        {
            foreach (var detection in detections)
            {
                regions.Add(new RecognitionRegion(
                    ToPixelBox(detection.Box),
                    RecognitionRegionKind.LayoutBlock,
                    label: detection.Label,
                    score: detection.Score));
            }
        }

        /// <summary>
        /// Добавляет регионы ячеек шаблонной сетки основной надписи.
        /// Координаты ячеек заданы внутри ROI, поэтому смещаются на позицию ROI.
        /// </summary>
        private static void AddTitleBlockCellRegions(
            List<RecognitionRegion> regions,
            Dictionary<string, CellMatchResult> matchedCells,
            int offsetX,
            int offsetY)
        {
            if (matchedCells == null)
                return;

            foreach (var cell in matchedCells.Values)
            {
                regions.Add(new RecognitionRegion(
                    ToPixelBox(cell.ExtractedRoi, offsetX, offsetY),
                    RecognitionRegionKind.TitleBlockCell,
                    label: cell.CellId,
                    key: cell.CellId,
                    text: cell.Text,
                    score: cell.MatchedDetection?.Score ?? 0f));
            }
        }

        /// <summary>
        /// Добавляет регионы распознанных OCR-строк внутри ROI с указанным смещением.
        /// </summary>
        private static void AddOcrLineRegions(
            List<RecognitionRegion> regions,
            OcrResult ocrResult,
            int offsetX,
            int offsetY,
            string label,
            string key)
        {
            if (ocrResult?.TextBlocks == null)
                return;

            foreach (var textBlock in ocrResult.TextBlocks)
            {
                if (string.IsNullOrWhiteSpace(textBlock.Text) || textBlock.BoxPoints == null || textBlock.BoxPoints.Count == 0)
                    continue;

                var rect = Cv2.BoundingRect(textBlock.BoxPoints.ToArray());

                regions.Add(new RecognitionRegion(
                    ToPixelBox(rect, offsetX, offsetY),
                    RecognitionRegionKind.OcrLine,
                    label: label,
                    key: key,
                    text: textBlock.Text,
                    score: textBlock.BoxScore));
            }
        }

        /// <summary>
        /// Добавляет регионы ячеек найденной таблицы (текст в них не распознаётся).
        /// </summary>
        private static void AddTableCellRegions(
            List<RecognitionRegion> regions,
            List<TableCellDetection> cells,
            int offsetX,
            int offsetY,
            string tableLabel)
        {
            if (cells == null)
                return;

            for (var index = 0; index < cells.Count; index++)
            {
                var cell = cells[index];

                regions.Add(new RecognitionRegion(
                    ToPixelBox(cell.Box, offsetX, offsetY),
                    RecognitionRegionKind.TableCell,
                    label: tableLabel,
                    key: $"{tableLabel}:{index}",
                    score: cell.Score));
            }
        }

        private static PixelBox ToPixelBox(Rect rect, int offsetX = 0, int offsetY = 0)
        {
            return new PixelBox(rect.X + offsetX, rect.Y + offsetY, rect.Width, rect.Height);
        }
    }
}
