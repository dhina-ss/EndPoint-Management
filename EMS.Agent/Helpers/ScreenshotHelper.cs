using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using System.Windows.Forms;

namespace EMS.Agent.Helpers;

/// <summary>
/// Captures the interactive desktop screen and encodes it as a medium-quality
/// JPEG suitable for periodic upload to the EMS dashboard.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ScreenshotHelper
{
    public sealed record CapturedScreenshot(string ImageB64, int Width, int Height, int FileSize);

    /// <summary>
    /// Captures all active displays (the virtual screen) and encodes as JPEG.
    /// Returns null if the desktop is unavailable (e.g. locked screen, UAC, or
    /// disconnected RDP session) or if capture fails.
    /// </summary>
    public static CapturedScreenshot? CaptureScreen(int quality = 60, int maxWidth = 1920, ILogger? logger = null)
    {
        try
        {
            var bounds = SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                var primary = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
                bounds = primary;
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                logger?.LogDebug("Screen capture skipped: no active display bounds.");
                return null;
            }

            using var rawBitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(rawBitmap))
            {
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            return EncodeJpeg(rawBitmap, quality, maxWidth);
        }
        catch (Exception ex)
        {
            // Common when workstation is locked, on secure desktop (UAC), or headless.
            logger?.LogWarning(ex, "Screen capture skipped (desktop unavailable).");
            return null;
        }
    }

    /// <summary>
    /// Scales <paramref name="source"/> down proportionally if wider than
    /// <paramref name="maxWidth"/> and encodes it as a JPEG at <paramref name="quality"/>.
    /// </summary>
    public static CapturedScreenshot EncodeJpeg(Bitmap source, int quality = 60, int maxWidth = 1920)
    {
        var clampedQuality = Math.Clamp(quality, 1, 100);
        Bitmap target = source;
        Bitmap? resized = null;

        try
        {
            if (maxWidth > 0 && source.Width > maxWidth)
            {
                var scale = (double)maxWidth / source.Width;
                var targetWidth = maxWidth;
                var targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));

                resized = new Bitmap(targetWidth, targetHeight, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(resized))
                {
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawImage(source, 0, 0, targetWidth, targetHeight);
                }
                target = resized;
            }

            using var ms = new MemoryStream();
            var jpegCodec = GetJpegCodec();
            if (jpegCodec is not null)
            {
                using var encoderParams = new EncoderParameters(1);
                encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)clampedQuality);
                target.Save(ms, jpegCodec, encoderParams);
            }
            else
            {
                target.Save(ms, ImageFormat.Jpeg);
            }

            var bytes = ms.ToArray();
            return new CapturedScreenshot(
                Convert.ToBase64String(bytes),
                target.Width,
                target.Height,
                bytes.Length);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static ImageCodecInfo? GetJpegCodec()
    {
        foreach (var codec in ImageCodecInfo.GetImageEncoders())
        {
            if (codec.FormatID == ImageFormat.Jpeg.Guid)
            {
                return codec;
            }
        }
        return null;
    }
}
