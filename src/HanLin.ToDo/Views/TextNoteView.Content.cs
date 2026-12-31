using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static HanLin.ToDo.NoteMarkdown;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    private static IEnumerable<TextNotePart> CaptureInlines(InlineCollection inlines)
    {
        foreach (var item in inlines)
        {
            switch (item)
            {
                case Emoji.Wpf.EmojiInline emoji:
                    yield return CaptureText(emoji, emoji.Text);
                    break;
                case Run run:
                    yield return CaptureText(run, run.Text);
                    break;
                case Hyperlink link when link.Tag is TextNotePart file:
                    yield return file with { Text = new TextRange(link.ContentStart, link.ContentEnd).Text };
                    break;
                case Span span:
                    foreach (var nested in CaptureInlines(span.Inlines))
                        yield return nested;
                    break;
                case InlineUIContainer { Child: Image { Tag: TextNotePart image } }:
                    yield return image;
                    break;
                case LineBreak:
                    yield return new TextNotePart(LineBreak: true);
                    break;
            }
        }
    }

    private static TextNotePart CaptureText(Inline inline, string text)
    {
        bool underlined = false;
        for (var element = inline; element is not null; element = element.Parent as Inline)
            underlined |= element.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
        return new TextNotePart(text, Bold: inline.FontWeight >= FontWeights.Bold,
            Italic: inline.FontStyle != FontStyles.Normal, Underline: underlined);
    }

    private FrameworkElement DisplayAttachment(TextNotePart part, Action<string?> edit)
    {
        if (part.Image != null)
        {
            try
            {
                var image = CreateImage(part);
                BindAttachmentMenu(image, part, edit);
                return image;
            }
            catch (Exception ex) when (NoteImage.LoadFailed(ex))
            {
                var fallback = Ui.Text("图像无法显示", 12, "MutedBrush");
                BindAttachmentMenu(fallback, part, edit);
                return fallback;
            }
        }
        var link = editor.LinkLabel(part.Text, part.Path!, () => OpenPart(part));
        if (!editor.SourceMode && part.Path is { } path && NoteImage.Supports(path))
        {
            var host = new Border { Child = link, Cursor = Cursors.Hand };
            BindAttachmentMenu(host, part, edit);
            _ = PreviewFileImage(host, part, path);
            return host;
        }
        BindAttachmentMenu(link, part, edit);
        return link;
    }

    // AvalonEdit can recreate the same line repeatedly during a resize. Share
    // in-flight reads and keep decoded pixels only while a view uses them.
    private readonly Dictionary<string, Task<BitmapImage?>> loadingImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WeakReference<BitmapImage>> fileImages = new(StringComparer.OrdinalIgnoreCase);

    private async Task PreviewFileImage(Border host, TextNotePart part, string path)
    {
        if (fileImages.TryGetValue(path, out var weak) && weak.TryGetTarget(out var cached))
        {
            host.Child = CreateImage(part, cached);
            return;
        }
        if (!loadingImages.TryGetValue(path, out var read))
            loadingImages[path] = read = Task.Run(() => NoteImage.ReadFile(path));
        var bitmap = await read.ConfigureAwait(false);
        // The first layout can run before WPF installs its synchronization context.
        // A completed read can only replace its own placeholder, never document text.
        await Dispatcher.InvokeAsync(() =>
        {
            if (loadingImages.GetValueOrDefault(path) == read) loadingImages.Remove(path);
            if (bitmap == null || disconnected) return;
            if (fileImages.Count >= 96) fileImages.Remove(fileImages.Keys.First());
            fileImages[path] = new(bitmap);
            host.Child = CreateImage(part, bitmap);
        });
    }

    private void BindAttachmentMenu(FrameworkElement target, TextNotePart part, Action<string?> edit)
    {
        target.ContextMenuOpening += (_, args) => ShowAttachmentMenu(target, part, edit, args);
    }

    private void ShowAttachmentMenu(FrameworkElement target, TextNotePart part, Action<string?> edit, ContextMenuEventArgs args)
    {
        args.Handled = true;
        var menu = CreateAttachmentMenu(part, edit);
        menu.PlacementTarget = target;
        menu.Placement = args.CursorLeft < 0
            ? System.Windows.Controls.Primitives.PlacementMode.Bottom
            : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private ContextMenu CreateAttachmentMenu(TextNotePart part, Action<string?> edit)
    {
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        MenuItem Item(string label, Action action)
        {
            var item = new MenuItem { Header = Ui.Text(label), Style = (Style)Application.Current.FindResource("SoftMenuItem") };
            item.AutomationName(label);
            item.Click += (_, _) => action();
            return item;
        }
        menu.Items.Add(Item("用默认应用打开", () => OpenPart(part)));
        if (part.Path is { } path)
        {
            menu.Items.Add(Item("打开所在文件夹", () => OpenContainingFolder(path)));
            menu.Items.Add(Item("复制文件路径", () =>
            {
                try { Clipboard.SetText(path); }
                catch (System.Runtime.InteropServices.ExternalException) { ShowNotice("剪贴板正忙"); }
            }));
            menu.Items.Add(new Separator { Style = (Style)FindResource("SoftMenuDivider") });
        }
        if (!editor.IsReadOnly)
        {
            if (part.Image == null)
                menu.Items.Add(LinkEditItem(part.Text, edit));
            menu.Items.Add(Item(part.Image == null ? "移除快捷方式" : "移除图像", () => edit(null)));
        }
        return menu;
    }

    private static MenuItem LinkEditItem(string label, Action<string> edit)
    {
        const string title = "编辑显示文字";
        var item = new MenuItem { Header = Ui.Text(title), Style = (Style)Application.Current.FindResource("SoftMenuItem") };
        item.AutomationName(title);
        item.Click += (_, _) =>
        {
            if (ConfirmDialog.EditLinkLabel(label) is { } value) edit(value);
        };
        return item;
    }

    // The editor and each table cell reuse their menu for ordinary text too.
    internal static void AddLinkEditItem(ContextMenu menu, string label, Action<string> edit)
    {
        var item = LinkEditItem(label, edit);
        menu.Items.Insert(0, item);
        menu.Closed += Clear;
        void Clear(object sender, RoutedEventArgs args)
        {
            menu.Closed -= Clear;
            menu.Items.Remove(item);
        }
    }

    private void OpenContainingFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                return;
            }
            if (!File.Exists(path))
            {
                ShowNotice("文件或文件夹已移动或无法访问。");
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            ShowNotice("无法打开所在文件夹。");
        }
    }

    private void ChooseImage()
    {
        var chooser = new OpenFileDialog
        {
            Filter = "图像|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.ico|所有文件|*.*"
        };
        // Desktop notes hosted directly by HwndSource have no WPF Window owner.
        var owner = Window.GetWindow(this);
        if ((owner is null ? chooser.ShowDialog() : chooser.ShowDialog(owner)) != true)
            return;
        try
        {
            using var source = File.OpenRead(chooser.FileName);
            if (source.Length is <= 0 or > NoteImage.MaxBytes)
            {
                ShowNotice("请选择不超过 20 MB 的图像。");
                return;
            }
            byte[] bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            InsertImage(Path.GetFileName(chooser.FileName), bytes);
            FocusEditor();
        }
        catch (Exception ex) when (NoteImage.LoadFailed(ex))
        {
            ShowNotice("无法读取图像。");
        }
    }

    private void InsertImage(string name, byte[] bytes)
    {
        if (bytes.Length is 0 or > NoteImage.MaxBytes)
        {
            ShowNotice("请选择不超过 20 MB 的图像。");
            return;
        }
        // Validate before replacing the selection. Retain the original bytes for saving and opening.
        Bitmap(bytes);
        ReplaceSelection(Attach(new TextNotePart(name, Image: bytes)));
    }

    private readonly ConditionalWeakTable<byte[], WeakReference<BitmapImage>> bitmaps = new();

    private BitmapImage Bitmap(byte[] bytes)
    {
        if (bitmaps.TryGetValue(bytes, out var cached) && cached.TryGetTarget(out var bitmap))
            return bitmap;
        using var stream = new MemoryStream(bytes, writable: false);
        var source = NoteImage.Decode(stream);
        bitmaps.AddOrUpdate(bytes, new(source));
        return source;
    }

    private Image CreateImage(TextNotePart part, BitmapImage? preview = null)
    {
        var image = new Image
        {
            Source = preview ?? Bitmap(part.Image!), Tag = part,
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand, ToolTip = part.Path ?? part.Text
        };
        image.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2) OpenPart(part);
            args.Handled = true;
        };
        image.SetBinding(FrameworkElement.MaxWidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth))
        {
            Source = editor.TextArea.TextView
        });
        image.AutomationName(part.Text);
        return image;
    }

    private void OpenPart(TextNotePart part)
    {
        try
        {
            var path = part.Path;
            if (part.Image is { } bytes)
            {
                var extension = Path.GetExtension(part.Text).ToLowerInvariant();
                if (!NoteImage.Supports(part.Text))
                {
                    ShowNotice("这个图像格式无法交给默认应用打开。");
                    return;
                }
                var directory = Path.Combine(Path.GetTempPath(), "HanLin-ToDo-Images");
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) + extension);
                if (!File.Exists(path))
                    File.WriteAllBytes(path, bytes);
            }
            if (path is null || !IsFilePath(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                ShowNotice("文件或文件夹已移动或无法访问。");
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            ShowNotice("无法用默认应用打开。");
        }
    }
}
