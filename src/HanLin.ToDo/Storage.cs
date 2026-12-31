using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using HanLin.Base;

namespace HanLin.ToDo;

internal enum NoteTitleFont { YueHei, Body, YaHei, SimSun, SourceHanSans }
internal enum NoteColorMode { System, Light, Dark }

internal static class NoteFonts
{
    public const string YaHei = "Microsoft YaHei UI";
    public const string SourceHanSans = "Source Han Sans SC";
    public const string SimSun = "SimSun";
    public const string YueHei = "YueHei";

    public static string Normalize(string? value) => value switch
    {
        SourceHanSans => SourceHanSans,
        SimSun => SimSun,
        YueHei => YueHei,
        _ => YaHei
    };

    public static NoteTitleFont TitleFrom(string font) => font switch
    {
        SourceHanSans => NoteTitleFont.SourceHanSans,
        SimSun => NoteTitleFont.SimSun,
        YueHei => NoteTitleFont.YueHei,
        _ => NoteTitleFont.YaHei
    };
}

internal sealed record NoteTheme
{
    public const int DefaultWidth = Metrics.SizeNoteW;
    public const int DefaultHeight = Metrics.SizeNoteH;
    public const int DefaultTextSize = Metrics.SettingsSizeDefault;
    public const int DefaultLineGap = Metrics.SettingsLineGapDefault;
    public const int DefaultRowPadding = 6;
    public const int MinimumScale = 75;
    public const int MaximumScale = 160;
    public const int MaximumDimension = 16384;

    public const string DefaultAccent = "#E48887";

    public string Accent { get; init; } = DefaultAccent;
    public string Surface { get; init; } = "#FFFCF9";
    public NoteColorMode ColorMode { get; init; }
    public string Font { get; init; } = NoteFonts.YaHei;
    public NoteTitleFont TitleFont { get; init; } = NoteTitleFont.YueHei;
    public int Size { get; init; } = DefaultTextSize;
    public int LineGap { get; init; } = DefaultLineGap;
    public int ParagraphGap { get; init; } = Metrics.SettingsParagraphGapDefault;
    public int Radius { get; init; } = 8;
    public int Padding { get; init; } = DefaultRowPadding;
    public int Width { get; init; } = DefaultWidth;
    public int Height { get; init; } = DefaultHeight;
    public int Scale { get; init; } = 100;

    internal int MinimumWidth => (int)Math.Ceiling((Math.Max(126, 46 + 4 * (Size + 4)) * Scale / 100.0) + 2 * DesktopNoteView.ShadowMargin);
    internal int MinimumHeight => (int)Math.Ceiling(185 * Scale / 100.0);

    public NoteTheme Normalize(bool preserveSize = false)
    {
        string font = NoteFonts.Normalize(Font);
        var normalized = this with
        {
            Accent = IsColor(Accent) ? Accent : DefaultAccent,
            Surface = IsColor(Surface) ? Surface : "#FFFCF9",
            ColorMode = Enum.IsDefined(ColorMode) ? ColorMode : NoteColorMode.System,
            Font = font,
            TitleFont = TitleFont switch
            {
                NoteTitleFont.SourceHanSans => NoteTitleFont.SourceHanSans,
                NoteTitleFont.Body => NoteFonts.TitleFrom(font),
                NoteTitleFont.YaHei => NoteTitleFont.YaHei,
                NoteTitleFont.SimSun => NoteTitleFont.SimSun,
                _ => NoteTitleFont.YueHei
            },
            Size = Math.Clamp(Size, Metrics.SettingsSizeMin, Metrics.SettingsSizeMax),
            LineGap = Math.Clamp(LineGap, Metrics.SettingsLineGapMin, Metrics.SettingsLineGapMax),
            ParagraphGap = Math.Clamp(ParagraphGap, Metrics.SettingsParagraphGapMin, Metrics.SettingsParagraphGapMax),
            Radius = Math.Clamp(Radius, 0, 24),
            Padding = Math.Clamp(Padding, 2, 14),
            Scale = Math.Clamp(Scale, MinimumScale, MaximumScale)
        };
        return normalized with
        {
            Width = Math.Clamp(Width, preserveSize ? 1 : normalized.MinimumWidth, MaximumDimension),
            Height = Math.Clamp(Height, preserveSize ? 1 : normalized.MinimumHeight, MaximumDimension)
        };
    }

    public static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);
}

// Keep physical sizes alongside DIP preferences so shared edges survive fractional DPI and restarts.
internal sealed record NotePixels(int Width, int Height, int Dpi);

internal sealed record NotePlacement
{
    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; } = NoteTheme.DefaultWidth;
    public int Height { get; init; } = NoteTheme.DefaultHeight;
    public int Scale { get; init; } = 100;
    public NotePixels? Pixels { get; init; }

    public static NotePlacement From(NotePreferences preferences) => new()
    {
        Left = preferences.Left ?? 0,
        Top = preferences.Top ?? 0,
        Width = preferences.Theme.Width,
        Height = preferences.Theme.Height,
        Scale = preferences.Theme.Scale,
        Pixels = preferences.Pixels
    };

    public static NotePlacement FromBounds(Rectangle bounds, int dpi, int scale) => new()
    {
        Left = bounds.Left,
        Top = bounds.Top,
        Width = Math.Max(1, DesktopSurface.ToCardUnits(bounds.Width, dpi / 96.0)),
        Height = Math.Max(1, DesktopSurface.ToCardUnits(bounds.Height, dpi / 96.0)),
        Scale = scale,
        Pixels = new NotePixels(bounds.Width, bounds.Height, dpi)
    };

    public Rectangle BoundsAt(int dpi)
    {
        double scale = dpi / 96.0;
        bool exact = Pixels?.Dpi == dpi;
        int width = exact && DesktopSurface.ToCardUnits(Pixels!.Width, scale) == Width
            ? Pixels.Width : DesktopSurface.ToPixels(Width, scale);
        int height = exact && DesktopSurface.ToCardUnits(Pixels!.Height, scale) == Height
            ? Pixels.Height : DesktopSurface.ToPixels(Height, scale);
        return new Rectangle(Left, Top, width, height);
    }

    public NotePreferences ApplyTo(NotePreferences preferences) => preferences with
    {
        Left = Left,
        Top = Top,
        Pixels = Pixels,
        Theme = preferences.Theme with { Width = Width, Height = Height, Scale = Scale }
    };
}

internal sealed record NotePreferences
{
    public int? Left { get; init; }
    public int? Top { get; init; }
    public NotePixels? Pixels { get; init; }
    public bool Locked { get; init; }
    public bool Pinned { get; init; }
    public bool WindowsVisible { get; init; } = true;
    public bool ShowCompleted { get; init; }
    public bool AnimationsEnabled { get; init; } = true;
    // A missing flag in pre-2.2 settings means the existing startup entry is authoritative.
    public bool? StartWithWindows { get; init; }
    public bool DefaultTextNotePinned { get; init; } = true;
    public string TaskView { get; init; } = TodoViews.All;
    public TaskSort Sort { get; init; } = TaskSort.Due;
    public string? WorkingDirectory { get; init; }
    public bool LegacyTasksHandled { get; init; }
    public NoteTheme Theme { get; init; } = new();
    public Dictionary<string, NotePlacement> Placements { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, NotePlacement>? TextNotePlacements { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<Guid, NotePlacement>>? TextNoteDisplayPlacements { get; init; }

    public NotePreferences PreserveLockedGeometry(NotePreferences next)
    {
        if (!Locked || !next.Locked)
            return next;
        return next with
        {
            Left = Left,
            Top = Top,
            Pixels = Pixels,
            Theme = next.Theme with { Width = Theme.Width, Height = Theme.Height, Scale = Theme.Scale }
        };
    }
}

internal sealed class PreferencesFile(string path)
{
    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };

    public NotePreferences Read(out string? warning)
    {
        warning = null;
        if (!File.Exists(path))
            return new() { StartWithWindows = true };
        try
        {
            var preferences = JsonSerializer.Deserialize<NotePreferences>(File.ReadAllText(path)) ?? new();
            return preferences with
            {
                Theme = (preferences.Theme ?? new()).Normalize(preserveSize: preferences.Pixels is not null),
                Placements = preferences.Placements ?? new(),
                TextNotePlacements = ReadTextNotePlacements(preferences.TextNotePlacements),
                TextNoteDisplayPlacements = ReadTextNoteDisplayPlacements(preferences.TextNoteDisplayPlacements),
                TaskView = TodoViews.Normalize(preferences.TaskView),
                Sort = Enum.IsDefined(preferences.Sort) ? preferences.Sort : TaskSort.Due
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            TaskBackups.PreserveCorrupt(path);
            warning = "读取设置失败。便签以默认外观打开。";
            return new();
        }
    }

    public void Save(NotePreferences settings) =>
        AtomicFile.Write(path, JsonSerializer.Serialize(settings, SaveOptions));

    private static Dictionary<string, Dictionary<Guid, NotePlacement>>? ReadTextNoteDisplayPlacements(
        Dictionary<string, Dictionary<Guid, NotePlacement>>? stored)
    {
        if (stored is null)
            return null;
        var valid = new Dictionary<string, Dictionary<Guid, NotePlacement>>();
        foreach (var (layout, positions) in stored)
            if (ReadTextNotePlacements(positions) is { } placements)
                valid.Add(layout, placements);
        return valid.Count == 0 ? null : valid;
    }

    private static Dictionary<Guid, NotePlacement>? ReadTextNotePlacements(Dictionary<Guid, NotePlacement>? stored)
    {
        if (stored is null)
            return null;
        var valid = new Dictionary<Guid, NotePlacement>();
        foreach (var (id, placement) in stored)
            if (id != Guid.Empty && placement is { Width: > 0, Height: > 0 })
                valid.Add(id, placement);
        return valid.Count == 0 ? null : valid;
    }
}

internal sealed class TaskLocation(string profileDirectory, bool commandLineOverride)
{
    private const string FileName = "todo.md";

    public bool CanChoose { get; } = !commandLineOverride;
    public string DefaultDirectory { get; } = commandLineOverride
        ? profileDirectory : Path.Combine(AppContext.BaseDirectory, "Data");
    public string? LegacyFile { get; } = commandLineOverride ? null : Path.Combine(profileDirectory, FileName);

    public string Resolve(string? configured)
    {
        if (!CanChoose || string.IsNullOrWhiteSpace(configured))
            return DefaultDirectory;
        string path = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("请输入完整的工作目录路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // 1.0.3 及更早版本使用小写 data；Windows 文件名不区分大小写，Directory.Exists
    // 无法区分 data 与 Data，因此按目录名逐字判断，并借临时名完成大小写改名。
    public void MigrateLegacyDirectory(string directory)
    {
        if (!CanChoose || !string.Equals(directory, DefaultDirectory, StringComparison.OrdinalIgnoreCase))
            return;
        string? parent = Path.GetDirectoryName(directory);
        if (parent is null)
            return;
        try
        {
            if (!HasEntry(parent, "data") || HasEntry(parent, "Data"))
                return;
            string legacy = Path.Combine(parent, "data");
            string staging = Path.Combine(parent, ".data-migrating-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.Move(legacy, staging);
            try
            {
                Directory.Move(staging, directory);
            }
            catch
            {
                Directory.Move(staging, legacy);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录被占用或没有权限时保持原状，下次启动再试。
        }
    }

    private static bool HasEntry(string parent, string name)
    {
        foreach (string path in Directory.EnumerateDirectories(parent))
            if (string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal))
                return true;
        return false;
    }

    public static TaskFile FileIn(string directory) => new(Path.Combine(directory, FileName));

    public static TodoSnapshot Prepare(string directory, TaskFile file, string? seed)
    {
        Directory.CreateDirectory(directory);
        if (seed is not null)
            file.SeedFrom(seed);
        return file.ReadAndArchive();
    }
}

internal static class AtomicFile
{
    public static void WriteJson<T>(string path, T value) =>
        Write(path, stream => JsonSerializer.Serialize(stream, value), overwrite: true, beforeReplace: null);

    public static void Write(string path, string text, Action? beforeReplace = null) =>
        Write(path, stream => stream.Write(Encoding.UTF8.GetBytes(text)), overwrite: true,
            beforeReplace: beforeReplace is null ? null : _ => beforeReplace());

    public static void CopyIfMissing(string source, string destination, Action<string>? beforeReplace = null)
    {
        if (File.Exists(destination))
            return;
        FileStream input;
        try
        {
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        using (input)
        {
            try
            {
                Write(destination, stream => input.CopyTo(stream), overwrite: false, beforeReplace: beforeReplace);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // A task file appeared while the copy was prepared.
            }
        }
    }

    private static void Write(string path, Action<FileStream> fill, bool overwrite, Action<string>? beforeReplace)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fill(stream);
                stream.Flush(flushToDisk: true);
            }
            for (int delay = 8; ; delay *= 2)
            {
                beforeReplace?.Invoke(temp);
                try
                {
                    File.Move(temp, path, overwrite);
                    break;
                }
                catch (Exception ex) when (delay <= 32
                    && ex is IOException or UnauthorizedAccessException
                    && (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // Windows readers can briefly prevent replacing an open file.
                    // Recheck the caller's expected contents before trying again.
                    Thread.Sleep(delay);
                }
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
