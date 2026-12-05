using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GooglyRealtime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace GooglyWindows;

/// <summary>
/// Captures the main display excluding Bluey's own windows and mouse cursor, runs
/// <c>Windows.Media.Ocr</c> + <see cref="ControlsReader"/> in parallel, and builds a
/// resized JPEG + <see cref="ScreenSnapshot"/>. Port of <c>Mac/ScreenReader.swift</c>.
/// </summary>
internal static class ScreenReader
{
    public sealed record CaptureResult(ScreenSnapshot Snapshot, string JpegBase64, bool BlockedByAdmin, IntPtr TargetHwnd = default);

    private static readonly Lazy<OcrEngine?> LazyOcr = new(() =>
        OcrEngine.TryCreateFromUserProfileLanguages() ??
        OcrEngine.TryCreateFromLanguage(new Language("en-US")));

    public static async Task<CaptureResult> CaptureAsync(
        OverlayWindow overlay,
        ReportWindow? reports = null,
        CancellationToken ct = default)
    {
        var dipBounds = await overlay.Dispatcher.InvokeAsync(() => overlay.ScreenBounds);
        if (dipBounds.Width <= 0 || dipBounds.Height <= 0)
            throw new InvalidOperationException("I couldn't find the main display to look at.");

        var needHide = await overlay.Dispatcher.InvokeAsync(() =>
            !overlay.ExcludedFromCapture || (reports is not null && reports.IsVisible && !reports.ExcludedFromCapture));

        var prevOverlayOpacity = 1.0;
        var prevReportOpacity = 1.0;
        if (needHide)
        {
            await overlay.Dispatcher.InvokeAsync(() =>
            {
                prevOverlayOpacity = overlay.Opacity;
                overlay.Opacity = 0;
                if (reports is not null && reports.IsVisible)
                {
                    prevReportOpacity = reports.Opacity;
                    reports.Opacity = 0;
                }
            });
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        byte[]? bgra;
        int pxW;
        int pxH;
        try
        {
            bgra = NativeMethods.CapturePrimaryScreenBgra(out pxW, out pxH);
        }
        finally
        {
            if (needHide)
            {
                await overlay.Dispatcher.InvokeAsync(() =>
                {
                    overlay.Opacity = prevOverlayOpacity;
                    if (reports is not null && reports.IsVisible)
                        reports.Opacity = prevReportOpacity;
                });
            }
        }

        if (bgra is null || pxW <= 0 || pxH <= 0)
            throw new InvalidOperationException("I couldn't capture the main display to look at.");

        var scaleX = pxW / dipBounds.Width;
        var scaleY = pxH / dipBounds.Height;

        var controlsTask = Task.Run(() => ControlsReader.Read(dipBounds, scaleX, scaleY), ct);
        var ocrTask = RecognizeAsync(bgra, pxW, pxH, scaleX, scaleY);
        var jpegTask = Task.Run(() => EncodeScaledJpegBase64(bgra, pxW, pxH), ct);

        await Task.WhenAll(controlsTask, ocrTask, jpegTask).ConfigureAwait(false);

        var controlsResult = controlsTask.Result;
        var ocrEntries = ocrTask.Result;
        var snapshot = new ScreenSnapshot(dipBounds, controlsResult.AppName, controlsResult.Controls, ocrEntries);
        return new CaptureResult(snapshot, jpegTask.Result, controlsResult.BlockedByAdmin, controlsResult.TargetHwnd);
    }

    public static (double ScaleX, double ScaleY) GetPrimaryScale(OverlayWindow overlay)
    {
        var dip = overlay.ScreenBounds;
        var pxW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
        var pxH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        var sx = dip.Width > 0 && pxW > 0 ? pxW / dip.Width : 1.0;
        var sy = dip.Height > 0 && pxH > 0 ? pxH / dip.Height : 1.0;
        return (sx, sy);
    }

    private static async Task<IReadOnlyList<OcrLineEntry>> RecognizeAsync(
        byte[] bgra,
        int pxW,
        int pxH,
        double scaleX,
        double scaleY)
    {
        var engine = LazyOcr.Value;
        if (engine is null) return Array.Empty<OcrLineEntry>();

        using var sbmp = SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            pxW,
            pxH,
            BitmapAlphaMode.Premultiplied);

        var result = await engine.RecognizeAsync(sbmp).AsTask().ConfigureAwait(false);
        if (result.Lines is null || result.Lines.Count == 0)
            return Array.Empty<OcrLineEntry>();

        var rawLines = new List<RawOcrLine>(result.Lines.Count);
        foreach (var line in result.Lines)
        {
            var words = line.Words;
            if (words is null || words.Count == 0) continue;

            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            var rawWords = new List<RawOcrWord>(words.Count);

            foreach (var word in words)
            {
                var r = word.BoundingRect;
                minX = Math.Min(minX, r.X);
                minY = Math.Min(minY, r.Y);
                maxX = Math.Max(maxX, r.X + r.Width);
                maxY = Math.Max(maxY, r.Y + r.Height);

                var wordDip = new RectBox(
                    r.X / scaleX,
                    r.Y / scaleY,
                    Math.Max(1, r.Width / scaleX),
                    Math.Max(1, r.Height / scaleY));
                rawWords.Add(new RawOcrWord(word.Text, wordDip));
            }

            if (double.IsInfinity(minX)) continue;

            var lineDip = new RectBox(
                minX / scaleX,
                minY / scaleY,
                Math.Max(1, (maxX - minX) / scaleX),
                Math.Max(1, (maxY - minY) / scaleY));
            rawLines.Add(new RawOcrLine(
                line.Text,
                minY / Math.Max(1, pxH),
                minX / Math.Max(1, pxW),
                lineDip,
                rawWords));
        }

        return ScreenLayoutMath.BuildOcrEntries(rawLines);
    }

    private static string EncodeScaledJpegBase64(byte[] bgra, int pxW, int pxH)
    {
        var src = BitmapSource.Create(pxW, pxH, 96, 96, PixelFormats.Bgra32, null, bgra, pxW * 4);
        src.Freeze();

        var (targetW, targetH) = ScreenLayoutMath.FitMaxEdge(pxW, pxH, ScreenLayoutMath.MaxImageEdgePx);
        BitmapSource output = src;
        if (targetW != pxW || targetH != pxH)
        {
            var scaled = new TransformedBitmap(
                src,
                new ScaleTransform((double)targetW / pxW, (double)targetH / pxH));
            scaled.Freeze();
            output = scaled;
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(output));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return Convert.ToBase64String(ms.ToArray());
    }
}
