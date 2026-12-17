<#
.SYNOPSIS
  Generates the Windows icons from Resources\AppIcon.icns (drawn on macOS by Scripts/make-icon.swift).

.DESCRIPTION
  windows\src\Vault.App\Assets\Vault.ico
      The app icon: 16, 20, 24, 32, 40, 48, 64, 128 and 256 pixels, each resampled with GDI+
      high-quality bicubic filtering (with prefiltering for shrinking, on premultiplied alpha)
      from the largest image in the icns (1024 x 1024). 256 is stored as PNG, the rest as 32-bit
      BMP with an AND mask, for every consumer of .ico files.

  windows\src\Vault.App\Assets\Tray.ico, TrayLight.ico, TrayDark.ico
      The tray icon, 16, 20, 24 and 32 pixels. On macOS the menu bar extra is
      `MenuBarExtra("Vault", systemImage: "lock.shield")`: the SF Symbol lock.shield drawn as a
      template image, black on a light menu bar and white on a dark one. SF Symbols do not exist on
      Windows, so the glyph is recovered from the app icon itself, which make-icon.swift draws with
      the white lock.shield.fill symbol: the white coverage over the known gradient gives the
      symbol's exact silhouette; the shield's outer edge becomes an outline and the padlock that the
      filled symbol cuts out becomes a solid padlock, which is how lock.shield (the outline variant)
      is drawn. Each size is area-sampled from that 1024-pixel mask.
        TrayLight.ico  dark glyph, for the light taskbar (SystemUsesLightTheme = 1)
        TrayDark.ico   white glyph, for the dark taskbar (SystemUsesLightTheme = 0, Windows' default)
        Tray.ico       same as TrayDark.ico: the default when the theme cannot be read.

  The output is deterministic: running the script twice gives the same bytes.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\make-icon.ps1
#>
param(
    # Also write the 1024-pixel tray mask and every rendered size as PNG files into this folder, for review.
    [string]$PreviewFolder = ''
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$icns = Join-Path $repo 'Resources\AppIcon.icns'
$assets = Join-Path $repo 'windows\src\Vault.App\Assets'

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

public static class VaultIconMaker
{
    // ---- icns -------------------------------------------------------------------------------

    static uint ReadUInt32BE(byte[] b, int i) { return (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]); }

    /// The largest PNG image stored in an .icns file.
    public static Bitmap LargestIcnsImage(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 8 || data[0] != 'i' || data[1] != 'c' || data[2] != 'n' || data[3] != 's') throw new InvalidDataException("Not an icns file: " + path);
        if (ReadUInt32BE(data, 4) != data.Length) throw new InvalidDataException("Truncated icns file: " + path);
        byte[] best = null; uint bestWidth = 0;
        int offset = 8;
        while (offset + 8 <= data.Length)
        {
            int length = (int)ReadUInt32BE(data, offset + 4);
            if (length < 8 || offset + length > data.Length) throw new InvalidDataException("Corrupt icns entry at " + offset);
            int body = offset + 8;
            bool png = length >= 8 + 24 && data[body] == 0x89 && data[body + 1] == 'P' && data[body + 2] == 'N' && data[body + 3] == 'G';
            if (png)
            {
                uint width = ReadUInt32BE(data, body + 16);
                if (width > bestWidth) { bestWidth = width; best = new byte[length - 8]; Buffer.BlockCopy(data, body, best, 0, length - 8); }
            }
            offset += length;
        }
        if (best == null) throw new InvalidDataException("No PNG image in " + path);
        using (var stream = new MemoryStream(best))
        using (var decoded = new Bitmap(stream))
        {
            // Detach from the stream, in premultiplied form for alpha-correct filtering.
            var copy = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(copy)) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(decoded, 0, 0); }
            return copy;
        }
    }

    // ---- pixels -----------------------------------------------------------------------------

    /// Straight-alpha BGRA bytes, top row first.
    public static byte[] Bgra(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var locked = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[bitmap.Width * bitmap.Height * 4];
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), bytes, y * bitmap.Width * 4, bitmap.Width * 4);
            return bytes;
        }
        finally { bitmap.UnlockBits(locked); }
    }

    public static Bitmap FromBgra(byte[] bgra, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var locked = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < height; y++) Marshal.Copy(bgra, y * width * 4, IntPtr.Add(locked.Scan0, y * locked.Stride), width * 4); }
        finally { bitmap.UnlockBits(locked); }
        return bitmap;
    }

    /// High-quality bicubic resample (GDI+ prefilters when shrinking) of a premultiplied image.
    public static byte[] Resample(Bitmap source, int size)
    {
        using (var target = new Bitmap(size, size, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(target))
            using (var attributes = new ImageAttributes())
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                // Mirror at the edges so the filter does not pull in transparent black.
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(source, new Rectangle(0, 0, size, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
            }
            return Bgra(target);
        }
    }

    public static byte[] Png(byte[] bgra, int size)
    {
        using (var bitmap = FromBgra(bgra, size, size))
        using (var stream = new MemoryStream())
        {
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
    }

    // ---- ico --------------------------------------------------------------------------------

    /// A 32-bit DIB icon image: BITMAPINFOHEADER, bottom-up BGRA, then the 1-bit AND mask.
    static byte[] Dib(byte[] bgra, int size)
    {
        int maskStride = ((size + 31) / 32) * 4;
        using (var stream = new MemoryStream())
        using (var w = new BinaryWriter(stream))
        {
            w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(size * size * 4 + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = size - 1; y >= 0; y--) w.Write(bgra, y * size * 4, size * 4);
            for (int y = size - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (int x = 0; x < size; x++)
                    if (bgra[(y * size + x) * 4 + 3] == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                w.Write(row);
            }
            w.Flush();
            return stream.ToArray();
        }
    }

    /// Writes an .ico with one image per size; 256 (and larger) as PNG, smaller as DIB.
    public static void WriteIco(string path, int[] sizes, byte[][] images)
    {
        var bodies = new List<byte[]>();
        for (int i = 0; i < sizes.Length; i++) bodies.Add(sizes[i] >= 256 ? Png(images[i], sizes[i]) : Dib(images[i], sizes[i]));
        using (var stream = new MemoryStream())
        using (var w = new BinaryWriter(stream))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(bodies[i].Length); w.Write(offset);
                offset += bodies[i].Length;
            }
            foreach (var body in bodies) w.Write(body);
            w.Flush();
            WriteAtomically(path, stream.ToArray());
        }
    }

    public static void WriteAtomically(string path, byte[] bytes)
    {
        string partial = path + ".partial";
        try
        {
            File.WriteAllBytes(partial, bytes);
            if (File.Exists(path)) File.Delete(path);
            File.Move(partial, path);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    // ---- tray glyph -------------------------------------------------------------------------

    /// The lock.shield outline glyph as a coverage mask (0..1) the size of the source image.
    /// make-icon.swift fills a rounded square with a vertical gradient and paints the white
    /// lock.shield.fill symbol over it, so coverage = (pixel - background) / (white - background).
    public static float[] TrayMask(Bitmap icon, out int width, out int height, out string report)
    {
        width = icon.Width; height = icon.Height;
        int n = width;
        byte[] px = Bgra(icon);
        double inset = n * 0.05, side = n - 2 * inset, radius = side * 0.225;
        // The background of each row, read left of the glyph and inside the rounded square.
        int probe = (int)Math.Round(inset + radius * 0.75);
        var fill = new float[n * n];
        var cover = new bool[n * n];
        for (int y = 0; y < n; y++)
        {
            int b = (y * n + probe) * 4;
            if (px[b + 3] < 255) continue;
            double bgR = px[b + 2], bgG = px[b + 1];
            for (int x = probe; x < n - probe; x++)
            {
                int i = (y * n + x) * 4;
                if (px[i + 3] < 255) continue;
                double a = ((px[i + 2] - bgR) + (px[i + 1] - bgG)) / ((255 - bgR) + (255 - bgG));
                a = Math.Max(0, Math.Min(1, a));
                fill[y * n + x] = (float)a;
                cover[y * n + x] = a >= 0.5;
            }
        }
        // Outside = not glyph, reachable from the probe column. Inside holes = the padlock.
        var outside = new bool[n * n];
        var stack = new Stack<int>();
        for (int y = 0; y < n; y++) if (!cover[y * n + probe]) { outside[y * n + probe] = true; stack.Push(y * n + probe); }
        for (int x = 0; x < n; x++) { if (!cover[x]) { outside[x] = true; stack.Push(x); } }
        while (stack.Count > 0)
        {
            int p = stack.Pop(), x = p % n, y = p / n;
            int[] next = { x > 0 ? p - 1 : -1, x < n - 1 ? p + 1 : -1, y > 0 ? p - n : -1, y < n - 1 ? p + n : -1 };
            foreach (int q in next) if (q >= 0 && !outside[q] && !cover[q]) { outside[q] = true; stack.Push(q); }
        }
        // Distance (pixels) from each inside pixel to the outside, and from each pixel to the padlock.
        var toOutside = DistanceTo(outside, n, n);
        var padlock = new bool[n * n];
        int top = n, bottom = -1, padTop = n, padBottom = -1;
        for (int p = 0; p < n * n; p++)
        {
            if (!outside[p]) { top = Math.Min(top, p / n); bottom = Math.Max(bottom, p / n); }
            if (!outside[p] && !cover[p]) { padlock[p] = true; padTop = Math.Min(padTop, p / n); padBottom = Math.Max(padBottom, p / n); }
        }
        if (bottom < 0 || padBottom < 0) throw new InvalidDataException("The icon has no lock.shield glyph where make-icon.swift draws it.");
        var toPadlock = DistanceTo(padlock, n, n);
        var inside = new bool[n * n];
        for (int p = 0; p < n * n; p++) inside[p] = !outside[p];
        var toInside = DistanceTo(inside, n, n);
        // The filled symbol's material between the shield edge and the padlock is split evenly
        // into the outline stroke and the clear gap around the padlock.
        double margin = double.MaxValue;
        for (int p = 0; p < n * n; p++) if (padlock[p]) margin = Math.Min(margin, toOutside[p]);
        double stroke = margin / 2;
        var mask = new float[n * n];
        for (int p = 0; p < n * n; p++)
        {
            // Anti-aliased: the symbol's own soft edge outside the shield and around the padlock,
            // a one-pixel ramp on the stroke's inner edge.
            if (outside[p]) { if (toInside[p] <= 2) mask[p] = fill[p]; continue; }
            double ring = Math.Max(0, Math.Min(1, stroke + 0.5 - toOutside[p]));
            if (toOutside[p] <= 1.5) ring = Math.Max(ring, fill[p]);
            double lockCoverage = padlock[p] || toPadlock[p] <= 1.5 ? 1 - fill[p] : 0;
            mask[p] = (float)Math.Max(ring, lockCoverage);
        }
        report = string.Format("glyph rows {0}-{1}, padlock rows {2}-{3}, edge-to-padlock {4:0.0}px, stroke {5:0.0}px", top, bottom, padTop, padBottom, margin, stroke);
        return mask;
    }

    /// Euclidean distance to the nearest `target` pixel (Felzenszwalb-Huttenlocher).
    static double[] DistanceTo(bool[] target, int width, int height)
    {
        const double Infinity = 1e20;
        var f = new double[width * height];
        for (int p = 0; p < f.Length; p++) f[p] = target[p] ? 0 : Infinity;
        int max = Math.Max(width, height);
        var line = new double[max]; var result = new double[max]; var v = new int[max]; var z = new double[max + 1];
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++) line[y] = f[y * width + x];
            Transform(line, height, result, v, z);
            for (int y = 0; y < height; y++) f[y * width + x] = result[y];
        }
        for (int y = 0; y < height; y++)
        {
            Array.Copy(f, y * width, line, 0, width);
            Transform(line, width, result, v, z);
            for (int x = 0; x < width; x++) f[y * width + x] = Math.Sqrt(result[x]);
        }
        return f;
    }

    static void Transform(double[] f, int n, double[] d, int[] v, double[] z)
    {
        int k = 0; v[0] = 0; z[0] = double.NegativeInfinity; z[1] = double.PositiveInfinity;
        for (int q = 1; q < n; q++)
        {
            double s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
            while (s <= z[k]) { k--; s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]); }
            k++; v[k] = q; z[k] = s; z[k + 1] = double.PositiveInfinity;
        }
        k = 0;
        for (int q = 0; q < n; q++) { while (z[k + 1] < q) k++; d[q] = (q - v[k]) * (double)(q - v[k]) + f[v[k]]; }
    }

    /// Renders the mask into a size x size icon: the glyph's height fills the icon less a margin of
    /// size/16 at top and bottom, centred, horizontal position snapped to whole pixels, exact area sampling.
    public static byte[] RenderTray(float[] mask, int width, int height, int size, byte red, byte green, byte blue)
    {
        int left = width, right = -1, top = height, bottom = -1;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                if (mask[y * width + x] > 0) { left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y); }
        double glyphW = right + 1 - left, glyphH = bottom + 1 - top;
        int pad = size / 16;
        double scale = (size - 2 * pad) / glyphH;
        double offsetX = Math.Round((size - glyphW * scale) / 2), offsetY = pad;
        // Prefix sums for exact box sampling.
        var sum = new double[(width + 1) * (height + 1)];
        for (int y = 0; y < height; y++)
        {
            double row = 0;
            for (int x = 0; x < width; x++) { row += mask[y * width + x]; sum[(y + 1) * (width + 1) + x + 1] = sum[y * (width + 1) + x + 1] + row; }
        }
        var bgra = new byte[size * size * 4];
        for (int ty = 0; ty < size; ty++)
            for (int tx = 0; tx < size; tx++)
            {
                double x0 = left + (tx - offsetX) / scale, x1 = left + (tx + 1 - offsetX) / scale;
                double y0 = top + (ty - offsetY) / scale, y1 = top + (ty + 1 - offsetY) / scale;
                double area = Area(sum, width, height, x0, y0, x1, y1) / ((x1 - x0) * (y1 - y0));
                int alpha = (int)Math.Round(Math.Max(0, Math.Min(1, area)) * 255);
                int i = (ty * size + tx) * 4;
                bgra[i] = blue; bgra[i + 1] = green; bgra[i + 2] = red; bgra[i + 3] = (byte)alpha;
                if (alpha == 0) { bgra[i] = 0; bgra[i + 1] = 0; bgra[i + 2] = 0; }
            }
        return bgra;
    }

    // Integral of the mask over a real-valued rectangle (bilinear in the prefix sums).
    static double Area(double[] sum, int width, int height, double x0, double y0, double x1, double y1)
    {
        return S(sum, width, height, x1, y1) - S(sum, width, height, x0, y1) - S(sum, width, height, x1, y0) + S(sum, width, height, x0, y0);
    }

    static double S(double[] sum, int width, int height, double x, double y)
    {
        x = Math.Max(0, Math.Min(width, x)); y = Math.Max(0, Math.Min(height, y));
        int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y);
        double fx = x - xi, fy = y - yi;
        int xj = Math.Min(xi + 1, width), yj = Math.Min(yi + 1, height);
        double a = sum[yi * (width + 1) + xi], b = sum[yi * (width + 1) + xj], c = sum[yj * (width + 1) + xi], d = sum[yj * (width + 1) + xj];
        return a * (1 - fx) * (1 - fy) + b * fx * (1 - fy) + c * (1 - fx) * fy + d * fx * fy;
    }

    public static byte[] MaskPreview(float[] mask, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (int p = 0; p < mask.Length; p++) { byte v = (byte)Math.Round((1 - mask[p]) * 255); bgra[p * 4] = v; bgra[p * 4 + 1] = v; bgra[p * 4 + 2] = v; bgra[p * 4 + 3] = 255; }
        return bgra;
    }
}
'@

New-Item -ItemType Directory -Force $assets | Out-Null
$icon = [VaultIconMaker]::LargestIcnsImage($icns)
try {
    Write-Host "Source: $icns, largest image $($icon.Width) x $($icon.Height)"
    $appSizes = [int[]](16, 20, 24, 32, 40, 48, 64, 128, 256)
    $appImages = [byte[][]]@($appSizes | ForEach-Object { , [VaultIconMaker]::Resample($icon, $_) })
    [VaultIconMaker]::WriteIco((Join-Path $assets 'Vault.ico'), $appSizes, $appImages)

    $w = 0; $h = 0; $report = ''
    $mask = [VaultIconMaker]::TrayMask($icon, [ref]$w, [ref]$h, [ref]$report)
    Write-Host "Tray glyph: $report"
    $traySizes = [int[]](16, 20, 24, 32)
    $variants = @(
        @{ Name = 'TrayLight.ico'; R = 0; G = 0; B = 0 },
        @{ Name = 'TrayDark.ico'; R = 255; G = 255; B = 255 },
        @{ Name = 'Tray.ico'; R = 255; G = 255; B = 255 }
    )
    foreach ($variant in $variants) {
        $images = [byte[][]]@($traySizes | ForEach-Object { , [VaultIconMaker]::RenderTray($mask, $w, $h, $_, [byte]$variant.R, [byte]$variant.G, [byte]$variant.B) })
        [VaultIconMaker]::WriteIco((Join-Path $assets $variant.Name), $traySizes, $images)
        if ($PreviewFolder) {
            New-Item -ItemType Directory -Force $PreviewFolder | Out-Null
            for ($i = 0; $i -lt $traySizes.Length; $i++) {
                [System.IO.File]::WriteAllBytes((Join-Path $PreviewFolder ("{0}-{1}.png" -f [IO.Path]::GetFileNameWithoutExtension($variant.Name), $traySizes[$i])), [VaultIconMaker]::Png($images[$i], $traySizes[$i]))
            }
        }
    }
    if ($PreviewFolder) {
        [System.IO.File]::WriteAllBytes((Join-Path $PreviewFolder 'tray-mask.png'), [VaultIconMaker]::Png([VaultIconMaker]::MaskPreview($mask, $w, $h), $w))
        for ($i = 0; $i -lt $appSizes.Length; $i++) {
            [System.IO.File]::WriteAllBytes((Join-Path $PreviewFolder ("Vault-{0}.png" -f $appSizes[$i])), [VaultIconMaker]::Png($appImages[$i], $appSizes[$i]))
        }
    }
} finally { $icon.Dispose() }
foreach ($name in @('Vault.ico', 'Tray.ico', 'TrayLight.ico', 'TrayDark.ico')) {
    $file = Get-Item -LiteralPath (Join-Path $assets $name)
    Write-Host ("Wrote {0} ({1} bytes)" -f $file.FullName, $file.Length)
}
