using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace HanLin.ToDo;

// 任务文件写盘前留一份按时间命名的副本；设置文件损坏时也留证，便于人工找回。
internal static class TaskBackups
{
    public const int Retain = 30;
    private const string FolderName = "backups";

    public static void Keep(string path)
    {
        try
        {
            var source = new FileInfo(path);
            if (!source.Exists || source.Length == 0)
                return;
            string folder = Path.Combine(Path.GetDirectoryName(path)!, FolderName);
            Directory.CreateDirectory(folder);
            string stem = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            var newest = Directory.EnumerateFiles(folder, stem + "-*" + extension)
                .Select(file => new FileInfo(file))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is not null && newest.Length == source.Length && SameContents(newest.FullName, source.FullName))
                return;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string target = Path.Combine(folder, stem + "-" + stamp + extension);
            File.Copy(source.FullName, target, overwrite: false);
            foreach (var old in Directory.EnumerateFiles(folder, stem + "-*" + extension)
                .Select(file => new FileInfo(file))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(Retain))
                old.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 备份只是保险，失败不能挡住真正的保存。
        }
    }

    public static void PreserveCorrupt(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            File.Copy(path, path + ".corrupt-" + stamp + ".json", overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 读不出设置时文件可能被占用，复制失败也不影响默认设置。
        }
    }

    private static bool SameContents(string left, string right)
    {
        try
        {
            using var a = File.OpenRead(left);
            using var b = File.OpenRead(right);
            if (a.Length != b.Length)
                return false;
            var bufferA = new byte[81920];
            var bufferB = new byte[81920];
            while (true)
            {
                int readA = a.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
                int readB = b.ReadAtLeast(bufferB, bufferB.Length, throwOnEndOfStream: false);
                if (readA != readB || !bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                    return false;
                if (readA == 0)
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
