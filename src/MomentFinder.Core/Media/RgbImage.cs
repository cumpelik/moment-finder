using System.Runtime.CompilerServices;
using ImageMagick;
using ImageMagick.Formats;

namespace MomentFinder.Media;

/// <summary>An upright 8-bit RGB image in memory (row major, 3 bytes per pixel): the input of the detectors.</summary>
public sealed class RgbImage
{
    public byte[] Data { get; }
    public int Width { get; }
    public int Height { get; }

    public RgbImage(byte[] data, int width, int height)
    {
        if (data.Length != width * height * 3) throw new ArgumentException("Size mismatch");
        Data = data;
        Width = width;
        Height = height;
    }

    /// <summary>Decoded upright, the longest side at most maxSize (faces in a group photo need the resolution).</summary>
    public static RgbImage Load(string path, int maxSize)
    {
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
        settings.SetDefines(new JpegReadDefines { Size = new MagickGeometry((uint)maxSize, (uint)maxSize) });
        using var image = new MagickImage(path, settings);
        image.AutoOrient();
        if (image.Width > maxSize || image.Height > maxSize)
            image.Resize(new MagickGeometry((uint)maxSize, (uint)maxSize));
        image.Alpha(AlphaOption.Remove);
        // A 16 bit picture (a scan saved as PNG or TIFF) would come as six bytes a pixel.
        image.Depth = 8;
        return new RgbImage(image.ToByteArray(MagickFormat.Rgb), (int)image.Width, (int)image.Height);
    }

    /// <summary>The image turned clockwise by 0, 90, 180 or 270 degrees (itself for 0).</summary>
    public RgbImage Turned(int rotation)
    {
        if (rotation is not (90 or 180 or 270)) return this;
        var (w, h) = QuarterTurn.Sideways(rotation) ? (Height, Width) : (Width, Height);
        var data = new byte[Data.Length];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var (tx, ty) = rotation switch { 90 => (Height - 1 - y, x), 180 => (Width - 1 - x, Height - 1 - y), _ => (y, Width - 1 - x) };
                Buffer.BlockCopy(Data, (y * Width + x) * 3, data, (ty * w + tx) * 3, 3);
            }
        return new RgbImage(data, w, h);
    }

    /// <summary>Bilinear sample of the three channels at (x, y), the neighbours looked up once; outside the image the border pixel.</summary>
    public (float R, float G, float B) SampleRgb(float x, float y)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        var x0 = (int)x;
        var y0 = (int)y;
        var x1 = Math.Min(x0 + 1, Width - 1);
        var y1 = Math.Min(y0 + 1, Height - 1);
        var fx = x - x0;
        var fy = y - y0;
        var p00 = (y0 * Width + x0) * 3;
        var p01 = (y0 * Width + x1) * 3;
        var p10 = (y1 * Width + x0) * 3;
        var p11 = (y1 * Width + x1) * 3;
        var data = Data;
        return (Mix(data[p00], data[p01], data[p10], data[p11], fx, fy),
            Mix(data[p00 + 1], data[p01 + 1], data[p10 + 1], data[p11 + 1], fx, fy),
            Mix(data[p00 + 2], data[p01 + 2], data[p10 + 2], data[p11 + 2], fx, fy));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Mix(byte a, byte b, byte d, byte e, float fx, float fy) =>
        (a * (1 - fx) + b * fx) * (1 - fy) + (d * (1 - fx) + e * fx) * fy;

    /// <summary>The pixel at o of data: the bilinear sample at (x, y), rounded.</summary>
    private void Put(byte[] data, int o, float x, float y)
    {
        var (r, g, b) = SampleRgb(x, y);
        data[o] = (byte)Math.Clamp(r + 0.5f, 0, 255);
        data[o + 1] = (byte)Math.Clamp(g + 0.5f, 0, 255);
        data[o + 2] = (byte)Math.Clamp(b + 0.5f, 0, 255);
    }

    /// <summary>
    /// The rows of a large picture (the 640 square of a detector) on all cores at once, a small one (a face) here.
    /// One pixel after another on one core, the detectors' squares were a good part of the time the graphics card waited.
    /// </summary>
    private static void ForRows(int width, int height, Action<int> row)
    {
        if (width * height >= 1 << 16) Parallel.For(0, height, row);
        else
            for (var j = 0; j < height; j++)
                row(j);
    }

    /// <summary>The region (pixels, may reach outside) resized to width x height, bilinear.</summary>
    public RgbImage Crop(float x, float y, float w, float h, int width, int height)
    {
        var data = new byte[width * height * 3];
        var sx = w / width;
        var sy = h / height;
        ForRows(width, height, j =>
        {
            for (var i = 0; i < width; i++)
                Put(data, (j * width + i) * 3, x + (i + 0.5f) * sx - 0.5f, y + (j + 0.5f) * sy - 0.5f);
        });
        return new RgbImage(data, width, height);
    }

    /// <summary>
    /// Output pixel (u, v) takes the source at (a*u + b*v + tx, c*u + d*v + ty): the inverse of an alignment
    /// transform, used to cut out a face upright and at the template scale.
    /// </summary>
    public RgbImage Warp(int width, int height, float a, float b, float tx, float c, float d, float ty)
    {
        var data = new byte[width * height * 3];
        ForRows(width, height, v =>
        {
            for (var u = 0; u < width; u++)
                Put(data, (v * width + u) * 3, a * u + b * v + tx, c * u + d * v + ty);
        });
        return new RgbImage(data, width, height);
    }

    /// <summary>
    /// Scaled to fit size x size, placed top-left on a square of the fill value (letterbox); returns the scale.
    /// </summary>
    public (RgbImage Image, float Scale) Letterbox(int size, byte fill)
    {
        var scale = Math.Min((float)size / Width, (float)size / Height);
        var w = Math.Max(1, (int)Math.Round(Width * scale));
        var h = Math.Max(1, (int)Math.Round(Height * scale));
        var resized = Crop(0, 0, Width, Height, w, h);
        var data = new byte[size * size * 3];
        Array.Fill(data, fill);
        for (var y = 0; y < h; y++)
            Buffer.BlockCopy(resized.Data, y * w * 3, data, y * size * 3, w * 3);
        return (new RgbImage(data, size, size), scale);
    }

    public void SaveJpeg(string path, int quality = 80)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var settings = new PixelReadSettings((uint)Width, (uint)Height, StorageType.Char, PixelMapping.RGB);
        using var image = new MagickImage();
        image.ReadPixels(Data, settings);
        image.Quality = (uint)quality;
        var tmp = Path.ChangeExtension(path, Guid.NewGuid().ToString("N") + ".jpg");
        image.Write(tmp, MagickFormat.Jpeg);
        File.Move(tmp, path, true);
    }
}
