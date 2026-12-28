using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    private readonly Button sourceButton = Ui.Button("显示 Markdown 源码 (Ctrl+E)", () => { }, "eye");
    private string Attach(TextNotePart part)
    {
        return editor.Attachments.Add(part);
    }

    private string LoadMarkdown(TextNotePart[][] content) => TextNoteContentCodec.Load(content, Attach);

    public TextNotePart[][] Capture()
    {
        return TextNoteContentCodec.Capture(editor.Text, editor.Attachments);
    }

    private void ReplaceSelection(string text)
    {
        var range = editor.SelectedRange();
        editor.Document.Replace(range.Start, range.End - range.Start, range.Close + text + range.Open);
        editor.Select(range.Start + range.Close.Length + text.Length, 0);
        editor.TextArea.Caret.BringCaretToView();
    }

    private void Wrap(string left, string? right = null)
    {
        right ??= left;
        if (editor.IsReadOnly) return;
        if (Keyboard.FocusedElement is NoteTableCell cell && editor.IsKeyboardFocusWithin)
        {
            cell.Format(left);
            return;
        }
        int start = editor.SelectionStart, end = start + editor.SelectionLength;
        bool backwards = editor.CaretOffset == start;
        var doc = editor.Document;
        if (start == end)
        {
            doc.Insert(start, left + right);
            editor.Select(start + left.Length, 0);
            FocusEditor();
            return;
        }

        // Work on the content of each line, leaving list indentation and block syntax intact.
        var spans = new List<(int Start, int End, bool Wrapped)>();
        for (var line = doc.GetLineByOffset(start); line != null && line.Offset < end; line = line.NextLine)
        {
            if (!editor.CanFormat(line)) continue;
            string value = doc.GetText(line);
            int prefix = Regex.Match(value, @"^\s*(?:(?:#{1,6}|>|[-+*]|\d+[.)])\s+(?:\[[ xX]\]\s+)?)?").Length;
            int a = Math.Max(start, line.Offset + prefix);
            int b = Math.Min(end, line.EndOffset);
            while (a < b && char.IsWhiteSpace(doc.GetCharAt(a))) a++;
            while (b > a && char.IsWhiteSpace(doc.GetCharAt(b - 1))) b--;
            if (a >= b) continue;
            bool At(int offset, string marker) => offset >= line.Offset && offset + marker.Length <= line.EndOffset &&
                doc.GetText(offset, marker.Length) == marker;
            bool startsInside = At(a - left.Length, left);
            bool endsInside = At(b, right);
            bool includesLeft = !startsInside && At(a, left) && !(left == "*" && At(a, "**"));
            bool includesRight = !endsInside && At(b - right.Length, right) && !(left == "*" && At(b - 2, "**"));
            if (includesLeft && (endsInside || includesRight)) a += left.Length;
            if (includesRight && (startsInside || includesLeft)) b -= right.Length;
            if (a >= b) continue;
            bool wrapped = At(a - left.Length, left) && At(b, right);
            if (left == "*" && At(a - 2, "**") && At(b, "**") && !At(a - 3, "***"))
                wrapped = false;
            spans.Add((a, b, wrapped));
        }
        if (spans.Count == 0) return;
        bool remove = spans.All(span => span.Wrapped);
        int first = spans[0].Start, last = spans[^1].End;
        using (doc.RunUpdate())
        {
            foreach (var span in spans.AsEnumerable().Reverse())
            {
                if (!remove && span.Wrapped) continue;
                int sign = remove ? -1 : 1;
                if (remove)
                {
                    doc.Remove(span.End, right.Length);
                    doc.Remove(span.Start - left.Length, left.Length);
                }
                else
                {
                    doc.Insert(span.End, right);
                    doc.Insert(span.Start, left);
                }
                if (span == spans[0]) first += sign * left.Length;
                last += sign * (left.Length + (span == spans[^1] ? 0 : right.Length));
            }
        }
        if (backwards) editor.SelectRange(last, first);
        else editor.SelectRange(first, last);
        FocusEditor();
    }

    private void ToggleSource()
    {
        editor.ExpandAll();
        editor.SourceMode = !editor.SourceMode;
        if (!editor.SourceMode) editor.RestorePreviewSelection();
        editor.TextArea.TextView.Redraw();
        SetFormat(sourceButton, editor.SourceMode);
        sourceButton.ToolTip = editor.SourceMode ? "实时预览 (Ctrl+E)" : "显示 Markdown 源码 (Ctrl+E)";
        sourceButton.AutomationName((string)sourceButton.ToolTip);
        FocusEditor();
    }

    private void SetupMarkdown()
    {
        editor.FileOpenRequested += OpenPart;
        editor.FileMenuRequested += (part, edit, args) => ShowAttachmentMenu(editor.TextArea, part, edit, args);
        var menu = SetupEditMenu(editor.TextArea);
        var copy = new MenuItem { Header = Ui.Text("复制为 Markdown"), Style = (Style)FindResource("SoftMenuItem") };
        copy.Click += (_, _) =>
        {
            try { CopySelection(markdown: true); }
            catch (System.Runtime.InteropServices.ExternalException) { ShowNotice("剪贴板正忙"); }
        };
        menu.Items.Add(copy);
        menu.Items.Add(BlockItem("插入引用", () => Choose("文档")));
        menu.Items.Add(BlockItem("块操作", () => Choose("命令")));
        AddThemeItems(menu, separate: true);
        SetupClipboard();
        editor.TextArea.TextEntering += (_, args) =>
        {
            if (editor.SourceMode || editor.IsReadOnly || editor.SelectionLength == 0 || args.Text.Length == 0) return;
            var range = editor.SelectedRange();
            if (range.Close.Length == 0 && range.Open.Length == 0 &&
                range.Start == editor.SelectionStart && range.End == editor.SelectionStart + editor.SelectionLength) return;
            ReplaceSelection(args.Text);
            args.Handled = true;
        };
        editor.PreviewKeyDown += (_, args) =>
        {
            if (composing || args.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
            if (HandleBlockKey(args) || editor.HandleCellKey(args)) return;
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (args.Key == Key.Enter && !editor.SourceMode && editor.ContinueList())
                    args.Handled = true;
                else if (args.Key == Key.Escape && editor.SourceMode)
                {
                    ToggleSource();
                    args.Handled = true;
                }
                else if (args.Key is Key.Back or Key.Delete && !editor.IsReadOnly && editor.SelectionLength > 0)
                {
                    ReplaceSelection("");
                    args.Handled = true;
                }
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            switch (args.Key)
            {
                case Key.B: Wrap("**"); break;
                case Key.I: Wrap("*"); break;
                case Key.U: Wrap("<u>", "</u>"); break;
                case Key.E: ToggleSource(); break;
                default: return;
            }
            args.Handled = true;
        };
    }
}
