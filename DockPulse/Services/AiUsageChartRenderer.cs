using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace DockPulse.Services;

public static class AiUsageChartRenderer
{
    /// <summary>Cards in the details pane: as wide as the Dock panel's right side.</summary>
    public const int DetailsWidth = 446;
    public const int ProviderDetailsHeight = 175;
    public const int CompareDetailsHeight = 269;
    public const int CompareDashboardWidth = 480;
    public const int CompareDashboardHeight = 269;

    private readonly record struct Rgba(byte R, byte G, byte B, byte A = 255);

    private static readonly Rgba CardBg = new(28, 32, 40);
    private static readonly Rgba CardBorder = new(52, 59, 74);
    private static readonly Rgba GridLine = new(44, 50, 64);
    private static readonly Rgba TrackBg = new(36, 41, 52);
    private static readonly Rgba TextPrimary = new(241, 245, 249);
    private static readonly Rgba TextSecondary = new(156, 168, 188);
    private static readonly Rgba CyanBar = new(56, 189, 248);
    private static readonly Rgba VioletBar = new(167, 139, 250);
    private static readonly Rgba WarnBar = new(245, 158, 11);
    private static readonly Rgba WarnText = new(251, 191, 36);
    private static readonly Rgba DangerBar = new(244, 63, 94);
    private static readonly Rgba DangerOutline = new(244, 63, 94, 140);
    private static readonly Rgba DangerText = new(251, 113, 133);

    public static byte[] RenderProviderCardPng(
        AiProviderUsage provider,
        DateTimeOffset nowUtc,
        int width = DetailsWidth,
        int height = ProviderDetailsHeight,
        int scale = 1)
    {
        var canvas = new PixelCanvas(width, height, scale);
        canvas.FillRoundedRect(0, 0, width, height, 12, CardBg);
        canvas.DrawRoundedRectBorder(0, 0, width, height, 12, CardBorder);

        const int padL = 18;
        const int padR = 18;
        const int logoSize = 16;
        int barW = width - padL - padR;

        if (AiLogos.TryGetChartLogo(provider.Id, logoSize * scale, out var logo))
        {
            canvas.BlendImage(logo.Rgba, logo.Width, logo.Height, padL, 13, opacity: 1.0);
        }

        canvas.DrawText($"{provider.Name.ToUpperInvariant()} USAGE", padL + logoSize + 6, 14, TextPrimary, scale: 2);
        canvas.DrawText(provider.PlanSubtitle.ToUpperInvariant(), padL, 34, TextSecondary, scale: 1);

        if (!provider.HasData)
        {
            canvas.FillRoundedRect(padL, 68, barW, 12, 6, TrackBg);
            canvas.FillRoundedRect(padL, 122, barW, 12, 6, TrackBg);
            string msg = provider.UnavailableCardText.ToUpperInvariant();
            int msgW = PixelCanvas.MeasureText(msg, scale: 1);
            canvas.DrawText(msg, Math.Max(padL, (width - msgW) / 2), 95, TextSecondary, scale: 1);
            return EncodePng(canvas.RgbaBytes, canvas.Width, canvas.Height);
        }

        DrawWindowRow(canvas, provider.FiveHour, "5-HOUR WINDOW", CyanBar, rowY: 60, padL, width - padR, barW, nowUtc);
        DrawWindowRow(canvas, provider.Weekly, "WEEKLY LIMIT", VioletBar, rowY: 115, padL, width - padR, barW, nowUtc);

        return EncodePng(canvas.RgbaBytes, canvas.Width, canvas.Height);
    }

    public static byte[] RenderCompareCardPng(
        AiUsageSnapshot snapshot,
        bool weekly,
        DateTimeOffset nowUtc,
        int width = CompareDashboardWidth,
        int height = CompareDashboardHeight,
        int scale = 1)
    {
        var canvas = new PixelCanvas(width, height, scale);
        canvas.FillRoundedRect(0, 0, width, height, 12, CardBg);
        canvas.DrawRoundedRectBorder(0, 0, width, height, 12, CardBorder);

        const int padL = 18;
        const int padR = 18;
        int rightEdge = width - padR;
        int barW = width - padL - padR;

        string title = weekly ? "WEEKLY LIMIT" : "5-HOUR WINDOW";
        var providers = snapshot.Providers;

        string? tightName = null;
        int tightPct = int.MaxValue;
        for (int i = 0; i < providers.Count; i++)
        {
            var p = providers[i];
            if (!p.HasData)
            {
                continue;
            }

            var w = weekly ? p.Weekly : p.FiveHour;
            if (w is null)
            {
                continue;
            }

            if (w.RemainingPercent < tightPct)
            {
                tightPct = w.RemainingPercent;
                tightName = p.Name;
            }
        }

        string checkedAt = snapshot.CheckedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string sub = tightName is not null
            ? string.Create(CultureInfo.InvariantCulture, $"TIGHTEST: {tightName.ToUpperInvariant()} {tightPct}%  |  CHECKED {checkedAt}")
            : $"NO DATA  |  CHECKED {checkedAt}";

        canvas.DrawText(title, padL, 14, TextPrimary, scale: 2);
        canvas.DrawText(sub, padL, 34, TextSecondary, scale: 1);

        bool compact = height <= 190;
        int rowStart = compact ? 54 : 64;
        int rowStep = compact ? 38 : 62;
        int barOffset = compact ? 14 : 17;
        int barH = compact ? 11 : 16;
        int logoSize = compact ? 12 : 14;
        int logoOffsetY = compact ? -2 : -3;
        int nameX = padL + logoSize + 5;
        Rgba accentCol = weekly ? VioletBar : CyanBar;

        if (!compact && providers.Count > 0)
        {
            int gTop = rowStart + barOffset - 4;
            int gBot = rowStart + ((providers.Count - 1) * rowStep) + barOffset + barH + 4;
            double[] fracs = [0.25, 0.5, 0.75];
            foreach (double frac in fracs)
            {
                int gx = (int)Math.Round(padL + (barW * frac));
                canvas.DrawDashedVLine(gx, gTop, gBot, GridLine);
            }
        }

        for (int idx = 0; idx < providers.Count; idx++)
        {
            var p = providers[idx];
            int y = rowStart + (idx * rowStep);
            int by = y + barOffset;
            var window = p.HasData ? (weekly ? p.Weekly : p.FiveHour) : null;

            if (!p.HasData || window is null)
            {
                if (AiLogos.TryGetChartLogo(p.Id, logoSize * scale, out var dimLogo))
                {
                    canvas.BlendImage(dimLogo.Rgba, dimLogo.Width, dimLogo.Height, padL, y + logoOffsetY, opacity: 0.55);
                }

                canvas.DrawText(p.Name, nameX, y, TextSecondary, scale: 1);

                string unavail = !p.HasData && !string.IsNullOrWhiteSpace(p.UnavailableSubtitle)
                    ? p.UnavailableSubtitle
                    : "No data";
                int maxRightPx = Math.Max(24, rightEdge - (nameX + PixelCanvas.MeasureText(p.Name, scale: 1) + 8));
                string rightText = FitText(unavail, maxRightPx);
                int rightW = PixelCanvas.MeasureText(rightText, scale: 1);
                canvas.DrawText(rightText, rightEdge - rightW, y, TextSecondary, scale: 1);

                canvas.FillRoundedRect(padL, by, barW, barH, barH / 2, TrackBg);
                continue;
            }

            int pct = window.RemainingPercent;
            string resetShort = window.FormatResetShort(nowUtc);
            Rgba fillCol = pct == 0 ? DangerBar : pct <= 25 ? WarnBar : accentCol;
            Rgba txtCol = pct == 0 ? DangerText : pct <= 25 ? WarnText : TextPrimary;

            if (AiLogos.TryGetChartLogo(p.Id, logoSize * scale, out var logo))
            {
                canvas.BlendImage(logo.Rgba, logo.Width, logo.Height, padL, y + logoOffsetY, opacity: 1.0);
            }

            string leftLabel = string.Create(CultureInfo.InvariantCulture, $"{p.Name}  {pct}%");
            canvas.DrawText(leftLabel, nameX, y, txtCol, scale: 1);

            string resetLabel = string.Equals(resetShort, "Reset", StringComparison.Ordinal)
                ? "window reset"
                : $"resets in {resetShort}";
            int resetW = PixelCanvas.MeasureText(resetLabel, scale: 1);
            canvas.DrawText(resetLabel, rightEdge - resetW, y, pct == 0 ? DangerText : TextSecondary, scale: 1);

            canvas.FillRoundedRect(padL, by, barW, barH, barH / 2, TrackBg);
            if (pct > 0)
            {
                int fw = Math.Max(barH, (int)Math.Round(barW * Math.Min(100, pct) / 100.0));
                canvas.FillRoundedRect(padL, by, fw, barH, barH / 2, fillCol);
            }
            else
            {
                canvas.DrawRoundedRectBorder(padL, by, barW, barH, barH / 2, DangerOutline);
            }

            DrawNowMarker(canvas, window.GetNow(nowUtc), padL, by, barW, barH, withLabel: !compact);
        }

        if (!compact)
        {
            int scaleY = height - 20;
            canvas.DrawText("0%", padL, scaleY, TextSecondary, scale: 1);

            const string mid = "50%";
            int midW = PixelCanvas.MeasureText(mid, scale: 1);
            canvas.DrawText(mid, padL + (barW / 2) - (midW / 2), scaleY, TextSecondary, scale: 1);

            const string full = "100%";
            int fullW = PixelCanvas.MeasureText(full, scale: 1);
            canvas.DrawText(full, rightEdge - fullW, scaleY, TextSecondary, scale: 1);
        }

        return EncodePng(canvas.RgbaBytes, canvas.Width, canvas.Height);
    }

    private static string FitText(string text, int maxWidthPx)
    {
        if (PixelCanvas.MeasureText(text, scale: 1) <= maxWidthPx)
        {
            return text;
        }

        int maxChars = Math.Max(1, (maxWidthPx + 1) / 6);
        if (maxChars <= 3)
        {
            return text[..Math.Min(text.Length, maxChars)];
        }

        return string.Concat(text.AsSpan(0, Math.Min(text.Length, maxChars - 3)).TrimEnd(), "...");
    }

    private static void DrawWindowRow(
        PixelCanvas canvas,
        AiLimitWindow? window,
        string fallbackLabel,
        Rgba defaultColor,
        int rowY,
        int padL,
        int rightEdge,
        int barW,
        DateTimeOffset nowUtc)
    {
        if (window is null)
        {
            canvas.DrawText(fallbackLabel, padL, rowY, TextPrimary, scale: 1);
            const string noData = "NO DATA";
            int ndW = PixelCanvas.MeasureText(noData, scale: 1);
            canvas.DrawText(noData, rightEdge - ndW, rowY, TextSecondary, scale: 1);
            canvas.FillRoundedRect(padL, rowY + 15, barW, 11, 5, TrackBg);
            canvas.DrawText("WINDOW NOT REPORTED", padL, rowY + 31, TextSecondary, scale: 1);
            return;
        }

        int pct = window.RemainingPercent;
        Rgba fillCol = pct == 0 ? DangerBar : pct <= 25 ? WarnBar : defaultColor;
        Rgba pctCol = pct == 0 ? DangerText : TextPrimary;

        string label = window.Label.ToUpperInvariant();
        canvas.DrawText(label, padL, rowY, TextPrimary, scale: 1);

        string resetShort = window.FormatResetShort(nowUtc);
        string resetLine = string.Equals(resetShort, "Reset", StringComparison.Ordinal)
            ? "WINDOW RESET"
            : $"RESETS IN {resetShort.ToUpperInvariant()}";
        canvas.DrawText(resetLine, padL + PixelCanvas.MeasureText(label, scale: 1) + 12, rowY, TextSecondary, scale: 1);

        string pctLabel = pct == 0 ? "LIMIT REACHED" : string.Create(CultureInfo.InvariantCulture, $"{pct}% REMAINING");
        int pctW = PixelCanvas.MeasureText(pctLabel, scale: 1);
        canvas.DrawText(pctLabel, rightEdge - pctW, rowY, pctCol, scale: 1);

        int barY = rowY + 15;
        const int barH = 11;
        canvas.FillRoundedRect(padL, barY, barW, barH, 5, TrackBg);
        if (pct > 0)
        {
            int fw = Math.Max(barH, (int)Math.Round(barW * Math.Min(100, pct) / 100.0));
            canvas.FillRoundedRect(padL, barY, fw, barH, 5, fillCol);
        }

        DrawNowMarker(canvas, window.GetNow(nowUtc), padL, barY, barW, barH, withLabel: true);
    }

    /// <summary>
    /// A line across the bar for the current moment. The bars show what is left, so it sits at the share of time
    /// left: a bar that reaches past it means the limit will outlast the window at this pace.
    /// </summary>
    private static void DrawNowMarker(
        PixelCanvas canvas,
        (double TimeLeft, string Text)? now,
        int x,
        int y,
        int barW,
        int barH,
        bool withLabel)
    {
        if (now is not { } marker)
        {
            return;
        }

        int mx = Math.Clamp(x + (int)Math.Round(barW * marker.TimeLeft), x + 1, x + barW - 1);
        canvas.FillRect(mx - 2, y - 3, 4, barH + 6, CardBg);
        canvas.FillRect(mx - 1, y - 3, 2, barH + 6, TextPrimary);
        if (!withLabel)
        {
            return;
        }

        int textW = PixelCanvas.MeasureText(marker.Text, scale: 1);
        int tx = Math.Clamp(mx - (textW / 2), x, x + barW - textW);
        canvas.FillRect(tx - 3, y + barH + 4, textW + 6, 10, CardBg); // keeps the grid lines off the text
        canvas.DrawText(marker.Text, tx, y + barH + 5, TextSecondary, scale: 1);
    }

    private static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var output = new MemoryStream(width * height / 6);

        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        output.Write(pngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, "IHDR"u8, ihdr);

        int stride = width * 4;
        byte[] compressed;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] scanline = new byte[stride + 1];
                for (int y = 0; y < height; y++)
                {
                    scanline[0] = 1;
                    int rowStart = y * stride;
                    for (int x = 0; x < stride; x++)
                    {
                        byte cur = rgba[rowStart + x];
                        byte left = x >= 4 ? rgba[rowStart + x - 4] : (byte)0;
                        scanline[x + 1] = (byte)(cur - left);
                    }

                    zlib.Write(scanline, 0, scanline.Length);
                }
            }

            compressed = zlibOut.ToArray();
        }

        WriteChunk(output, "IDAT"u8, compressed);
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        WriteBigEndian(lenBytes, 0, (uint)data.Length);
        output.Write(lenBytes);
        output.Write(type);
        output.Write(data);

        uint crc = ComputeCrc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBigEndian(crcBytes, 0, crc);
        output.Write(crcBytes);
    }

    private static void WriteBigEndian(Span<byte> buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320U ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte b in type)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFU;
    }

    /// <summary>Takes 1x coordinates and draws them at <c>scale</c> pixels per unit.</summary>
    private sealed class PixelCanvas
    {
        private readonly int _scale;

        /// <summary>Width of the image in pixels.</summary>
        public int Width { get; }

        /// <summary>Height of the image in pixels.</summary>
        public int Height { get; }

        public byte[] RgbaBytes { get; }

        public PixelCanvas(int width, int height, int scale)
        {
            _scale = scale;
            Width = width * scale;
            Height = height * scale;
            RgbaBytes = new byte[Width * Height * 4];
        }

        private void SetPixel(int x, int y, Rgba c)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            {
                return;
            }

            int idx = ((y * Width) + x) * 4;
            if (c.A == 255)
            {
                RgbaBytes[idx] = c.R;
                RgbaBytes[idx + 1] = c.G;
                RgbaBytes[idx + 2] = c.B;
                RgbaBytes[idx + 3] = 255;
            }
            else if (c.A > 0)
            {
                int a = c.A;
                int invA = 255 - a;
                RgbaBytes[idx] = (byte)(((c.R * a) + (RgbaBytes[idx] * invA)) / 255);
                RgbaBytes[idx + 1] = (byte)(((c.G * a) + (RgbaBytes[idx + 1] * invA)) / 255);
                RgbaBytes[idx + 2] = (byte)(((c.B * a) + (RgbaBytes[idx + 2] * invA)) / 255);
                RgbaBytes[idx + 3] = (byte)Math.Min(255, RgbaBytes[idx + 3] + a);
            }
        }

        /// <summary>Draws an image at a 1x position; its size is already in pixels.</summary>
        public void BlendImage(byte[] rgba, int w, int h, int x, int y, double opacity = 1.0)
        {
            x *= _scale;
            y *= _scale;
            if (opacity <= 0 || w <= 0 || h <= 0)
            {
                return;
            }

            for (int sy = 0; sy < h; sy++)
            {
                int py = y + sy;
                if ((uint)py >= (uint)Height)
                {
                    continue;
                }

                for (int sx = 0; sx < w; sx++)
                {
                    int px = x + sx;
                    if ((uint)px >= (uint)Width)
                    {
                        continue;
                    }

                    int sIdx = ((sy * w) + sx) * 4;
                    double srcA = (rgba[sIdx + 3] / 255.0) * opacity;
                    if (srcA <= 0)
                    {
                        continue;
                    }

                    int dIdx = ((py * Width) + px) * 4;
                    double invA = 1.0 - srcA;
                    RgbaBytes[dIdx] = (byte)Math.Clamp(Math.Round((rgba[sIdx] * srcA) + (RgbaBytes[dIdx] * invA)), 0, 255);
                    RgbaBytes[dIdx + 1] = (byte)Math.Clamp(Math.Round((rgba[sIdx + 1] * srcA) + (RgbaBytes[dIdx + 1] * invA)), 0, 255);
                    RgbaBytes[dIdx + 2] = (byte)Math.Clamp(Math.Round((rgba[sIdx + 2] * srcA) + (RgbaBytes[dIdx + 2] * invA)), 0, 255);
                    RgbaBytes[dIdx + 3] = (byte)Math.Clamp(Math.Round((255.0 * srcA) + (RgbaBytes[dIdx + 3] * invA)), 0, 255);
                }
            }
        }

        public void DrawDashedVLine(int x, int y1, int y2, Rgba color)
        {
            for (int y = y1; y <= y2; y++)
            {
                if (((y - y1) % 6) < 3)
                {
                    FillRect(x, y, 1, 1, color);
                }
            }
        }

        public void FillRect(int x, int y, int w, int h, Rgba color)
        {
            x *= _scale;
            y *= _scale;
            w *= _scale;
            h *= _scale;
            int xStart = Math.Max(0, x);
            int yStart = Math.Max(0, y);
            int xEnd = Math.Min(Width, x + w);
            int yEnd = Math.Min(Height, y + h);

            for (int py = yStart; py < yEnd; py++)
            {
                for (int px = xStart; px < xEnd; px++)
                {
                    SetPixel(px, py, color);
                }
            }
        }

        public void FillRoundedRect(int x, int y, int w, int h, int radius, Rgba color)
        {
            if (w <= 0 || h <= 0)
            {
                return;
            }

            x *= _scale;
            y *= _scale;
            w *= _scale;
            h *= _scale;
            radius *= _scale;
            int r = Math.Min(radius, Math.Min(w / 2, h / 2));
            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    if (IsInsideRoundedRect(px, py, w, h, r))
                    {
                        SetPixel(x + px, y + py, color);
                    }
                }
            }
        }

        public void DrawRoundedRectBorder(int x, int y, int w, int h, int radius, Rgba color)
        {
            x *= _scale;
            y *= _scale;
            w *= _scale;
            h *= _scale;
            radius *= _scale;
            int r = Math.Min(radius, Math.Min(w / 2, h / 2));
            for (int py = 0; py < h; py++)
            {
                for (int px = 0; px < w; px++)
                {
                    if (!IsInsideRoundedRect(px, py, w, h, r))
                    {
                        continue;
                    }

                    int border = _scale;
                    bool inner = px >= border && px < w - border && py >= border && py < h - border &&
                                 IsInsideRoundedRect(px - border, py - border, w - (border * 2), h - (border * 2), Math.Max(0, r - border));
                    if (!inner)
                    {
                        SetPixel(x + px, y + py, color);
                    }
                }
            }
        }

        private static bool IsInsideRoundedRect(int px, int py, int w, int h, int r)
        {
            if (r <= 0)
            {
                return true;
            }

            int cx = px < r ? r : (px >= w - r ? w - r - 1 : px);
            int cy = py < r ? r : (py >= h - r ? h - r - 1 : py);
            int dx = px - cx;
            int dy = py - cy;
            return (dx * dx) + (dy * dy) <= r * r;
        }

        public static int MeasureText(string text, int scale)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            return ((text.Length * 6) - 1) * scale;
        }

        public void DrawText(string text, int x, int y, Rgba color, int scale = 1)
        {
            int cursorX = x;
            foreach (char rawChar in text)
            {
                char ch = char.ToUpperInvariant(rawChar);
                if (Glyphs.TryGetValue(ch, out var rows))
                {
                    for (int row = 0; row < 7; row++)
                    {
                        byte bits = rows[row];
                        for (int col = 0; col < 5; col++)
                        {
                            if ((bits & (1 << (4 - col))) != 0)
                            {
                                FillRect(cursorX + (col * scale), y + (row * scale), scale, scale, color);
                            }
                        }
                    }
                }

                cursorX += 6 * scale;
            }
        }

        private static readonly Dictionary<char, byte[]> Glyphs = new()
        {
            [' '] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
            ['0'] = [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
            ['1'] = [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
            ['2'] = [0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F],
            ['3'] = [0x0E, 0x11, 0x01, 0x06, 0x01, 0x11, 0x0E],
            ['4'] = [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
            ['5'] = [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
            ['6'] = [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
            ['7'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
            ['8'] = [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
            ['9'] = [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
            ['A'] = [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            ['B'] = [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
            ['C'] = [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
            ['D'] = [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
            ['E'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
            ['F'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
            ['G'] = [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
            ['H'] = [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
            ['I'] = [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
            ['J'] = [0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C],
            ['K'] = [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
            ['L'] = [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
            ['M'] = [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
            ['N'] = [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
            ['O'] = [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            ['P'] = [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
            ['Q'] = [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
            ['R'] = [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
            ['S'] = [0x0E, 0x11, 0x10, 0x0E, 0x01, 0x11, 0x0E],
            ['T'] = [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
            ['U'] = [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
            ['V'] = [0x11, 0x11, 0x11, 0x11, 0x0A, 0x0A, 0x04],
            ['W'] = [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
            ['X'] = [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
            ['Y'] = [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
            ['Z'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
            ['.'] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
            [','] = [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
            ['\''] = [0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00],
            [':'] = [0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00],
            ['-'] = [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
            ['/'] = [0x01, 0x01, 0x02, 0x04, 0x08, 0x10, 0x10],
            ['('] = [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
            [')'] = [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
            ['%'] = [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03],
            ['&'] = [0x0C, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0D],
            ['+'] = [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
            ['|'] = [0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
            ['_'] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F],
            ['•'] = [0x00, 0x00, 0x06, 0x06, 0x00, 0x00, 0x00],
        };
    }
}
