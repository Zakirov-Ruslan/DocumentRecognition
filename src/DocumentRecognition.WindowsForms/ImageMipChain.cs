using System.Diagnostics;
using System.Drawing.Imaging;

namespace DocumentRecognition.WindowsForms
{
    /// <summary>
    /// Пирамида уменьшенных копий изображения (mipmap) для быстрой отрисовки
    /// при масштабе меньше 1:1.
    /// </summary>
    internal sealed class ImageMipChain : IDisposable
    {
        private const int StopLongSide = 512;

        private readonly Bitmap[] _levels;
        private bool _disposed;

        private ImageMipChain(Bitmap[] levels)
        {
            _levels = levels;
        }

        /// <summary>
        /// Подбирает уровень пирамиды, наиболее близкий к требуемому масштабу
        /// (итоговый масштаб уровня находится в диапазоне 0.5..1).
        /// </summary>
        /// <returns>Уровень пирамиды или <c>null</c>, если нужно рисовать исходное изображение.</returns>
        public Bitmap? SelectLevel(float scale, out float effectiveScale)
        {
            effectiveScale = scale;

            if (_disposed || scale <= 0f || scale >= 1f || _levels.Length == 0)
                return null;

            var level = (int)Math.Floor(Math.Log2(1.0 / scale));

            if (level <= 0)
                return null;

            if (level > _levels.Length)
                level = _levels.Length;

            effectiveScale = scale * (1 << level);
            return _levels[level - 1];
        }

        /// <summary>
        /// Строит пирамиду для поддерживаемых форматов растра.
        /// Возвращает <c>null</c>, если изображение слишком маленькое или формат не поддерживается.
        /// </summary>
        public static ImageMipChain? TryBuild(Bitmap source)
        {
            if (source == null)
                return null;

            var format = source.PixelFormat;

            if (format != PixelFormat.Format24bppRgb &&
                format != PixelFormat.Format32bppRgb &&
                format != PixelFormat.Format32bppArgb)
            {
                return null;
            }

            var levels = new List<Bitmap>();

            try
            {
                var current = source;

                while (Math.Max(current.Width, current.Height) > StopLongSide)
                {
                    var next = DownscaleByTwo(current, format == PixelFormat.Format32bppArgb);
                    levels.Add(next);
                    current = next;
                }

                return levels.Count > 0 ? new ImageMipChain(levels.ToArray()) : null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Не удалось построить пирамиду изображения: {ex.Message}");

                foreach (var level in levels)
                    level.Dispose();

                return null;
            }
        }

        private static Bitmap DownscaleByTwo(Bitmap source, bool hasAlpha)
        {
            var sourceWidth = source.Width;
            var sourceHeight = source.Height;
            var destWidth = Math.Max(1, (sourceWidth + 1) / 2);
            var destHeight = Math.Max(1, (sourceHeight + 1) / 2);

            var destination = new Bitmap(destWidth, destHeight, PixelFormat.Format32bppArgb);
            BitmapData? sourceData = null;
            BitmapData? destData = null;
            var succeeded = false;

            try
            {
                sourceData = source.LockBits(
                    new Rectangle(0, 0, sourceWidth, sourceHeight),
                    ImageLockMode.ReadOnly,
                    source.PixelFormat);

                destData = destination.LockBits(
                    new Rectangle(0, 0, destWidth, destHeight),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);

                var bytesPerPixel = Image.GetPixelFormatSize(source.PixelFormat) / 8;

                if (bytesPerPixel != 3 && bytesPerPixel != 4)
                    throw new NotSupportedException($"Формат изображения {source.PixelFormat} не поддерживается.");

                unsafe
                {
                    var sourceBase = (byte*)sourceData.Scan0;
                    var destBase = (byte*)destData.Scan0;
                    var sourceStride = sourceData.Stride;
                    var destStride = destData.Stride;

                    if (sourceStride <= 0 || destStride <= 0)
                        throw new NotSupportedException("Отрицательный шаг строки изображения не поддерживается.");

                    // Каждый поток пишет только свою строку результата, поэтому гонок нет.
                    Parallel.For(0, destHeight, y =>
                    {
                        var sourceRow0 = sourceBase + (y * 2) * sourceStride;
                        var sourceRow1 = sourceBase + Math.Min(y * 2 + 1, sourceHeight - 1) * sourceStride;
                        var destRow = destBase + y * destStride;

                        for (var x = 0; x < destWidth; x++)
                        {
                            var sourceX0 = x * 2;
                            var sourceX1 = Math.Min(sourceX0 + 1, sourceWidth - 1);
                            var destPixel = destRow + x * 4;

                            if (bytesPerPixel == 4)
                            {
                                var p00 = sourceRow0 + sourceX0 * 4;
                                var p01 = sourceRow0 + sourceX1 * 4;
                                var p10 = sourceRow1 + sourceX0 * 4;
                                var p11 = sourceRow1 + sourceX1 * 4;

                                destPixel[0] = (byte)((p00[0] + p01[0] + p10[0] + p11[0] + 2) >> 2);
                                destPixel[1] = (byte)((p00[1] + p01[1] + p10[1] + p11[1] + 2) >> 2);
                                destPixel[2] = (byte)((p00[2] + p01[2] + p10[2] + p11[2] + 2) >> 2);
                                destPixel[3] = hasAlpha
                                    ? (byte)((p00[3] + p01[3] + p10[3] + p11[3] + 2) >> 2)
                                    : (byte)255;
                            }
                            else
                            {
                                var p00 = sourceRow0 + sourceX0 * 3;
                                var p01 = sourceRow0 + sourceX1 * 3;
                                var p10 = sourceRow1 + sourceX0 * 3;
                                var p11 = sourceRow1 + sourceX1 * 3;

                                destPixel[0] = (byte)((p00[0] + p01[0] + p10[0] + p11[0] + 2) >> 2);
                                destPixel[1] = (byte)((p00[1] + p01[1] + p10[1] + p11[1] + 2) >> 2);
                                destPixel[2] = (byte)((p00[2] + p01[2] + p10[2] + p11[2] + 2) >> 2);
                                destPixel[3] = 255;
                            }
                        }
                    });
                }

                succeeded = true;
                return destination;
            }
            finally
            {
                if (destData != null)
                    destination.UnlockBits(destData);

                if (sourceData != null)
                    source.UnlockBits(sourceData);

                if (!succeeded)
                    destination.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            foreach (var level in _levels)
                level.Dispose();
        }
    }
}
