using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    private const int MaxImageBytes = 20 * 1024 * 1024;

    public TextNotePart[][] Capture()
    {
        var content = editor.Document.Blocks.OfType<Paragraph>()
            .Select(p => CaptureInlines(p.Inlines).ToArray()).ToArray();
        RefreshHint(DocumentIsEmpty());
        return content;
    }

    private static IEnumerable<TextNotePart> CaptureInlines(InlineCollection inlines)
    {
        foreach (var item in inlines)
        {
            switch (item)
            {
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

    private void RestoreContent(TextNotePart[][] content)
    {
        editor.Document.Blocks.Clear();
        foreach (var line in content)
        {
            var paragraph = new Paragraph();
            foreach (var part in line)
                paragraph.Inlines.Add(RestorePart(part));
            editor.Document.Blocks.Add(paragraph);
        }
        if (editor.Document.Blocks.Count == 0)
            editor.Document.Blocks.Add(new Paragraph());
    }

    private Inline RestorePart(TextNotePart part)
    {
        if (part.LineBreak)
            return new LineBreak();
        if (part.Image is not null)
        {
            try { return new InlineUIContainer(CreateImage(part)); }
            catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException)
            { return new Run(part.Text + "（无法显示图像）"); }
        }
        if (part.Path is not null)
            return CreateLink(part);
        return new Run(part.Text)
        {
            FontWeight = part.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = part.Italic ? FontStyles.Italic : FontStyles.Normal,
            TextDecorations = part.Underline ? TextDecorations.Underline : new TextDecorationCollection()
        };
    }

    private bool DocumentIsEmpty() => string.IsNullOrWhiteSpace(Body.Text)
        && !editor.Document.Blocks.OfType<Paragraph>().Any(p => CaptureInlines(p.Inlines)
            .Any(i => i.Image is not null));

    private static bool IsFilePath(string path) => path.Length > 0 && Path.IsPathFullyQualified(path)
        && !path.StartsWith(@"\\.\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal);

    private static string[] ClipboardPaths(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is string[] paths)
            return paths.Where(IsFilePath).ToArray();
        if (data.GetData(DataFormats.UnicodeText, true) is not string text)
            return [];
        paths = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.Trim('"')).ToArray();
        return paths.All(path => IsFilePath(path) && (File.Exists(path) || Directory.Exists(path))) ? paths : [];
    }

    private static void PreviewFileDrop(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        args.Effects = DragDropEffects.Copy;
        args.Handled = true;
    }

    private void DropFiles(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        args.Handled = true;
        if (editor.GetPositionFromPoint(args.GetPosition(editor), true) is { } position)
            editor.CaretPosition = position;
        InsertLinks(ClipboardPaths(args.Data));
        FocusEditor();
    }

    private void InsertLinks(IEnumerable<string> paths)
    {
        using var batch = editor.DeclareChangeBlock();
        bool first = true;
        foreach (var path in paths)
        {
            if (!first)
                InsertInline(new LineBreak());
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            var part = new TextNotePart(name.Length > 0 ? name : path, path);
            InsertInline(CreateLink(part));
            first = false;
        }
    }

    private void InsertInline(Inline inline)
    {
        if (!editor.Selection.IsEmpty)
            editor.Selection.Text = "";
        var point = editor.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
        // Insert outside a preceding hyperlink, so newly typed text is editable plain text.
        var marker = new Run("", point);
        var paragraph = marker.Parent as Paragraph ?? editor.CaretPosition.Paragraph;
        if (paragraph is null)
            return;
        if (marker.Parent is Paragraph)
        {
            paragraph.Inlines.InsertBefore(marker, inline);
            paragraph.Inlines.Remove(marker);
        }
        else
        {
            if (marker.Parent is Span span)
                span.Inlines.Remove(marker);
            paragraph.Inlines.Add(inline);
        }
        var after = new Run("");
        paragraph.Inlines.InsertAfter(inline, after);
        editor.CaretPosition = after.ContentStart;
    }

    private Hyperlink CreateLink(TextNotePart part)
    {
        var link = new Hyperlink(new Run(part.Text)) { Tag = part, ToolTip = part.Path, Cursor = Cursors.Hand };
        link.SetResourceReference(TextElement.ForegroundProperty, "OverdueBrush");
        link.Click += (_, _) => OpenPart(part);
        return link;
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
            if (source.Length is <= 0 or > MaxImageBytes)
            {
                ShowNotice("请选择不超过 20 MB 的图像。");
                return;
            }
            byte[] bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            var part = new TextNotePart(Path.GetFileName(chooser.FileName), Image: bytes);
            InsertInline(new InlineUIContainer(CreateImage(part)));
            FocusEditor();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            ShowNotice("无法读取图像。");
        }
    }

    private Image CreateImage(TextNotePart part)
    {
        using var stream = new MemoryStream(part.Image!, writable: false);
        var source = new BitmapImage();
        source.BeginInit();
        source.StreamSource = stream;
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.DecodePixelWidth = 480;
        source.EndInit();
        source.Freeze();
        var image = new Image
        {
            Source = source, Tag = part, MaxWidth = 220, MaxHeight = 150,
            Stretch = Stretch.Uniform, Cursor = Cursors.Hand, ToolTip = part.Text
        };
        image.AutomationName(part.Text);
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        var open = new MenuItem
        {
            Header = Ui.Text("用默认应用打开"), Style = (Style)Application.Current.FindResource("SoftMenuItem")
        };
        open.Click += (_, _) => OpenPart(part);
        menu.Items.Add(open);
        image.ContextMenu = menu;
        image.ContextMenuOpening += (_, args) =>
        {
            args.Handled = true;
            menu.PlacementTarget = image;
            menu.IsOpen = true;
        };
        return image;
    }

    private void OpenInline(object sender, MouseButtonEventArgs args)
    {
        for (var element = args.OriginalSource as DependencyObject; element is not null && element != editor;
             element = InputParent(element))
        {
            TextNotePart? selected = element switch
            {
                Image { Tag: TextNotePart image } when args.ClickCount == 2 => image,
                Hyperlink { Tag: TextNotePart file } => file,
                _ => null
            };
            if (selected is null)
                continue;
            args.Handled = true;
            OpenPart(selected);
            return;
        }
    }

    private void OpenPart(TextNotePart part)
    {
        try
        {
            var path = part.Path;
            if (part.Image is { } bytes)
            {
                var extension = Path.GetExtension(part.Text).ToLowerInvariant();
                if (extension is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico"))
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
