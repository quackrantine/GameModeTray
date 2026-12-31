using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace GameModeTray;

/// <summary>Draws tray icons at runtime: a coloured badge with a glyph (per mode) or the blue Work briefcase.</summary>
internal static class IconFactory
{
    public sealed record PaletteEntry(string Key, string Label, Color Color);

    public static readonly IReadOnlyList<PaletteEntry> Palette = new[]
    {
        new PaletteEntry("Green", "Green", Color.FromArgb(22, 163, 74)),
        new PaletteEntry("Orange", "Orange", Color.FromArgb(234, 88, 12)),
        new PaletteEntry("Red", "Red", Color.FromArgb(220, 38, 38)),
        new PaletteEntry("Purple", "Purple", Color.FromArgb(124, 58, 237)),
        new PaletteEntry("Teal", "Teal", Color.FromArgb(13, 148, 136)),
        new PaletteEntry("Pink", "Pink", Color.FromArgb(219, 39, 119)),
        new PaletteEntry("Blue", "Blue", Color.FromArgb(37, 99, 235)),
        new PaletteEntry("Slate", "Slate", Color.FromArgb(71, 85, 105)),
    };

    /// <summary>Selectable mode glyphs (Segoe Fluent Icons / Segoe MDL2 Assets code points).</summary>
    public static readonly IReadOnlyList<(string Key, string CodePoint)> Glyphs = new[]
    {
        ("Gamepad", "\uE7FC"),
        ("People", "\uE716"),
        ("Bolt", "\uE945"),
        ("Star", "\uE734"),
        ("Gear", "\uE713"),
        ("Wrench", "\uE90F"),
        ("Play", "\uE768"),
        ("Shield", "\uEA18"),
    };

    private const string WorkGlyph = "\uE821"; // Briefcase
    private const string WorkColorKey = "Blue";

    public static Color GetColor(string? key) =>
        Palette.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Color ?? Palette[0].Color;

    public static string GetGlyphCode(string? key)
    {
        foreach (var g in Glyphs)
            if (string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase)) return g.CodePoint;
        return Glyphs[0].CodePoint;
    }

    public static Icon CreateWorkIcon() => CreateIconFromBadge(WorkGlyph, GetColor(WorkColorKey), "W");

    public static Icon CreateModeIcon(GameMode mode) => CreateIconFromBadge(GetGlyphCode(mode.Glyph), GetColor(mode.Color), Letter(mode.Glyph));

    public static Icon CreateModeIcon(string glyphKey, string colorKey, string? fallbackLetter = null) =>
        CreateIconFromBadge(GetGlyphCode(glyphKey), GetColor(colorKey), fallbackLetter ?? Letter(glyphKey));

    private static string Letter(string? glyphKey) => string.IsNullOrEmpty(glyphKey) ? "G" : glyphKey[..1].ToUpperInvariant();

    private static Icon CreateIconFromBadge(string glyph, Color color, string fallbackLetter)
    {
        using var bmp = RenderBadge(glyph, color, fallbackLetter, 32);
        IntPtr h = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(h);
        }
    }

    public static Bitmap RenderBadge(string glyph, Color color, string fallbackLetter, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        float pad = size * 0.035f;
        var rect = new RectangleF(pad, pad, size - 2 * pad, size - 2 * pad);
        using (var path = RoundedRect(rect, size * 0.23f))
        using (var brush = new SolidBrush(color))
        {
            g.FillPath(brush, path);
        }

        string? iconFont = ResolveIconFont();
        bool drawn = false;
        if (iconFont != null)
        {
            try
            {
                using var family = new FontFamily(iconFont);
                using var gp = new GraphicsPath();
                float em = size * (glyph == WorkGlyph ? 0.50f : 0.56f);
                gp.AddString(glyph, family, (int)FontStyle.Regular, em, new PointF(0, 0), StringFormat.GenericTypographic);
                var b = gp.GetBounds();
                if (b.Width > 0 && b.Height > 0)
                {
                    using var m = new Matrix();
                    float dx = (size - b.Width) / 2f - b.X;
                    float dy = (size - b.Height) / 2f - b.Y;
                    m.Translate(dx, dy);
                    gp.Transform(m);
                    using var white = new SolidBrush(Color.White);
                    g.FillPath(white, gp);
                    drawn = true;
                }
            }
            catch { drawn = false; }
        }

        if (!drawn)
        {
            using var font = new Font("Segoe UI", size * 0.44f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var white = new SolidBrush(Color.White);
            string letter = string.IsNullOrEmpty(fallbackLetter) ? "G" : fallbackLetter[..1].ToUpperInvariant();
            g.DrawString(letter, font, white, new RectangleF(0, 0, size, size), sf);
        }

        return bmp;
    }

    private static string? ResolveIconFont()
    {
        string fonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        if (File.Exists(Path.Combine(fonts, "SegoeIcons.ttf"))) return "Segoe Fluent Icons";
        if (File.Exists(Path.Combine(fonts, "segmdl2.ttf"))) return "Segoe MDL2 Assets";
        return null;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2f;
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Writes app.ico (PNG-compressed entries) for the executable's file icon.</summary>
    public static void SaveIco(string path)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        var pngs = new List<byte[]>();
        foreach (int s in sizes)
        {
            using var bmp = RenderBadge(GetGlyphCode("Gamepad"), GetColor("Green"), "G", s);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngs.Add(ms.ToArray());
        }

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write((short)0);            // reserved
        bw.Write((short)1);            // type: icon
        bw.Write((short)sizes.Length); // image count
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            bw.Write(dim);
            bw.Write(dim);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((short)1);
            bw.Write((short)32);
            bw.Write(pngs[i].Length);
            bw.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var png in pngs) bw.Write(png);
    }

    /// <summary>Development helper (CLI: icon-preview): contact sheet of every glyph, the palette and the Work icon.</summary>
    public static void SavePreview(string path)
    {
        int rows = Glyphs.Count + 2;
        using var canvas = new Bitmap(760, rows * 136 + 16, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(canvas);
        g.Clear(Color.FromArgb(32, 32, 32));
        using var labelFont = new Font("Segoe UI", 10f);
        using var labelBrush = new SolidBrush(Color.Gainsboro);

        int y = 10;
        foreach (var (key, code) in Glyphs)
        {
            using (var big = RenderBadge(code, GetColor("Green"), Letter(key), 120)) g.DrawImage(big, 14, y);
            using (var b48 = RenderBadge(code, GetColor("Orange"), Letter(key), 48)) g.DrawImage(b48, 150, y + 36);
            using (var b32 = RenderBadge(code, GetColor("Purple"), Letter(key), 32)) g.DrawImage(b32, 210, y + 44);
            using (var b16 = RenderBadge(code, GetColor("Red"), Letter(key), 16)) g.DrawImage(b16, 252, y + 52);
            g.DrawString($"{key}  U+{(int)code[0]:X4}", labelFont, labelBrush, 290, y + 46);

            // 16px enlarged 4x with nearest neighbour to judge legibility
            using var small = RenderBadge(code, GetColor("Red"), Letter(key), 16);
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(small, new Rectangle(440, y + 24, 64, 64));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            y += 130;
        }

        // Work icon: 128, 48, 32, 16 + enlarged
        using (var big = RenderBadge(WorkGlyph, GetColor(WorkColorKey), "W", 120)) g.DrawImage(big, 14, y);
        g.DrawString("Work", labelFont, labelBrush, 290, y + 46);
        using (var s16 = RenderBadge(WorkGlyph, GetColor(WorkColorKey), "W", 16))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(s16, new Rectangle(520, y + 24, 64, 64));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Default;
        }
        y += 130;

        // Palette swatches
        for (int i = 0; i < Palette.Count; i++)
        {
            using var sw = RenderBadge(GetGlyphCode("Gamepad"), Palette[i].Color, "G", 56);
            g.DrawImage(sw, 14 + i * 66, y + 8);
        }
        canvas.Save(path, ImageFormat.Png);
    }
}
