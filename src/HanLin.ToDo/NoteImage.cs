using System;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace HanLin.ToDo;

internal static class NoteImage
{
    internal const int MaxBytes = 20 * 1024 * 1024;
    private const int MaxPreviewEdge = 4096;
    private const string DataPrefix = "data:image/";
    private const string Base64Marker = ";base64,";

    internal static bool Supports(string name) => Path.GetExtension(name).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico";

    internal static bool IsData(string? url) =>
        url?.StartsWith(DataPrefix, StringComparison.OrdinalIgnoreCase) == true;

    internal static TextNotePart? FromData(string? url, string label)
    {
        if (url == null || !IsData(url)) return null;
        int marker = url.IndexOf(Base64Marker, StringComparison.OrdinalIgnoreCase);
        if (marker <= DataPrefix.Length || marker > DataPrefix.Length + 6) return null;
        string extension = url[DataPrefix.Length..marker].ToLowerInvariant();
        if (extension == "x-icon") extension = "ico";
        string name = "图像." + extension;
        int start = marker + Base64Marker.Length;
        if (!Supports(name) || url.Length - start > (MaxBytes + 2) / 3 * 4) return null;
        try
        {
            var bytes = Convert.FromBase64String(url[start..]);
            if (bytes.Length is 0 or > MaxBytes) return null;
            return new TextNotePart(Supports(label) ? label : name, Image: bytes);
        }
        catch (FormatException) { return null; }
    }

    internal static BitmapImage Decode(Stream stream)
    {
        // The compressed byte limit alone cannot bound the decoded pixel buffer.
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int width = frame.PixelWidth, height = frame.PixelHeight;
        stream.Position = 0;
        var source = new BitmapImage();
        source.BeginInit();
        source.StreamSource = stream;
        source.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > MaxPreviewEdge)
        {
            if (width >= height) source.DecodePixelWidth = MaxPreviewEdge;
            else source.DecodePixelHeight = MaxPreviewEdge;
        }
        source.EndInit();
        source.Freeze();
        return source;
    }

    internal static BitmapImage? ReadFile(string path)
    {
        try
        {
            // Leave network shortcuts inert until the user opens them explicitly.
            if (!NoteMarkdown.IsFilePath(path) || path[1] != ':' || new DriveInfo(path).DriveType == DriveType.Network)
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length is > 0 and <= MaxBytes ? Decode(stream) : null;
        }
        catch (Exception error) when (LoadFailed(error)) { return null; }
    }

    internal static bool LoadFailed(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or NotSupportedException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException;

    internal static byte[]? ClipboardPng(IDataObject data)
    {
        // Prefer the original PNG, including alpha, over the converted Windows bitmap.
        foreach (string format in new[] { "PNG", "image/png" })
        {
            if (!data.GetDataPresent(format, false)) continue;
            var png = data.GetData(format, false);
            if (png is byte[] raw) return raw;
            if (png is not Stream { CanSeek: true } stream) continue;
            long length = stream.Length;
            if (length is <= 0 or > MaxBytes) throw new InvalidDataException();
            long position = stream.Position;
            try
            {
                stream.Position = 0;
                var bytes = new byte[(int)length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            finally { stream.Position = position; }
        }
        if (data.GetData(DataFormats.Bitmap, true) is not BitmapSource bitmap) return null;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }
}
