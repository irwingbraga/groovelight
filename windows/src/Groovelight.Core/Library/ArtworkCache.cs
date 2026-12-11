using System.Security.Cryptography;
using SkiaSharp;

namespace Groovelight.Core.Library;

/// <summary>Content-addressed artwork store: <c>&lt;hash&gt;.img</c> (original) plus JPEG thumbnails <c>&lt;hash&gt;_&lt;size&gt;.jpg</c>, as on the Mac.</summary>
public sealed class ArtworkCache
{
    public enum Size { Small = 256, Large = 800 }

    public string Directory { get; }

    public ArtworkCache(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    /// <summary>The original image's file name ends with it (<c>&lt;hash&gt;.img</c>).</summary>
    public const string OriginalSuffix = ".img";

    /// <summary>Makes the thumbnails missing for an original already stored (restored from a backup that keeps only originals).</summary>
    public void MakeThumbnails(string hash)
    {
        var missing = Enum.GetValues<Size>().Where(size => !File.Exists(PathFor(hash, size))).ToList();
        if (missing.Count == 0 || !File.Exists(PathFor(hash, null))) return;
        try
        {
            using var image = Decode(File.ReadAllBytes(PathFor(hash, null)));
            if (image is null) return;
            foreach (var size in missing) WriteThumbnail(image, (int)size, PathFor(hash, size));
        }
        catch (IOException) { }
    }

    public string PathFor(string hash, Size? size) =>
        System.IO.Path.Combine(Directory, size is { } value ? $"{hash}_{(int)value}.jpg" : $"{hash}.img");

    public static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16));

    /// <summary>Stores <paramref name="data"/> (any image format the decoder reads) and returns its hash, or null if it is not a valid image.</summary>
    public string? Store(byte[] data)
    {
        var hash = Hash(data);
        if (File.Exists(PathFor(hash, null))) return hash;
        return Store(data, hash) ? hash : null;
    }

    /// <summary>Stores an image under a hash given elsewhere. False when it is not a valid image.</summary>
    public bool Store(byte[] data, string hash)
    {
        var original = PathFor(hash, null);
        using var image = Decode(data);
        if (image is null) return false;
        try
        {
            WriteAtomically(original, data);
            foreach (var size in Enum.GetValues<Size>()) WriteThumbnail(image, (int)size, PathFor(hash, size));
            return true;
        }
        catch (IOException)
        {
            File.Delete(original);
            return false;
        }
    }

    public bool Has(string hash) => File.Exists(PathFor(hash, Size.Small));

    /// <summary>
    /// The image as JPEG with its longest side at most <paramref name="maxPixels"/> (0: the original size), for cover.jpg
    /// files and devices: from the original, or its stored thumbnails when the original is missing or unreadable. Always
    /// 8-bit RGB over white (CMYK, 16-bit or transparent covers do not decode on some players).
    /// </summary>
    public byte[]? Jpeg(string hash, int maxPixels)
    {
        foreach (var candidate in new[] { PathFor(hash, null), PathFor(hash, Size.Large), PathFor(hash, Size.Small) })
        {
            if (!File.Exists(candidate)) continue;
            byte[] data;
            try { data = File.ReadAllBytes(candidate); }
            catch (IOException) { continue; }
            using var image = Decode(data);
            if (image is null || image.Width <= 0 || image.Height <= 0) continue;
            var scale = maxPixels > 0 ? Math.Min(1, maxPixels / (double)Math.Max(image.Width, image.Height)) : 1;
            var width = Math.Max(1, (int)Math.Round(image.Width * scale));
            var height = Math.Max(1, (int)Math.Round(image.Height * scale));
            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
            surface.Canvas.Clear(SKColors.White);
            using var source = SKImage.FromBitmap(image);
            surface.Canvas.DrawImage(source, SKRect.Create(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
            using var snapshot = surface.Snapshot();
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, 88);
            if (encoded is not null) return encoded.ToArray();
        }
        return null;
    }

    /// <summary>Removes every image but <paramref name="hashes"/>.</summary>
    public void Prune(IReadOnlySet<string> hashes)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory))
        {
            var name = System.IO.Path.GetFileName(file);
            var end = name.IndexOfAny(['.', '_']);
            if (!hashes.Contains(end < 0 ? name : name[..end])) File.Delete(file);
        }
    }

    /// <summary>The image upright (EXIF orientation applied), or null when the data is not an image.</summary>
    private static SKBitmap? Decode(byte[] data)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec is null) return null;
        var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return null;
        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft) return bitmap;
        var upright = Orient(bitmap, codec.EncodedOrigin);
        bitmap.Dispose();
        return upright;
    }

    /// <summary>Draws the bitmap upright for its EXIF origin (x' = a x + b y + c, y' = d x + e y + f).</summary>
    private static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        float w = bitmap.Width, h = bitmap.Height;
        var swaps = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        var result = new SKBitmap(swaps ? bitmap.Height : bitmap.Width, swaps ? bitmap.Width : bitmap.Height);
        using var canvas = new SKCanvas(result);
        canvas.SetMatrix(matrix);
        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default);
        return result;
    }

    private static void WriteThumbnail(SKBitmap image, int maxSide, string path)
    {
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(image.Width, image.Height));
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        using var resized = scale < 1 ? image.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell)) : null;
        using var encoded = (resized ?? image).Encode(SKEncodedImageFormat.Jpeg, 85);
        WriteAtomically(path, encoded.ToArray());
    }

    private static void WriteAtomically(string path, byte[] data)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Saves an album's cover beside its songs as cover.jpg (or .png, .webp, after the image's format), the name
    /// <see cref="FolderImage"/> looks for first. An earlier cover.* image there goes to the Recycle Bin, so only the new one remains.
    /// </summary>
    public static string WriteFolderCover(byte[] data, string directory)
    {
        var extension = data.AsSpan().StartsWith((byte[])[0x89, 0x50, 0x4E, 0x47]) ? "png"
            : data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? "webp" : "jpg";
        var target = System.IO.Path.Combine(directory, $"cover.{extension}");
        string[] extensions = [".jpg", ".jpeg", ".png", ".webp", ".heic"];
        foreach (var old in System.IO.Directory.EnumerateFiles(directory).ToList())
        {
            if (System.IO.Path.GetFileNameWithoutExtension(old).Equals("cover", StringComparison.OrdinalIgnoreCase)
                && extensions.Contains(System.IO.Path.GetExtension(old).ToLowerInvariant())
                && !System.IO.Path.GetFileName(old).Equals(System.IO.Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
            {
                if (FileOrganizer.RecycleBin.Recycle(old) is null) TryDelete(old);
            }
        }
        // Written beside it, then moved over it: a cover is never left half written.
        var temporary = target + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, target, overwrite: true);
        return target;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Looks for a cover image next to the audio files (cover.jpg, folder.png, front.jpeg...).</summary>
    public static string? FolderImage(string directory)
    {
        string[] names = ["cover", "folder", "front", "albumart", "album", "artwork"];
        string[] extensions = [".jpg", ".jpeg", ".png", ".webp", ".heic"];
        string[] candidates;
        try
        {
            candidates = System.IO.Directory.EnumerateFiles(directory)
                .Where(file => extensions.Contains(System.IO.Path.GetExtension(file).ToLowerInvariant())).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        foreach (var name in names)
        {
            var match = candidates.FirstOrDefault(file => System.IO.Path.GetFileNameWithoutExtension(file).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return null;
    }
}
