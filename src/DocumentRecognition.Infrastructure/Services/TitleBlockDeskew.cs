using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DocumentRecognition.Infrastructure.Services
{
    /// <summary>
    /// Выпрямление ROI основной надписи по её фактическому контуру перед OCR и сопоставлением
    /// с шаблонной сеткой. Layout-бокс может быть слегка повёрнут или содержать поля, из-за чего
    /// шаблон, растянутый на весь бокс, смещается относительно реальных ячеек.
    /// </summary>
    internal sealed class TitleBlockDeskew : IDisposable
    {
        private const double MaxSkewAngleDegrees = 10.0;

        private readonly double[] _inverse;

        private TitleBlockDeskew(Mat image, double[] inverse)
        {
            Image = image;
            _inverse = inverse;
        }

        /// <summary>
        /// Выпрямленный ROI; координаты его изображения отличаются от координат исходного ROI.
        /// </summary>
        public Mat Image { get; }

        /// <summary>
        /// Пытается выпрямить ROI. Возвращает <c>null</c>, если контур не найден или
        /// обнаруженное отклонение слишком велико (тогда используется исходный ROI).
        /// </summary>
        public static TitleBlockDeskew TryCreate(Mat roiMat)
        {
            if (roiMat == null || roiMat.Empty() || roiMat.Width < 50 || roiMat.Height < 30)
                return null;

            try
            {
                using (var gray = new Mat())
                using (var binary = new Mat())
                {
                    Cv2.CvtColor(roiMat, gray, ColorConversionCodes.BGR2GRAY);
                    Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);

                    var points = CollectInkPoints(binary);

                    if (points.Count < 500)
                        return null;

                    var box = Cv2.MinAreaRect(points).Points();

                    if (box == null || box.Length != 4)
                        return null;

                    var corners = OrderCorners(box);
                    var topLeft = corners[0];
                    var topRight = corners[1];
                    var bottomRight = corners[2];
                    var bottomLeft = corners[3];

                    var width = (int)Math.Round(Math.Max(Distance(topLeft, topRight), Distance(bottomLeft, bottomRight)));
                    var height = (int)Math.Round(Math.Max(Distance(topLeft, bottomLeft), Distance(topRight, bottomRight)));

                    // Основная надпись после коррекции ориентации горизонтальная; иначе не рискуем.
                    if (width < 2 || height < 2 || width < height)
                        return null;

                    if (width < roiMat.Width * 0.5 || height < roiMat.Height * 0.5)
                        return null;

                    var angle = Math.Atan2(topRight.Y - topLeft.Y, topRight.X - topLeft.X) * 180.0 / Math.PI;

                    if (Math.Abs(angle) > MaxSkewAngleDegrees)
                        return null;

                    var source = new[] { topLeft, topRight, bottomRight, bottomLeft };
                    var destination = new[]
                    {
                        new Point2f(0, 0),
                        new Point2f(width - 1, 0),
                        new Point2f(width - 1, height - 1),
                        new Point2f(0, height - 1)
                    };

                    using (var transform = Cv2.GetPerspectiveTransform(source, destination))
                    using (var inverse = new Mat())
                    {
                        Cv2.Invert(transform, inverse);

                        var deskewed = new Mat();

                        try
                        {
                            Cv2.WarpPerspective(
                                roiMat,
                                deskewed,
                                transform,
                                new Size(width, height),
                                InterpolationFlags.Linear,
                                BorderTypes.Constant,
                                Scalar.White);

                            return new TitleBlockDeskew(deskewed, ReadMatrix(inverse));
                        }
                        catch
                        {
                            deskewed.Dispose();
                            throw;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TitleBlockDeskew] Не удалось выпрямить ROI основной надписи: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Переводит точку из координат выпрямленного ROI в координаты исходного ROI.
        /// </summary>
        public Point2f MapPointToOriginal(Point2f point)
        {
            var m = _inverse;
            var x = point.X;
            var y = point.Y;
            var w = m[6] * x + m[7] * y + m[8];

            if (Math.Abs(w) < 1e-9)
                w = 1.0;

            return new Point2f(
                (float)((m[0] * x + m[1] * y + m[2]) / w),
                (float)((m[3] * x + m[4] * y + m[5]) / w));
        }

        /// <summary>
        /// Переводит прямоугольник в координаты исходного ROI (берётся охватывающий прямоугольник).
        /// </summary>
        public Rect MapRectToOriginal(Rect rect)
        {
            var p1 = MapPointToOriginal(new Point2f(rect.Left, rect.Top));
            var p2 = MapPointToOriginal(new Point2f(rect.Right, rect.Top));
            var p3 = MapPointToOriginal(new Point2f(rect.Right, rect.Bottom));
            var p4 = MapPointToOriginal(new Point2f(rect.Left, rect.Bottom));

            var minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
            var maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
            var minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
            var maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));

            var x = (int)Math.Round(minX);
            var y = (int)Math.Round(minY);
            var width = Math.Max(1, (int)Math.Round(maxX) - x);
            var height = Math.Max(1, (int)Math.Round(maxY) - y);

            return new Rect(x, y, width, height);
        }

        /// <summary>
        /// Переводит вершины OCR-бокса в координаты исходного ROI.
        /// </summary>
        public List<Point> MapPointsToOriginal(IEnumerable<Point> points)
        {
            if (points == null)
                return null;

            return points
                .Select(point =>
                {
                    var mapped = MapPointToOriginal(new Point2f(point.X, point.Y));
                    return new Point((int)Math.Round(mapped.X), (int)Math.Round(mapped.Y));
                })
                .ToList();
        }

        public void Dispose()
        {
            Image?.Dispose();
        }

        private static List<Point> CollectInkPoints(Mat binary)
        {
            var points = new List<Point>();
            var rows = binary.Rows;
            var cols = binary.Cols;

            for (var y = 0; y < rows; y++)
            {
                for (var x = 0; x < cols; x++)
                {
                    if (binary.At<byte>(y, x) != 0)
                        points.Add(new Point(x, y));
                }
            }

            return points;
        }

        /// <summary>
        /// Упорядочивает углы повёрнутого прямоугольника: сверху-слева, сверху-справа,
        /// снизу-справа, снизу-слева (для отклонений меньше 45°).
        /// </summary>
        private static Point2f[] OrderCorners(Point2f[] box)
        {
            var topLeft = box.OrderBy(p => p.X + p.Y).First();
            var bottomRight = box.OrderByDescending(p => p.X + p.Y).First();
            var topRight = box.OrderBy(p => p.Y - p.X).First();
            var bottomLeft = box.OrderByDescending(p => p.Y - p.X).First();

            return new[] { topLeft, topRight, bottomRight, bottomLeft };
        }

        private static double Distance(Point2f a, Point2f b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double[] ReadMatrix(Mat matrix)
        {
            var values = new double[9];

            for (var row = 0; row < 3; row++)
            {
                for (var col = 0; col < 3; col++)
                    values[row * 3 + col] = matrix.At<double>(row, col);
            }

            return values;
        }
    }
}
