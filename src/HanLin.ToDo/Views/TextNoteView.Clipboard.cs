using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using static HanLin.ToDo.NoteMarkdown;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    internal static string[] ClipboardPaths(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is string[] paths)
            return paths.Where(IsFilePath).ToArray();
        if (data.GetData(DataFormats.UnicodeText, true) is not string text)
            return [];
        paths = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.Trim('"')).ToArray();
        // Absolute paths copied from an offline drive are still useful shortcuts.
        // Avoid synchronous disk and network probes in the paste handler.
        return paths.All(path => IsFilePath(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0) ? paths : [];
    }

    private static void PreviewFileDrop(object sender, DragEventArgs args)
    {
        if (!args.Data.GetDataPresent(DataFormats.FileDrop) && !args.Data.GetDataPresent(DataFormats.UnicodeText))
            return;
        args.Effects = LinkEffect(args.AllowedEffects);
        args.Handled = true;
    }

    private static DragDropEffects LinkEffect(DragDropEffects allowed) =>
        allowed.HasFlag(DragDropEffects.Link) ? DragDropEffects.Link : allowed & DragDropEffects.Copy;

    private void DropFiles(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.Effects = DragDropEffects.None;
        var effect = LinkEffect(args.AllowedEffects);
        if (effect == DragDropEffects.None || editor.IsReadOnly) return;
        try
        {
            var paths = ClipboardPaths(args.Data);
            if (paths.Length == 0) return;
            if (NoteTableCell.From(args.OriginalSource) is { } cell)
            {
                cell.CaretPosition = cell.GetPositionFromPoint(args.GetPosition(cell), true) ?? cell.CaretPosition;
                cell.InsertFiles(paths);
                args.Effects = effect;
                return;
            }
            bool below = editor.BelowDocument(args.GetPosition(editor.TextArea.TextView));
            var offset = !below &&
                editor.GetPositionFromPoint(args.GetPosition(editor)) is { } position
                ? editor.Document.GetOffset(position.Location) : editor.TextLength;
            editor.Select(offset, 0);
            InsertLinks(paths, below && editor.Document.Lines[^1].Length > 0);
            args.Effects = effect;
            FocusEditor();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowNotice("无法读取拖入的文件。");
        }
    }

    private void InsertLinks(IEnumerable<string> paths, bool newLine = false)
    {
        var links = paths.Select(NoteLink.FilePart).Select(part => editor.SourceMode
            ? NoteLink.FileMarkdown(part) : Attach(part));
        ReplaceSelection((newLine ? Environment.NewLine : "") + string.Join(Environment.NewLine, links));
    }

    private void CopySelection(bool markdown = false)
    {
        var range = editor.SelectedRange();
        if (editor.SelectionLength == 0)
        {
            var block = editor.CurrentBlock;
            range = markdown || editor.SourceMode ? new(0, editor.TextLength) : new(block.Start, block.End);
        }
        string text = editor.Document.GetText(range.Start, range.End - range.Start);
        bool addresses = !markdown && !editor.SourceMode;
        if (addresses)
        {
            var result = new StringBuilder();
            int offset = range.Start;
            foreach (var link in editor.LayoutModel.Links)
            {
                if (link.Span.Start >= range.End) break;
                if (link.Span.Start < offset || link.Span.End >= range.End || string.IsNullOrEmpty(link.Url) ||
                    editor.LayoutModel.Tables.ContainsKey(editor.Document.GetLineByOffset(link.Span.Start).LineNumber) ||
                    NoteTarget.TryParse(link.Url, out _)) continue;
                result.Append(text, offset - range.Start, link.Span.Start - offset);
                result.Append(NoteMarkdown.LocalPath(link.Url) ?? link.Url);
                offset = link.Span.End + 1;
            }
            if (offset != range.Start)
                text = result.Append(text, offset - range.Start, range.End - offset).ToString();
        }
        text = TextNoteContentCodec.ToMarkdown(range.CopyPrefix + text + range.CopySuffix, editor.Attachments, addresses);
        if (text.Length > 0) Clipboard.SetText(text);
    }

    private void PasteSelection(IDataObject data)
    {
        string text = data.GetData(DataFormats.UnicodeText, true) as string ?? "";
        var line = editor.Document.GetLineByOffset(editor.CaretOffset);
        if (editor.SourceMode || editor.LayoutModel.IsCodeLine(line.LineNumber))
        {
            if (text.Length > 0) ReplaceSelection(text);
            else if (ClipboardPaths(data) is { Length: > 0 } files) ReplaceSelection(string.Join(Environment.NewLine, files));
            return;
        }
        if (ClipboardPaths(data) is { Length: > 0 } paths)
        {
            InsertLinks(paths);
            return;
        }
        var paste = NoteMarkdown.Paste(text, data.GetData(DataFormats.Html, false) as string);
        if (paste.Length > 0) ReplaceSelection(paste);
        else if (text.Length > 0) ReplaceSelection(text);
    }

    private void SetupClipboard()
    {
        AllowDrop = true;
        PreviewDragEnter += PreviewFileDrop;
        PreviewDragOver += PreviewFileDrop;
        PreviewDrop += DropFiles;
        CommandManager.AddPreviewCanExecuteHandler(editor, (_, args) =>
        {
            if (NoteTableCell.From(args.OriginalSource) != null) return;
            if (!editor.SourceMode && args.Command == ApplicationCommands.Copy && editor.SelectionLength == 0)
            {
                args.CanExecute = args.Handled = true;
                return;
            }
            if (args.Command != ApplicationCommands.Paste || editor.IsReadOnly) return;
            try
            {
                if (Clipboard.ContainsFileDropList() || Clipboard.ContainsText(TextDataFormat.Html))
                    args.Handled = args.CanExecute = true;
            }
            catch (System.Runtime.InteropServices.ExternalException) { }
        });
        CommandManager.AddPreviewExecutedHandler(editor, (_, args) =>
        {
            if (args.Command == ApplicationCommands.Undo || args.Command == ApplicationCommands.Redo)
            {
                if (!CanReplayMove(args.Command == ApplicationCommands.Redo)) args.Handled = true;
                return;
            }
            if (NoteTableCell.From(args.OriginalSource) != null) return;
            try
            {
                if (args.Command == ApplicationCommands.Paste && !editor.IsReadOnly && Clipboard.GetDataObject() is { } data)
                {
                    args.Handled = true;
                    PasteSelection(data);
                }
                else if (args.Command == ApplicationCommands.Copy && (!editor.SourceMode || editor.SelectionLength > 0)
                    || args.Command == ApplicationCommands.Cut && editor.SelectionLength > 0)
                {
                    args.Handled = true;
                    CopySelection();
                    if (!editor.IsReadOnly && args.Command == ApplicationCommands.Cut) ReplaceSelection("");
                }
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                args.Handled = true;
                ShowNotice("剪贴板正忙");
            }
        });
    }
}
