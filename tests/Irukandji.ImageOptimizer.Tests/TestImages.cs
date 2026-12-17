using SkiaSharp;

namespace Irukandji.ImageOptimizer.Tests;

internal static class TestImages
{
    public static readonly SKColor[] Quadrants = { SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.White };

    /// <summary>Image split into 4 solid quadrants: TL red, TR green, BL blue, BR white.</summary>
    public static SKBitmap QuadrantBitmap(int w, int h, bool transparentCorner = false)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        using var p = new SKPaint();
        p.Color = Quadrants[0]; canvas.DrawRect(0, 0, w / 2f, h / 2f, p);
        p.Color = Quadrants[1]; canvas.DrawRect(w / 2f, 0, w / 2f, h / 2f, p);
        p.Color = Quadrants[2]; canvas.DrawRect(0, h / 2f, w / 2f, h / 2f, p);
        p.Color = transparentCorner ? SKColors.Transparent : Quadrants[3];
        canvas.DrawRect(w / 2f, h / 2f, w / 2f, h / 2f, p);
        return bmp;
    }

    /// <summary>A noisy photo-like image, so encoders have something to compress.</summary>
    public static SKBitmap NoisyBitmap(int w, int h, int seed = 1)
    {
        var rnd = new Random(seed);
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte n = (byte)rnd.Next(0, 40);
                bmp.SetPixel(x, y, new SKColor((byte)((x * 255 / w + n) % 256), (byte)((y * 255 / h + n) % 256), (byte)(128 + n)));
            }
        }

        return bmp;
    }

    public static byte[] Encode(SKBitmap bmp, SKEncodedImageFormat format, int quality = 95)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>Insert a minimal EXIF APP1 segment carrying only the Orientation tag right after SOI.</summary>
    public static byte[] WithExifOrientation(byte[] jpeg, int orientation)
    {
        byte[] tiff =
        {
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // header, IFD0 at offset 8
            0x00, 0x01,                                              // 1 entry
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01,           // tag 0x0112 SHORT x1
            0x00, (byte)orientation, 0x00, 0x00,                     // value
            0x00, 0x00, 0x00, 0x00                                   // no next IFD
        };
        byte[] exifHeader = { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };
        int segLen = 2 + exifHeader.Length + tiff.Length;

        var ms = new MemoryStream();
        ms.Write(jpeg, 0, 2); // SOI
        ms.WriteByte(0xFF); ms.WriteByte(0xE1);
        ms.WriteByte((byte)(segLen >> 8)); ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(exifHeader);
        ms.Write(tiff);
        ms.Write(jpeg, 2, jpeg.Length - 2);
        return ms.ToArray();
    }

    /// <summary>Hand-built 2-frame animated GIF (2x2 pixels).</summary>
    public static byte[] AnimatedGif()
    {
        var b = new List<byte>();
        b.AddRange("GIF89a"u8.ToArray());
        b.AddRange(new byte[] { 2, 0, 2, 0, 0x80, 0, 0 });                 // 2x2, global table of 2 colours
        b.AddRange(new byte[] { 255, 0, 0, 0, 0, 255 });                     // red, blue
        b.AddRange(new byte[] { 0x21, 0xFF, 0x0B });                         // NETSCAPE loop extension
        b.AddRange("NETSCAPE2.0"u8.ToArray());
        b.AddRange(new byte[] { 3, 1, 0, 0, 0 });
        for (int frame = 0; frame < 2; frame++)
        {
            b.AddRange(new byte[] { 0x21, 0xF9, 4, 0, 10, 0, 0, 0 });       // graphic control, 100ms
            b.AddRange(new byte[] { 0x2C, 0, 0, 0, 0, 2, 0, 2, 0, 0 });     // image descriptor
            b.Add(2); // LZW minimum code size
            byte[] lzw = PackLzw(frame);
            b.Add((byte)lzw.Length);
            b.AddRange(lzw);
            b.Add(0); // block terminator
        }

        b.Add(0x3B);
        return b.ToArray();
    }

    // Emit CLEAR before every pixel so the code size stays at 3 bits: valid, if not compact, LZW.
    private static byte[] PackLzw(int colourIndex)
    {
        var codes = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            codes.Add(4);
            codes.Add(colourIndex);
        }

        codes.Add(5);
        var bytes = new List<byte>();
        int acc = 0, bits = 0;
        foreach (var c in codes)
        {
            acc |= c << bits;
            bits += 3;
            while (bits >= 8)
            {
                bytes.Add((byte)(acc & 0xFF));
                acc >>= 8;
                bits -= 8;
            }
        }

        if (bits > 0)
        {
            bytes.Add((byte)(acc & 0xFF));
        }

        return bytes.ToArray();
    }
}
