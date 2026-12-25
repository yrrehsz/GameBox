using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameBox.Library
{
    /// <summary>
    /// Memory-efficient bitmap loading helpers.
    /// WPF keeps decoded bitmaps uncompressed in RAM (Width x Height x 4 bytes), so every image is
    /// decoded directly at the pixel size it is actually displayed at (DIP size x system DPI scale),
    /// never upscaled, and frozen so it can be shared across threads and visuals.
    /// </summary>
    public static class ImageMemoryHelper
    {
        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        /// <summary>System DPI scale factor (1.0 = 96 DPI, 1.5 = 144 DPI), clamped to [1, 3].</summary>
        public static double DpiScale { get; } = ComputeDpiScale();

        private static double ComputeDpiScale()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi >= 96)
                    return Math.Clamp(dpi / 96.0, 1.0, 3.0);
            }
            catch { }
            return 1.0;
        }

        /// <summary>
        /// Loads an image file, decoding it at the smallest pixel size able to cover
        /// (<paramref name="fill"/> = true, for UniformToFill) or fit (<paramref name="fill"/> = false, for Uniform)
        /// a box of <paramref name="maxDipWidth"/> x <paramref name="maxDipHeight"/> device-independent pixels.
        /// The file handle is closed immediately (no file locks).
        /// </summary>
        public static BitmapImage? LoadFromFile(string? path, double maxDipWidth, double maxDipHeight, bool fill)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            if (path.StartsWith("pack://", StringComparison.OrdinalIgnoreCase))
                return LoadFromResource(path, maxDipWidth, maxDipHeight, fill);

            if (!File.Exists(path))
                return null;

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                return LoadFromBytes(bytes, maxDipWidth, maxDipHeight, fill);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Loads an embedded WPF Resource (<c>pack://application:,,,/...</c>) and decodes it at the
        /// exact target DIP box size so no loose asset files are required on disk.
        /// </summary>
        public static BitmapImage? LoadFromResource(string packUri, double maxDipWidth, double maxDipHeight, bool fill)
        {
            if (string.IsNullOrWhiteSpace(packUri))
                return null;

            try
            {
                var sri = System.Windows.Application.GetResourceStream(new Uri(packUri, UriKind.Absolute));
                if (sri?.Stream == null)
                    return null;

                using var stream = sri.Stream;
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return LoadFromBytes(ms.ToArray(), maxDipWidth, maxDipHeight, fill);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Decodes an in-memory encoded image (JPEG/PNG/...) at the pixel size needed for the given DIP box.
        /// Returns a frozen, thread-safe <see cref="BitmapImage"/>.
        /// </summary>
        public static BitmapImage? LoadFromBytes(byte[] bytes, double maxDipWidth, double maxDipHeight, bool fill)
        {
            if (bytes == null || bytes.Length == 0)
                return null;

            try
            {
                // 1. Probe the original pixel size from the header only (no full decode)
                int srcW = 0, srcH = 0;
                using (var probe = new MemoryStream(bytes, writable: false))
                {
                    var decoder = BitmapDecoder.Create(
                        probe,
                        BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                        BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0)
                    {
                        srcW = decoder.Frames[0].PixelWidth;
                        srcH = decoder.Frames[0].PixelHeight;
                    }
                }

                // 2. Decode once at the target size (never upscale)
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.StreamSource = ms;

                if (srcW > 0 && srcH > 0 && maxDipWidth > 0 && maxDipHeight > 0)
                {
                    double pixelScale = DpiScale * Math.Max(0.5, GameBox.Services.DisplayScaleService.UiScale);
                    double targetW = maxDipWidth * pixelScale;
                    double targetH = maxDipHeight * pixelScale;
                    double ratioW = targetW / srcW;
                    double ratioH = targetH / srcH;
                    double ratio = fill ? Math.Max(ratioW, ratioH) : Math.Min(ratioW, ratioH);

                    if (ratio < 1.0)
                    {
                        // Setting only one dimension preserves the original aspect ratio
                        bmp.DecodePixelWidth = Math.Max(1, (int)Math.Round(srcW * ratio));
                    }
                }

                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Re-encodes a (downscaled) bitmap for compact disk caching:
        /// JPEG for opaque images, PNG when the pixel format may carry transparency.
        /// </summary>
        public static byte[]? Encode(BitmapSource bmp)
        {
            try
            {
                PixelFormat f = bmp.Format;
                bool opaque = f == PixelFormats.Bgr24 || f == PixelFormats.Bgr32 || f == PixelFormats.Rgb24 ||
                              f == PixelFormats.Gray8 || f == PixelFormats.Cmyk32 || f == PixelFormats.Bgr101010;

                BitmapEncoder encoder = opaque
                    ? new JpegBitmapEncoder { QualityLevel = 90 }
                    : new PngBitmapEncoder();

                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var outStream = new MemoryStream();
                encoder.Save(outStream);
                return outStream.ToArray();
            }
            catch
            {
                return null;
            }
        }
    }
}

