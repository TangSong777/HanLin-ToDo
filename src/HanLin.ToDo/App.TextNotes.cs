using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using Forms = System.Windows.Forms;

namespace HanLin.ToDo;

public partial class App
{
    private const int TextNoteHotkeyId = 2;
    private const uint KeyY = 0x59;
    private const string TextNoteShortcut = "Ctrl+Alt+Y";
    private readonly Dictionary<Guid, TextNoteInfo> textNoteEntries = new();
    private List<Guid> textNoteOrder = new();
    private readonly Dictionary<Guid, TextNote> textNotes = new();
    private readonly NoteWorkspace workspace = new();
    private TextNoteStore textNoteStore = null!;
    private Forms.ToolStripMenuItem? newTextNoteMenu;

    private void NewTextNote()
    {
        ApplyRequestedVisibility();
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        var area = screen.WorkingArea;
        int offset = 26 * (textNotes.Values.Count(note => note.Visible) % 6);
        var state = new TextNoteState
        {
            Date = DateOnly.FromDateTime(DateTime.Today),
            Pinned = preferences.DefaultTextNotePinned,
            Left = area.Left + area.Width / 2 - 150 + offset,
            Top = area.Top + area.Height / 3 + offset
        };
        try
        {
            Guid id = Guid.NewGuid();
            textNoteStore.Save(id, state);
            textNoteEntries.Add(id, new(state.Title, state.Date!.Value, state.Archive));
            textNoteOrder.Insert(0, id);
            UpdateTextNoteList();
            note.RevealTextNoteEntry(id);
            TrySaveTextNoteOrder(textNoteOrder);
            GetTextNote(id, state)?.Show();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("TextNote", ex);
            ShowTrayNotice("无法新建文本便签，请检查数据目录是否可写。");
        }
    }

    private TextNote? GetTextNote(Guid id, TextNoteState? state = null)
    {
        if (!textNoteEntries.ContainsKey(id))
            return null;
        if (textNotes.TryGetValue(id, out var existing))
            return existing;
        try
        {
            state ??= textNoteStore.Read(id);
            var placement = displayLayout.Remembered(preferences.TextNoteDisplayPlacements)?.GetValueOrDefault(id) ??
                preferences.TextNotePlacements?.GetValueOrDefault(id);
            var textNote = new TextNote(textNoteStore, id, state, workspace, preferences.Theme, placement, SaveWindowPlacements, IsDisplayChangePending);
            textNote.InfoChanged += changed =>
            {
                textNoteEntries[id] = changed.Info;
                UpdateTextNoteList();
            };
            textNote.ArchiveRequested += () => ArchiveTextNote(id);
            textNote.ColorModeRequested += ChangeColorMode;
            textNote.EditorView.PreviewSpacing(preferences.Theme, settingsWindow?.PreviewSpacing);
            textNotes.Add(id, textNote);
            return textNote;
        }
        catch (Exception ex) when (IsTextNoteReadError(ex))
        {
            LogError("TextNote", ex);
            note.ShowNotice("无法打开这张文本便签，原文件已保留。");
            return null;
        }
    }

    private void OpenTextNote(Guid id) => GetTextNote(id)?.Show();

    private void RenameTextNote(Guid id) => GetTextNote(id)?.EditTitle();

    private void DeleteTextNote(Guid id, bool confirm)
    {
        if (!textNoteEntries.TryGetValue(id, out var info))
            return;
        if (confirm && !ConfirmDialog.Ask(Window.GetWindow(note), "移到回收站",
                $"将「{info.Title}」移到 Windows 回收站？", "移到回收站", topmost: true).Confirmed)
            return;
        if (textNotes.TryGetValue(id, out var textNote) && !textNote.PrepareForExit())
            return;
        if (!textNoteStore.Recycle(id))
        {
            note.ShowNotice("无法将文本便签移到回收站。");
            return;
        }

        workspace.Remove(id);
        textNoteEntries.Remove(id);
        textNoteOrder.Remove(id);
        if (textNotes.Remove(id, out var removed))
            removed.Release();
        UpdateTextNoteList();
    }

    private bool SaveWindowPlacements(IReadOnlyList<DesktopSurface.PlacementUpdate> updates)
    {
        if (IsDisplayChangePending(IntPtr.Zero))
            return false;
        var next = preferences;
        bool mainChanged = false;
        Dictionary<Guid, NotePlacement>? textPlacements = null;
        foreach (var (id, proposed) in updates)
        {
            if (id is Guid textNoteId)
            {
                if (!textNotes.ContainsKey(textNoteId))
                    return false;
                textPlacements ??= preferences.TextNotePlacements is { } stored ? new(stored) : new();
                textPlacements[textNoteId] = proposed;
            }
            else
            {
                var main = proposed.ApplyTo(preferences);
                var layouts = new Dictionary<string, NotePlacement>(preferences.Placements)
                {
                    [displayLayout.Signature] = proposed
                };
                next = main with { Placements = layouts };
                mainChanged = true;
            }
        }
        next = next with { TextNotePlacements = textPlacements ?? preferences.TextNotePlacements };
        next = StoreDisplayPositions(next, displayLayout, updates.ToDictionary(update => update.TextNoteId ?? Guid.Empty, update => update.Placement));
        try
        {
            // Write the complete group before applying any member's new preferences.
            storage.Save(next);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("WindowPlacement", ex);
            return false;
        }

        if (mainChanged)
            ApplyPreferences(next);
        else
            preferences = next;

        foreach (var (id, proposed) in updates)
            if (id is Guid textNoteId)
                textNotes[textNoteId].ApplyPlacement(proposed);
        return true;
    }

    private void ArchiveTextNote(Guid id)
    {
        if (GetTextNote(id) is not { } target)
            return;
        var categories = textNoteEntries.Values.Select(entry => entry.Archive).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
        ConfirmDialog.Archive(target.Info, categories, category =>
        {
            if (!target.ArchiveTo(category))
                return "无法保存便签，请检查数据目录。";
            if (category is null)
                note.RevealTextNoteEntry(id);
            return null;
        });
    }

    private void UpdateTextNoteList() =>
        note.SetTextNoteEntries(textNoteOrder.Select(id => (id, textNoteEntries[id])));

    private bool SaveTextNoteOrder(Guid id, int destination)
    {
        var group = textNoteOrder.Where(key => textNoteEntries[key].Archive == textNoteEntries[id].Archive).ToList();
        int original = group.IndexOf(id);
        if (original < 0 || destination < 0 || destination >= group.Count || original == destination)
            return false;

        group.RemoveAt(original);
        group.Insert(destination, id);
        int index = 0;
        var order = textNoteOrder.Select(key => textNoteEntries[key].Archive == textNoteEntries[id].Archive
            ? group[index++] : key).ToList();
        if (!TrySaveTextNoteOrder(order))
            return false;
        textNoteOrder = order;
        return true;
    }

    private bool TrySaveTextNoteOrder(IReadOnlyList<Guid> order)
    {
        try
        {
            textNoteStore.SaveOrder(order);
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("TextNoteOrder", ex);
            note.ShowNotice("无法保存便签顺序，请检查数据目录是否可写。");
            return false;
        }
    }

    private void LoadTextNotes()
    {
        note.References = workspace;
        workspace.OpenEditor = id => GetTextNote(id)?.EditorView;
        workspace.Navigate = target =>
        {
            if (target.Task) return note.EditLinkedTask(target.Document);
            return GetTextNote(target.Document)?.Navigate(target.Block) == true;
        };
        workspace.AddTask = title =>
        {
            if (AddTask(new TodoDraft(title, null, new()), out var added) != null ||
                !Guid.TryParse(added?.Details.Id, out var id)) return null;
            return workspace.Resolve(new NoteTarget(id, Task: true));
        };
        bool failed = false;
        Exception? orderError = null;
        var reopen = new List<Guid>();
        var states = new Dictionary<Guid, TextNoteState>();
        try
        {
            foreach (Guid id in textNoteStore.List(out orderError))
            {
                try
                {
                    var state = textNoteStore.Read(id);
                    workspace.Load(id, state);
                    states.Add(id, state);
                    textNoteEntries.Add(id, new(state.Title, state.Date!.Value, state.Archive));
                    textNoteOrder.Add(id);
                    if (state.Visible)
                        reopen.Add(id);
                }
                catch (Exception ex) when (IsTextNoteReadError(ex))
                {
                    LogError("TextNote", ex);
                    failed = true;
                }
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("TextNote", ex);
            failed = true;
        }
        UpdateTextNoteList();
        InitializeDisplayPositions(states);
        foreach (Guid id in reopen)
            GetTextNote(id, states[id])?.RefreshDesktop(preferences.WindowsVisible);
        try
        {
            preferences = StoreDisplayPositions(preferences, displayLayout, CaptureDisplayPositions());
            storage.Save(preferences);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("DisplayLayout", ex);
            note.ShowNotice("窗口已恢复，但显示布局暂时无法保存。");
        }
        if (orderError is not null)
            LogError("TextNoteOrder", orderError);
        if (failed)
            note.ShowNotice("部分文本便签读取失败，原文件已保留。");
        else if (orderError is not null)
            note.ShowNotice("无法读取便签顺序，已按最近修改时间显示。");
    }

    private void RestoreTextNotes()
    {
        ApplyRequestedVisibility();
        TextNote? first = null;
        foreach (Guid id in textNoteOrder)
        {
            if (textNoteEntries[id].Archive is not null || GetTextNote(id) is not { } textNote)
                continue;
            textNote.Show(focus: false);
            first ??= textNote;
        }
        first?.Show();
        if (first is null)
            ShowTrayNotice("暂无未归档便签。");
    }

    private static bool IsTextNoteReadError(Exception ex) =>
        IsExpected(ex) || ex is JsonException or ArgumentException or FormatException;

    private bool TryExit()
    {
        ApplyRequestedVisibility();
        if (textNotes.Values.Any(textNote => !textNote.PrepareForExit()))
        {
            ShowTrayNotice("部分文本便签无法保存，请检查后再退出。");
            return false;
        }
        Shutdown();
        return true;
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ApplyRequestedVisibility();
        if (textNotes.Values.Any(textNote => !textNote.PrepareForExit()))
            e.Cancel = true;
        base.OnSessionEnding(e);
    }
}
