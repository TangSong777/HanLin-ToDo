using System;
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

    private void ReplaceSelection(string text) => editor.ReplaceRange(editor.SelectedRange(), text);

    private void Wrap(string left, string? right = null)
    {
        if (Keyboard.FocusedElement is NoteTableCell cell && editor.IsKeyboardFocusWithin)
        {
            if (!editor.IsReadOnly) cell.Format(left);
            return;
        }
        editor.ToggleInline(left, right ?? left);
    }

    private void ToggleSource()
    {
        editor.CloseFormula();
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
        menu.Items.Add(BlockItem("行内公式  Ctrl+M", () => editor.InsertFormula(false)));
        menu.Items.Add(BlockItem("公式块  Ctrl+Alt+M", () => editor.InsertFormula(true)));
        menu.Items.Add(BlockItem("插入链接或引用  Ctrl+K", () => Choose("文档")));
        menu.Items.Add(BlockItem("块操作", () => Choose("命令")));
        AddThemeItems(menu, separate: true);
        SetupClipboard();
        editor.TextArea.Caret.PositionChanged += (_, _) => editor.CancelTypingStyle();
        editor.PreviewMouseDown += (_, _) => editor.CancelTypingStyle();
        editor.TextArea.TextEntering += (_, args) =>
        {
            if (editor.SourceMode || editor.IsReadOnly || args.Text.Length == 0) return;
            if (editor.SelectionLength == 0)
            {
                if (editor.InsertStyledText(args.Text)) args.Handled = true;
                return;
            }
            var range = editor.SelectedRange();
            if (range.Close.Length == 0 && range.Open.Length == 0 &&
                range.Start == editor.SelectionStart && range.End == editor.SelectionStart + editor.SelectionLength) return;
            ReplaceSelection(args.Text);
            args.Handled = true;
        };
        editor.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || composing || args.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            var mods = Keyboard.Modifiers;
            if (NoteTableCell.From(args.OriginalSource) is not null)
            {
                if (mods == ModifierKeys.Control && key == Key.K)
                {
                    Choose("文档");
                    args.Handled = true;
                    return;
                }
                if (mods == ModifierKeys.Control && key == Key.M)
                {
                    editor.InsertFormula(false);
                    args.Handled = true;
                    return;
                }
                if (editor.HandleCellKey(args)) return;
            }
            if (ExecuteKey(key, mods)) args.Handled = true;
        };
    }

    private bool ExecuteKey(Key key, ModifierKeys mods)
    {
        const ModifierKeys ctrl = ModifierKeys.Control;
        const ModifierKeys shift = ctrl | ModifierKeys.Shift;
        const ModifierKeys alt = ctrl | ModifierKeys.Alt;
        if ((mods == ctrl && key == Key.E) || (mods == ModifierKeys.None && key == Key.Escape && editor.SourceMode))
        {
            editor.CancelTypingStyle();
            ToggleSource();
            return true;
        }
        if (mods == ModifierKeys.None && key == Key.Escape && editor.CancelTypingStyle()) return true;
        if (HandleBlockKey(key, mods)) return true;
        if (editor.SourceMode && key == Key.M) return false;
        if (editor.IsReadOnly) return false;
        if (mods == ModifierKeys.None)
        {
            if (key is Key.Left or Key.Right) return editor.EnterAdjacentMath(key == Key.Left);
            if (key == Key.Enter && !editor.SourceMode) return editor.EnterParagraph();
            if (key is not (Key.Back or Key.Delete)) return false;
            if (editor.SelectionLength == 0) return editor.DeleteObject(key == Key.Back);
            ReplaceSelection("");
            return true;
        }
        switch (mods, key)
        {
            case (ctrl, Key.B): Wrap("**"); break;
            case (ctrl, Key.I): Wrap("*"); break;
            case (ctrl, Key.U): Wrap("<u>", "</u>"); break;
            case (ctrl, Key.G): Wrap("`"); break;
            case (ctrl, Key.H): Wrap("^"); break;
            case (ctrl, Key.J): Wrap("~"); break;
            case (ctrl, Key.Oem5): return editor.ClearInline();
            case (ModifierKeys.Alt, Key.D): Wrap("=="); break;
            case (shift, Key.S or Key.X): Wrap("~~"); break;
            case (ctrl, Key.M): editor.InsertFormula(false); break;
            case (alt, Key.M): editor.InsertFormula(true); break;
            case (shift, Key.Z):
                if (editor.CanRedo && CanReplayMove(true)) editor.Redo();
                break;
            default: return false;
        }
        return true;
    }
}
