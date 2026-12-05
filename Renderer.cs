using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace DeskStats;

public sealed class Renderer : IDisposable
{
    private readonly string _uiFontFamily;
    private readonly string _monoFontFamily;

    public Renderer()
    {
        _uiFontFamily = "Segoe UI";
        _monoFontFamily = "Consolas";
    }

    public Bitmap Render(TelemetrySnapshot snap, AppConfig config, float dpiScale, bool isUnlocked, int maxHeightPx)
    {
        int width = Math.Max(120, (int)Math.Round(config.ColumnWidth * dpiScale));
        int padX = (int)Math.Round(10 * dpiScale);
        int innerWidth = width - (padX * 2);

        Color accent = config.GetAccentColor();
        Color textPrimary = Color.FromArgb(250, 252, 255);
        Color textSecondary = Color.FromArgb(218, 226, 235);
        Color textMuted = Color.FromArgb(185, 200, 215);

        using var headerFont = new Font(_uiFontFamily, 11.5f * dpiScale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font(_uiFontFamily, 13f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var subFont = new Font(_uiFontFamily, 12f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var valueFont = new Font(_monoFontFamily, 13f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var valueSmallFont = new Font(_monoFontFamily, 12f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);

        // Two-pass approach: measure exact height first, then allocate exact Bitmap
        int totalHeight = ComputeLayoutHeight(snap, dpiScale, isUnlocked, headerFont, labelFont, subFont, valueFont, valueSmallFont);
        int height = Math.Clamp(totalHeight, 64, Math.Max(64, maxHeightPx));

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        g.Clear(Color.Transparent);

        float y = 8f * dpiScale;

        if (isUnlocked)
        {
            using var grabBrush = new SolidBrush(Color.FromArgb(32, 20, 24, 30));
            g.FillRectangle(grabBrush, 1f, 1f, width - 2f, height - 2f);

            using var dashPen = new Pen(Color.FromArgb(180, accent), Math.Max(1f, 1.2f * dpiScale))
            {
                DashStyle = DashStyle.Dash
            };
            g.DrawRectangle(dashPen, 1f, 1f, width - 2f, height - 2f);

            DrawShadowText(g, "UNLOCKED · DRAG TO MOVE (CTRL+ALT+D)", subFont, accent,
                new RectangleF(padX, y, innerWidth, subFont.Height + 4f * dpiScale), StringAlignment.Center, dpiScale: dpiScale);
            y += subFont.Height + 6f * dpiScale;
        }

        // 1. CPU
        y = DrawSectionHeader(g, "CPU", padX, y, innerWidth, headerFont, textMuted, dpiScale);
        string cpuRight = snap.Hwinfo.CpuPackageTemp is { } cpuTemp
            ? $"{snap.CpuPercent:0}%  {FormatTemp(cpuTemp)}"
            : $"{snap.CpuPercent:0}%";
        y = DrawLabelValueRow(g, "Utilization", cpuRight, padX, y, innerWidth, labelFont, valueFont, textPrimary, GetThresholdColor(snap.CpuPercent, accent), dpiScale);
        y = DrawProgressBar(g, snap.CpuPercent, padX, y, innerWidth, GetThresholdColor(snap.CpuPercent, accent), dpiScale);
        y = DrawSparkline(g, snap.CpuHistory, 0f, 100f, padX, y, innerWidth, 26f * dpiScale, accent, dpiScale);
        y += 10f * dpiScale;

        // 2. MEMORY
        y = DrawSectionHeader(g, "MEMORY", padX, y, innerWidth, headerFont, textMuted, dpiScale);
        string memRight = $"{snap.RamUsedGb:0.0} / {snap.RamTotalGb:0.0} GB ({snap.RamPercent:0}%)";
        y = DrawLabelValueRow(g, "Physical", memRight, padX, y, innerWidth, labelFont, valueFont, textPrimary, GetThresholdColor(snap.RamPercent, accent), dpiScale);
        y = DrawProgressBar(g, snap.RamPercent, padX, y, innerWidth, GetThresholdColor(snap.RamPercent, accent), dpiScale);
        y += 10f * dpiScale;

        // 3. GPU
        y = DrawSectionHeader(g, "GPU", padX, y, innerWidth, headerFont, textMuted, dpiScale);
        if (snap.HasGpuData)
        {
            if (snap.GpuLoadPercent is { } gpuLoad)
            {
                string gpuRight = $"{gpuLoad:0}%";
                if (!string.IsNullOrEmpty(snap.GpuTempText))
                    gpuRight += $"  {snap.GpuTempText}";
                if (snap.GpuPowerWatts is { } gpuPwr)
                    gpuRight += $"  {gpuPwr:0}W";

                y = DrawLabelValueRow(g, "Core", gpuRight, padX, y, innerWidth, labelFont, valueFont, textPrimary, GetThresholdColor(gpuLoad, accent), dpiScale);
                y = DrawProgressBar(g, gpuLoad, padX, y, innerWidth, GetThresholdColor(gpuLoad, accent), dpiScale);
                y = DrawSparkline(g, snap.GpuLoadHistory, 0f, 100f, padX, y, innerWidth, 24f * dpiScale, accent, dpiScale);
            }
            else if (!string.IsNullOrEmpty(snap.GpuTempText))
            {
                y = DrawLabelValueRow(g, "Temperature", snap.GpuTempText, padX, y, innerWidth, labelFont, valueFont, textPrimary, textPrimary, dpiScale);
            }

            if (snap.GpuVramPercent is { } vramPct && !string.IsNullOrEmpty(snap.GpuVramText))
            {
                y = DrawLabelValueRow(g, "VRAM", snap.GpuVramText, padX, y, innerWidth, subFont, valueSmallFont, textSecondary, GetThresholdColor(vramPct, accent), dpiScale);
                y = DrawProgressBar(g, vramPct, padX, y, innerWidth, GetThresholdColor(vramPct, accent), dpiScale);
            }
            else if (!string.IsNullOrEmpty(snap.GpuVramText))
            {
                y = DrawLabelValueRow(g, "VRAM Used", snap.GpuVramText, padX, y, innerWidth, subFont, valueSmallFont, textSecondary, textPrimary, dpiScale);
            }
        }
        else
        {
            DrawShadowText(g, "No GPU telemetry (enable GPU in HWiNFO64 Gadget)", subFont, textMuted,
                new RectangleF(padX, y, innerWidth, subFont.Height + 4f * dpiScale), StringAlignment.Near, ellipsis: true, dpiScale: dpiScale);
            y += subFont.Height + 6f * dpiScale;
        }
        y += 10f * dpiScale;

        // 4. THERMALS
        if (snap.Hwinfo.IsAvailable && snap.Hwinfo.Thermals.Count > 0)
        {
            y = DrawSectionHeader(g, "THERMALS", padX, y, innerWidth, headerFont, textMuted, dpiScale);
            foreach (var t in snap.Hwinfo.Thermals)
            {
                Color tempColor = GetTempColor(t.ValueRaw, t.Unit, textPrimary);
                y = DrawLabelValueRow(g, CleanSensorLabel(t.Label), FormatTemp(t), padX, y, innerWidth, subFont, valueSmallFont, textSecondary, tempColor, dpiScale);
            }
            y += 10f * dpiScale;
        }

        // 5. COOLING
        if (snap.Hwinfo.IsAvailable && snap.Hwinfo.Fans.Count > 0)
        {
            y = DrawSectionHeader(g, "COOLING", padX, y, innerWidth, headerFont, textMuted, dpiScale);
            foreach (var f in snap.Hwinfo.Fans)
            {
                y = DrawLabelValueRow(g, CleanSensorLabel(f.Label), $"{f.ValueRaw:0} RPM", padX, y, innerWidth, subFont, valueSmallFont, textSecondary, textPrimary, dpiScale);
            }
            y += 10f * dpiScale;
        }

        // 6. STORAGE
        if (snap.Drives.Count > 0)
        {
            y = DrawSectionHeader(g, "STORAGE", padX, y, innerWidth, headerFont, textMuted, dpiScale);
            foreach (var d in snap.Drives)
            {
                string title = string.IsNullOrEmpty(d.VolumeLabel) ? d.DriveLetter : $"{d.DriveLetter} {d.VolumeLabel}";
                string spaceText = $"{d.UsedGb:0}/{d.TotalGb:0} GB";
                y = DrawLabelValueRow(g, title, spaceText, padX, y, innerWidth, subFont, valueSmallFont, textPrimary, textSecondary, dpiScale);
                y = DrawProgressBar(g, d.UsedPercent, padX, y, innerWidth, GetThresholdColor(d.UsedPercent, accent), dpiScale);

                string ioText = $"R: {FormatRate(d.ReadBytesPerSec)}  W: {FormatRate(d.WriteBytesPerSec)}";
                float ioHeight = valueSmallFont.Height + 3f * dpiScale;
                DrawShadowText(g, ioText, valueSmallFont, textMuted,
                    new RectangleF(padX, y, innerWidth, ioHeight), StringAlignment.Far, dpiScale: dpiScale);
                y += ioHeight + 2f * dpiScale;
            }
            y += 10f * dpiScale;
        }

        // 7. NETWORK
        y = DrawSectionHeader(g, "NETWORK", padX, y, innerWidth, headerFont, textMuted, dpiScale);
        if (snap.HasActiveNetwork)
        {
            Color upColor = Color.FromArgb(0x80, 0xCB, 0xC4);
            string netText = $"↓ {FormatRate(snap.NetDownloadBytesPerSec)}   ↑ {FormatRate(snap.NetUploadBytesPerSec)}";
            y = DrawLabelValueRow(g, "Throughput", netText, padX, y, innerWidth, subFont, valueSmallFont, textSecondary, textPrimary, dpiScale);

            float maxNet = Math.Max(64f * 1024f, Math.Max(MaxOf(snap.NetDownloadHistory), MaxOf(snap.NetUploadHistory)));
            y = DrawDualSparkline(g, snap.NetDownloadHistory, snap.NetUploadHistory, maxNet, padX, y, innerWidth, 28f * dpiScale, accent, upColor, dpiScale);
        }
        else
        {
            DrawShadowText(g, "No active network adapter", subFont, textMuted,
                new RectangleF(padX, y, innerWidth, subFont.Height + 4f * dpiScale), StringAlignment.Near, dpiScale: dpiScale);
        }

        return bitmap;
    }

    public Bitmap RenderTaskbar(TelemetrySnapshot snap, AppConfig config, float dpiScale, bool isUnlocked, int taskbarHeightPx)
    {
        int width = Math.Max(150, (int)Math.Round(196f * dpiScale));
        int height = Math.Clamp(
            taskbarHeightPx - (int)Math.Round(2f * dpiScale),
            (int)Math.Round(38f * dpiScale),
            (int)Math.Round(46f * dpiScale));

        int padX = (int)Math.Round(8f * dpiScale);

        Color accent = config.GetAccentColor();
        Color valueWhite = Color.FromArgb(255, 255, 255);
        Color labelSilver = Color.FromArgb(212, 222, 232);
        Color downArrowColor = Color.FromArgb(0x64, 0xB5, 0xF6);
        Color upArrowColor = Color.FromArgb(0x80, 0xCB, 0xC4);

        using var labelFont = new Font(_uiFontFamily, 12f * dpiScale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var valueFont = new Font(_monoFontFamily, 13f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        if (isUnlocked)
        {
            using var grabBrush = new SolidBrush(Color.FromArgb(48, 20, 24, 30));
            g.FillRectangle(grabBrush, 1f, 1f, width - 2f, height - 2f);

            using var dashPen = new Pen(Color.FromArgb(190, accent), Math.Max(1f, 1.2f * dpiScale))
            {
                DashStyle = DashStyle.Dash
            };
            g.DrawRectangle(dashPen, 1f, 1f, width - 2f, height - 2f);
        }

        float rowHeight = Math.Max(labelFont.Height, valueFont.Height) + 2f * dpiScale;
        float totalContentH = rowHeight * 2f;
        float topY = MathF.Max(1f * dpiScale, (height - totalContentH) / 2f);
        float row1Y = topY;
        float row2Y = topY + rowHeight;

        float leftColX = padX;
        float leftLabelW = 46f * dpiScale;
        float leftValX = leftColX + 38f * dpiScale;
        float leftValW = 36f * dpiScale;

        float rightColX = leftColX + 84f * dpiScale;
        float arrowW = 18f * dpiScale;
        float netValX = rightColX + 14f * dpiScale;
        float netValW = Math.Max(40f, width - padX - netValX);

        Color cpuColor = GetTaskbarThresholdColor(snap.CpuPercent, valueWhite);
        Color memColor = GetTaskbarThresholdColor(snap.RamPercent, valueWhite);

        // Left Column: CPU & MEM
        DrawTaskbarText(g, "CPU", labelFont, labelSilver, new RectangleF(leftColX, row1Y, leftLabelW, rowHeight), StringAlignment.Near, dpiScale);
        DrawTaskbarText(g, $"{snap.CpuPercent:0}%", valueFont, cpuColor, new RectangleF(leftValX, row1Y, leftValW, rowHeight), StringAlignment.Far, dpiScale);

        DrawTaskbarText(g, "MEM", labelFont, labelSilver, new RectangleF(leftColX, row2Y, leftLabelW, rowHeight), StringAlignment.Near, dpiScale);
        DrawTaskbarText(g, $"{snap.RamPercent:0}%", valueFont, memColor, new RectangleF(leftValX, row2Y, leftValW, rowHeight), StringAlignment.Far, dpiScale);

        // Right Column: Download & Upload
        string downText = snap.HasActiveNetwork ? FormatRate(snap.NetDownloadBytesPerSec) : "--";
        string upText = snap.HasActiveNetwork ? FormatRate(snap.NetUploadBytesPerSec) : "--";

        DrawTaskbarText(g, "↓", labelFont, downArrowColor, new RectangleF(rightColX, row1Y, arrowW, rowHeight), StringAlignment.Near, dpiScale);
        DrawTaskbarText(g, downText, valueFont, valueWhite, new RectangleF(netValX, row1Y, netValW, rowHeight), StringAlignment.Near, dpiScale);

        DrawTaskbarText(g, "↑", labelFont, upArrowColor, new RectangleF(rightColX, row2Y, arrowW, rowHeight), StringAlignment.Near, dpiScale);
        DrawTaskbarText(g, upText, valueFont, valueWhite, new RectangleF(netValX, row2Y, netValW, rowHeight), StringAlignment.Near, dpiScale);

        return bitmap;
    }

    private static int ComputeLayoutHeight(
        TelemetrySnapshot snap,
        float dpiScale,
        bool isUnlocked,
        Font headerFont,
        Font labelFont,
        Font subFont,
        Font valueFont,
        Font valueSmallFont)
    {
        float headerH = headerFont.Height + 5f * dpiScale;
        float mainRowH = Math.Max(labelFont.Height, valueFont.Height) + 4f * dpiScale;
        float subRowH = Math.Max(subFont.Height, valueSmallFont.Height) + 4f * dpiScale;
        float barH = Math.Max(2.5f, 3f * dpiScale) + 6f * dpiScale;
        float ioRowH = valueSmallFont.Height + 5f * dpiScale;

        float y = 8f * dpiScale;
        if (isUnlocked) y += subFont.Height + 6f * dpiScale;

        // CPU
        y += headerH + mainRowH + barH + (26f * dpiScale + 4f * dpiScale) + 10f * dpiScale;
        // MEMORY
        y += headerH + mainRowH + barH + 10f * dpiScale;
        // GPU
        y += headerH;
        if (snap.HasGpuData)
        {
            if (snap.GpuLoadPercent is not null)
                y += mainRowH + barH + (24f * dpiScale + 4f * dpiScale);
            else if (!string.IsNullOrEmpty(snap.GpuTempText))
                y += mainRowH;

            if (snap.GpuVramPercent is not null && !string.IsNullOrEmpty(snap.GpuVramText))
                y += subRowH + barH;
            else if (!string.IsNullOrEmpty(snap.GpuVramText))
                y += subRowH;
        }
        else
        {
            y += subFont.Height + 6f * dpiScale;
        }
        y += 10f * dpiScale;

        // THERMALS
        if (snap.Hwinfo.IsAvailable && snap.Hwinfo.Thermals.Count > 0)
        {
            y += headerH + (snap.Hwinfo.Thermals.Count * subRowH) + 10f * dpiScale;
        }

        // COOLING
        if (snap.Hwinfo.IsAvailable && snap.Hwinfo.Fans.Count > 0)
        {
            y += headerH + (snap.Hwinfo.Fans.Count * subRowH) + 10f * dpiScale;
        }

        // STORAGE
        if (snap.Drives.Count > 0)
        {
            y += headerH + (snap.Drives.Count * (subRowH + barH + ioRowH)) + 10f * dpiScale;
        }

        // NETWORK
        y += headerH + (snap.HasActiveNetwork ? (subRowH + (28f * dpiScale + 4f * dpiScale)) : (subFont.Height + 6f * dpiScale)) + 8f * dpiScale;

        return (int)Math.Ceiling(y);
    }

    private static float DrawSectionHeader(Graphics g, string title, float x, float y, float width, Font font, Color color, float dpiScale)
    {
        DrawShadowText(g, title, font, color, new RectangleF(x, y, width, font.Height + 2f * dpiScale), StringAlignment.Near, dpiScale: dpiScale);
        using var lineShadow = new Pen(Color.FromArgb(90, 0, 0, 0), Math.Max(1f, dpiScale));
        using var linePen = new Pen(Color.FromArgb(65, 255, 255, 255), Math.Max(1f, dpiScale));
        float lineY = y + font.Height + 1.5f * dpiScale;
        g.DrawLine(lineShadow, x, lineY + dpiScale, x + width, lineY + dpiScale);
        g.DrawLine(linePen, x, lineY, x + width, lineY);
        return y + font.Height + 5f * dpiScale;
    }

    private static float DrawLabelValueRow(
        Graphics g,
        string label,
        string value,
        float x,
        float y,
        float width,
        Font labelFont,
        Font valueFont,
        Color labelColor,
        Color valueColor,
        float dpiScale)
    {
        float rowHeight = Math.Max(labelFont.Height, valueFont.Height) + 4f * dpiScale;
        var rect = new RectangleF(x, y, width, rowHeight);

        SizeF valSize = g.MeasureString(value, valueFont);
        float maxLabelWidth = Math.Max(20f, width - valSize.Width - 6f * dpiScale);
        var labelRect = new RectangleF(x, y, maxLabelWidth, rowHeight);

        DrawShadowText(g, label, labelFont, labelColor, labelRect, StringAlignment.Near, ellipsis: true, dpiScale: dpiScale);
        DrawShadowText(g, value, valueFont, valueColor, rect, StringAlignment.Far, dpiScale: dpiScale);

        return y + rowHeight;
    }

    private static float DrawProgressBar(Graphics g, double percent, float x, float y, float width, Color fillColor, float dpiScale)
    {
        float barHeight = Math.Max(2.5f, 3f * dpiScale);
        float radius = barHeight / 2f;
        float clamped = (float)Math.Clamp(percent, 0.0, 100.0);

        // Soft drop shadow underneath bar
        using (var shadowPath = CreateRoundedRect(x, y + Math.Max(1f, dpiScale), width, barHeight, radius))
        using (var shadowBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
        {
            g.FillPath(shadowBrush, shadowPath);
        }

        // Translucent track
        using (var trackPath = CreateRoundedRect(x, y, width, barHeight, radius))
        using (var trackBrush = new SolidBrush(Color.FromArgb(55, 255, 255, 255)))
        {
            g.FillPath(trackBrush, trackPath);
        }

        if (clamped > 0.5f)
        {
            float fillWidth = Math.Max(barHeight, (width * clamped) / 100f);
            using var fillPath = CreateRoundedRect(x, y, fillWidth, barHeight, radius);
            using var fillBrush = new SolidBrush(Color.FromArgb(230, fillColor));
            g.FillPath(fillBrush, fillPath);
        }

        return y + barHeight + 6f * dpiScale;
    }

    private static float DrawSparkline(
        Graphics g,
        float[] samples,
        float minVal,
        float maxVal,
        float x,
        float y,
        float width,
        float height,
        Color strokeColor,
        float dpiScale)
    {
        if (samples.Length < 2)
            return y + height + 4f * dpiScale;

        PointF[] pts = BuildSparklinePoints(samples, minVal, maxVal, x, y, width, height);
        DrawSparklineSeries(g, pts, y, height, strokeColor, fillGradient: true, dpiScale);
        return y + height + 4f * dpiScale;
    }

    private static float DrawDualSparkline(
        Graphics g,
        float[] primarySamples,
        float[] secondarySamples,
        float maxVal,
        float x,
        float y,
        float width,
        float height,
        Color primaryColor,
        Color secondaryColor,
        float dpiScale)
    {
        if (primarySamples.Length >= 2)
        {
            PointF[] pts1 = BuildSparklinePoints(primarySamples, 0f, maxVal, x, y, width, height);
            DrawSparklineSeries(g, pts1, y, height, primaryColor, fillGradient: true, dpiScale);
        }

        if (secondarySamples.Length >= 2)
        {
            PointF[] pts2 = BuildSparklinePoints(secondarySamples, 0f, maxVal, x, y, width, height);
            DrawSparklineSeries(g, pts2, y, height, secondaryColor, fillGradient: false, dpiScale);
        }

        return y + height + 4f * dpiScale;
    }

    private static PointF[] BuildSparklinePoints(float[] samples, float minVal, float maxVal, float x, float y, float width, float height)
    {
        int count = samples.Length;
        var pts = new PointF[count];
        float range = Math.Max(0.001f, maxVal - minVal);
        float stepX = width / Math.Max(1, count - 1);

        for (int i = 0; i < count; i++)
        {
            float norm = Math.Clamp((samples[i] - minVal) / range, 0f, 1f);
            float px = x + (i * stepX);
            float py = y + height - (norm * (height - 2f)) - 1f;
            pts[i] = new PointF(px, py);
        }

        return pts;
    }

    private static void DrawSparklineSeries(Graphics g, PointF[] pts, float topY, float height, Color color, bool fillGradient, float dpiScale)
    {
        if (fillGradient && pts.Length >= 2)
        {
            using var areaPath = new GraphicsPath();
            areaPath.AddLines(pts);
            areaPath.AddLine(pts[^1].X, topY + height, pts[0].X, topY + height);
            areaPath.CloseFigure();

            using var gradBrush = new LinearGradientBrush(
                new RectangleF(pts[0].X, topY, Math.Max(1f, pts[^1].X - pts[0].X), height),
                Color.FromArgb(65, color),
                Color.FromArgb(4, color),
                LinearGradientMode.Vertical);
            g.FillPath(gradBrush, areaPath);
        }

        // Subtle shadow stroke
        float strokeWidth = Math.Max(1f, 1.2f * dpiScale);
        PointF[] shadowPts = new PointF[pts.Length];
        float offset = Math.Max(1f, dpiScale);
        for (int i = 0; i < pts.Length; i++)
            shadowPts[i] = new PointF(pts[i].X, pts[i].Y + offset);

        using (var shadowPen = new Pen(Color.FromArgb(110, 0, 0, 0), strokeWidth))
        {
            shadowPen.LineJoin = LineJoin.Round;
            g.DrawLines(shadowPen, shadowPts);
        }

        using (var pen = new Pen(Color.FromArgb(225, color), strokeWidth))
        {
            pen.LineJoin = LineJoin.Round;
            g.DrawLines(pen, pts);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(width, height));
        if (d <= 0.5f)
        {
            path.AddRectangle(new RectangleF(x, y, width, height));
            return path;
        }

        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void DrawShadowText(
        Graphics g,
        string text,
        Font font,
        Color color,
        RectangleF rect,
        StringAlignment align,
        bool ellipsis = false,
        float dpiScale = 1f)
    {
        using var sf = new StringFormat(StringFormatFlags.NoWrap)
        {
            Alignment = align,
            LineAlignment = StringAlignment.Near,
            Trimming = ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None
        };

        int off = Math.Max(1, (int)Math.Round(dpiScale));
        var baseRect = new RectangleF(
            MathF.Round(rect.X),
            MathF.Round(rect.Y),
            rect.Width,
            rect.Height);

        // Crisp integer-aligned shadow passes for wallpaper legibility
        using var shadowSoft = new SolidBrush(Color.FromArgb(110, 0, 0, 0));
        using var shadowCore = new SolidBrush(Color.FromArgb(185, 0, 0, 0));
        using var fg = new SolidBrush(color);

        g.DrawString(text, font, shadowSoft, new RectangleF(baseRect.X, baseRect.Y + off, baseRect.Width, baseRect.Height), sf);
        g.DrawString(text, font, shadowCore, new RectangleF(baseRect.X + off, baseRect.Y + off, baseRect.Width, baseRect.Height), sf);
        g.DrawString(text, font, fg, baseRect, sf);
    }

    private static void DrawTaskbarText(
        Graphics g,
        string text,
        Font font,
        Color color,
        RectangleF rect,
        StringAlignment align,
        float dpiScale)
    {
        using var sf = new StringFormat(StringFormatFlags.NoWrap)
        {
            Alignment = align,
            LineAlignment = StringAlignment.Center
        };

        int off = Math.Max(1, (int)Math.Round(dpiScale));
        var baseRect = new RectangleF(
            MathF.Round(rect.X),
            MathF.Round(rect.Y),
            rect.Width,
            rect.Height);

        using var shadow = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
        using var fg = new SolidBrush(color);

        g.DrawString(text, font, shadow, new RectangleF(baseRect.X, baseRect.Y + off, baseRect.Width, baseRect.Height), sf);
        g.DrawString(text, font, fg, baseRect, sf);
    }

    private static Color GetTaskbarThresholdColor(double percent, Color normalColor)
    {
        if (percent >= 92.0) return Color.FromArgb(0xFF, 0x6E, 0x6E);
        if (percent >= 80.0) return Color.FromArgb(0xFF, 0xCA, 0x28);
        return normalColor;
    }

    private static Color GetThresholdColor(double percent, Color accent)
    {
        if (percent >= 92.0) return Color.FromArgb(0xE5, 0x73, 0x73); // Coral
        if (percent >= 80.0) return Color.FromArgb(0xFF, 0xB7, 0x4D); // Warm Amber
        return accent;
    }

    private static Color GetTempColor(double temp, string unit, Color defaultColor)
    {
        double celsius = unit.Contains('F', StringComparison.OrdinalIgnoreCase)
            ? (temp - 32.0) * (5.0 / 9.0)
            : temp;

        if (celsius >= 90.0) return Color.FromArgb(0xE5, 0x73, 0x73);
        if (celsius >= 80.0) return Color.FromArgb(0xFF, 0xB7, 0x4D);
        return defaultColor;
    }

    private static string FormatTemp(HwinfoSensorEntry entry)
    {
        string unit = entry.Unit.StartsWith("°", StringComparison.Ordinal) ? entry.Unit : $"°{entry.Unit}";
        return $"{entry.ValueRaw:0}{unit}";
    }

    private static string FormatSensorValue(HwinfoSensorEntry entry)
    {
        if (entry.Unit.Equals("MB", StringComparison.OrdinalIgnoreCase) && entry.ValueRaw >= 1024.0)
            return $"{entry.ValueRaw / 1024.0:0.0} GB";
        return $"{entry.ValueRaw:0.#} {entry.Unit}";
    }

    private static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec < 1024.0)
            return "0 KB/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024.0)
            return $"{kb:0} KB/s";
        double mb = kb / 1024.0;
        return mb < 100.0 ? $"{mb:0.0} MB/s" : $"{mb:0} MB/s";
    }

    private static string CleanSensorLabel(string label)
    {
        return label
            .Replace("Temperature", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(Tctl/Tdie)", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static float MaxOf(float[] arr)
    {
        float max = 0f;
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i] > max) max = arr[i];
        }
        return max;
    }

    public void Dispose()
    {
        // No unmanaged resources held across renders
    }
}
