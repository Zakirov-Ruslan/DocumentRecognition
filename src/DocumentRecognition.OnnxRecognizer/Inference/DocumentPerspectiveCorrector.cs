using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DocumentRecognition.OnnxRecognizer
{
    /// <summary>
    /// Коррекция перспективы (искривлений) документа моделью UVDoc.
    /// </summary>
    /// <remarks>
    /// Модель предсказывает плотную карту сэмплирования (normalized sampling grid). В ONNX-графе
    /// она доступна отдельным выходом <c>grid</c>, поэтому инференс выполняется на изображении
    /// ограниченного размера, а полученная карта применяется к исходному полноразмерному
    /// изображению через remap. Так сохраняется детализация широкоформатных листов без
    /// полноразмерных float32-тензоров на входе/выходе модели.
    /// </remarks>
    public sealed class DocumentPerspectiveCorrector : IDisposable, IInferenceEngine
    {
        /// <summary>
        /// Ограничение размера изображения для инференса. Внутренняя сетка UVDoc фиксирована
        /// (712×488), поэтому геометрия не улучшается от большего разрешения, но память растёт
        /// квадратично. Карта сэмплирования потом интерполируется на исходное разрешение.
        /// </summary>
        private const int MaxInferenceSide = 2048;

        /// <summary>
        /// Высота полосы при remap: ограничивает память под карты координат на больших листах.
        /// </summary>
        private const int RemapStripRows = 256;

        private readonly Lazy<InferenceSession> _session;
        private readonly string _modelPath;
        private readonly InferenceExecutionProvider _provider;
        private readonly int _threads;

        public DocumentPerspectiveCorrector(
            string onnxPath,
            InferenceExecutionProvider provider = InferenceExecutionProvider.Auto,
            int threads = 0)
        {
            _modelPath = onnxPath;
            _provider = provider;
            _threads = threads;
            _session = new Lazy<InferenceSession>(CreateSession, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <inheritdoc />
        public bool IsInitialized => _session.IsValueCreated;

        /// <inheritdoc />
        public Task InitializeAsync()
        {
            if (_session.IsValueCreated)
                return Task.CompletedTask;

            return Task.Run(() => _session.Value);
        }

        private InferenceSession CreateSession() =>
            OnnxSessionFactory.Create(
                _modelPath,
                nameof(DocumentPerspectiveCorrector),
                _provider,
                _threads,
                GraphOptimizationLevel.ORT_ENABLE_ALL);

        private InferenceSession Session => _session.Value;

        /// <summary>
        /// Выпрямляет документ на изображении. Возвращает новую матрицу того же размера,
        /// что и <paramref name="img"/>; исходная матрица не изменяется.
        /// </summary>
        public Mat Unwarp(Mat img)
        {
            if (img == null || img.Empty())
                throw new ArgumentException("Input image is empty", nameof(img));

            var originalWidth = img.Cols;
            var originalHeight = img.Rows;
            var scale = (double)MaxInferenceSide / Math.Max(originalWidth, originalHeight);

            if (scale > 1.0)
                scale = 1.0;

            var workWidth = Math.Max(1, (int)Math.Round(originalWidth * scale));
            var workHeight = Math.Max(1, (int)Math.Round(originalHeight * scale));

            Mat work = null;

            try
            {
                work = scale < 1.0
                    ? Resize(img, workWidth, workHeight, InterpolationFlags.Area)
                    : img;

                var inputTensor = CreateInputTensor(work);
                var session = Session;
                var inputName = session.InputMetadata.Keys.First();

                using (var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, inputTensor) }))
                {
                    var gridTensor = results.First().AsTensor<float>();
                    var dimensions = gridTensor.Dimensions;

                    if (dimensions.Length != 4 || dimensions[3] != 2)
                        throw new InvalidOperationException(
                            $"UVDoc вернула неожиданную форму карты сэмплирования: [{string.Join(", ", dimensions.ToArray())}].");

                    var gridHeight = dimensions[1];
                    var gridWidth = dimensions[2];
                    var grid = gridTensor.ToArray();

                    return RemapToOriginal(img, grid, gridWidth, gridHeight);
                }
            }
            finally
            {
                if (work != null && !ReferenceEquals(work, img))
                    work.Dispose();
            }
        }

        /// <summary>
        /// BGR → float32 [1,3,H,W] в диапазоне 0..1 (как в PaddleX: Normalize + ToCHW).
        /// </summary>
        private static DenseTensor<float> CreateInputTensor(Mat bgr)
        {
            using (var blob = CvDnn.BlobFromImage(
                bgr,
                1.0 / 255.0,
                new Size(bgr.Cols, bgr.Rows),
                new Scalar(0, 0, 0),
                swapRB: false,
                crop: false))
            {
                var count = (int)(blob.Total() * blob.Channels());
                var data = new float[count];
                Marshal.Copy(blob.Data, data, 0, count);
                return new DenseTensor<float>(data, new[] { 1, 3, bgr.Rows, bgr.Cols });
            }
        }

        /// <summary>
        /// Применяет предсказанную карту сэмплирования (normalized grid, align_corners=true)
        /// к полноразмерному изображению. Карта интерполируется с исходной сетки инференса,
        /// а remap выполняется полосами, чтобы не держать в памяти карты координат целиком.
        /// </summary>
        private static Mat RemapToOriginal(Mat src, float[] grid, int gridWidth, int gridHeight)
        {
            var dstWidth = src.Cols;
            var dstHeight = src.Rows;

            var column0 = new int[dstWidth];
            var column1 = new int[dstWidth];
            var columnWeight = new float[dstWidth];

            for (var x = 0; x < dstWidth; x++)
            {
                var sourceX = dstWidth > 1
                    ? x * (gridWidth - 1.0) / (dstWidth - 1.0)
                    : 0.0;
                var x0 = Math.Min((int)Math.Floor(sourceX), gridWidth - 1);
                column0[x] = x0;
                column1[x] = Math.Min(x0 + 1, gridWidth - 1);
                columnWeight[x] = (float)(sourceX - x0);
            }

            var result = new Mat(dstHeight, dstWidth, MatType.CV_8UC3);

            try
            {
                var stripRowCount = Math.Min(RemapStripRows, dstHeight);

                for (var stripStart = 0; stripStart < dstHeight; stripStart += stripRowCount)
                {
                    var rows = Math.Min(stripRowCount, dstHeight - stripStart);
                    var mapXValues = new float[rows * dstWidth];
                    var mapYValues = new float[rows * dstWidth];

                    for (var row = 0; row < rows; row++)
                    {
                        var y = stripStart + row;
                        var sourceY = dstHeight > 1
                            ? y * (gridHeight - 1.0) / (dstHeight - 1.0)
                            : 0.0;
                        var y0 = Math.Min((int)Math.Floor(sourceY), gridHeight - 1);
                        var y1 = Math.Min(y0 + 1, gridHeight - 1);
                        var yWeight = (float)(sourceY - y0);

                        var upperRowOffset = y0 * gridWidth * 2;
                        var lowerRowOffset = y1 * gridWidth * 2;
                        var outputOffset = row * dstWidth;

                        for (var x = 0; x < dstWidth; x++)
                        {
                            var x0 = column0[x];
                            var x1 = column1[x];
                            var xWeight = columnWeight[x];

                            var topLeft = upperRowOffset + x0 * 2;
                            var topRight = upperRowOffset + x1 * 2;
                            var bottomLeft = lowerRowOffset + x0 * 2;
                            var bottomRight = lowerRowOffset + x1 * 2;

                            var gridX = Interpolate(
                                grid[topLeft], grid[topRight],
                                grid[bottomLeft], grid[bottomRight],
                                xWeight, yWeight);
                            var gridY = Interpolate(
                                grid[topLeft + 1], grid[topRight + 1],
                                grid[bottomLeft + 1], grid[bottomRight + 1],
                                xWeight, yWeight);

                            mapXValues[outputOffset + x] = (gridX + 1f) * 0.5f * (dstWidth - 1);
                            mapYValues[outputOffset + x] = (gridY + 1f) * 0.5f * (dstHeight - 1);
                        }
                    }

                    using (var mapX = new Mat(rows, dstWidth, MatType.CV_32FC1))
                    using (var mapY = new Mat(rows, dstWidth, MatType.CV_32FC1))
                    using (var strip = new Mat())
                    {
                        Marshal.Copy(mapXValues, 0, mapX.Data, mapXValues.Length);
                        Marshal.Copy(mapYValues, 0, mapY.Data, mapYValues.Length);

                        Cv2.Remap(
                            src,
                            strip,
                            mapX,
                            mapY,
                            InterpolationFlags.Linear,
                            BorderTypes.Constant,
                            Scalar.White);

                        using (var destinationRoi = new Mat(result, new Rect(0, stripStart, dstWidth, rows)))
                            strip.CopyTo(destinationRoi);
                    }
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private static float Interpolate(float topLeft, float topRight, float bottomLeft, float bottomRight, float xWeight, float yWeight)
        {
            var top = topLeft + (topRight - topLeft) * xWeight;
            var bottom = bottomLeft + (bottomRight - bottomLeft) * xWeight;
            return top + (bottom - top) * yWeight;
        }

        private static Mat Resize(Mat src, int width, int height, InterpolationFlags interpolation)
        {
            var resized = new Mat();

            try
            {
                Cv2.Resize(src, resized, new Size(width, height), 0, 0, interpolation);
                return resized;
            }
            catch
            {
                resized.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_session.IsValueCreated)
                _session.Value.Dispose();
        }
    }
}
