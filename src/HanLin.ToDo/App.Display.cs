using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HanLin.ToDo;

public partial class App
{
    private bool IsDisplayChangePending(IntPtr window)
    {
        if (restoringDisplayLayout || displayChangePending)
            return true;
        if (displayLayout.MatchesCurrent(window))
            return false;
        OnDisplaySettingsChanged(null, EventArgs.Empty);
        return true;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color
            or UserPreferenceCategory.Accessibility)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Ui.SetTheme(preferences.Theme);
                note.Apply(preferences);
                foreach (var textNote in textNotes.Values)
                    textNote.UpdateTheme(preferences.Theme);
            }));
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Window or UserPreferenceCategory.General)
            OnDisplaySettingsChanged(sender, e);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        displayChangePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            DesktopSurface.ResetDisplayGestures();
            displayTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background,
                ApplyDisplayLayout, Dispatcher);
            displayTimer.Stop();
            displayTimer.Start();
        }));
    }

    private Dictionary<Guid, NotePlacement> CaptureDisplayPositions()
    {
        var positions = preferences.TextNotePlacements?
            .Where(entry => textNoteEntries.ContainsKey(entry.Key)).ToDictionary() ?? new();
        var main = desktop?.DisplayPlacement;
        if (main is not null)
            positions[Guid.Empty] = main;
        else if (preferences.Left is not null && preferences.Top is not null)
            positions[Guid.Empty] = NotePlacement.From(preferences);
        foreach (var (id, textNote) in textNotes)
            if (textNote.DisplayPlacement is { } placement)
                positions[id] = placement;
        return positions;
    }

    private Dictionary<Guid, NotePlacement> RestoreDisplayPositions(DisplayLayout next,
        Dictionary<Guid, NotePlacement> previous, IReadOnlySet<Guid> visible, DisplayLayout? oldLayout)
    {
        var remembered = next.Remembered(preferences.TextNoteDisplayPlacements) is { } saved ? new(saved) :
            new Dictionary<Guid, NotePlacement>();
        if (next.Remembered(preferences.Placements) is { } main)
            remembered[Guid.Empty] = main;
        var positions = next.RestoreDocked(previous.Where(entry => visible.Contains(entry.Key)).ToDictionary(), remembered, oldLayout);
        foreach (var (id, placement) in previous.Where(entry => !visible.Contains(entry.Key)))
            foreach (var restored in next.RestoreDocked(new Dictionary<Guid, NotePlacement> { [id] = placement }, remembered, oldLayout))
                positions[restored.Key] = restored.Value;
        return positions;
    }

    private NotePreferences StoreDisplayPositions(NotePreferences next, DisplayLayout layout,
        IReadOnlyDictionary<Guid, NotePlacement> positions)
    {
        var mainLayouts = new Dictionary<string, NotePlacement>(next.Placements);
        if (positions.TryGetValue(Guid.Empty, out var main))
        {
            next = main.ApplyTo(next);
            mainLayouts[layout.Signature] = main;
        }
        var textPositions = next.TextNotePlacements?
            .Where(entry => textNoteEntries.ContainsKey(entry.Key)).ToDictionary() ?? new();
        var textLayouts = next.TextNoteDisplayPlacements?
            .ToDictionary(entry => entry.Key, entry => entry.Value.Where(item => textNoteEntries.ContainsKey(item.Key)).ToDictionary()) ?? new();
        var currentLayout = layout.Remembered(textLayouts) is { } stored ? new(stored) : new Dictionary<Guid, NotePlacement>();
        foreach (var (id, placement) in positions)
        {
            if (id == Guid.Empty)
                continue;
            currentLayout[id] = placement;
            textPositions[id] = placement;
        }
        textLayouts[layout.Signature] = currentLayout;
        return next with
        {
            Placements = mainLayouts, TextNotePlacements = textPositions, TextNoteDisplayPlacements = textLayouts
        };
    }

    private void InitializeDisplayPositions(IReadOnlyDictionary<Guid, TextNoteState> states)
    {
        var previous = CaptureDisplayPositions();
        foreach (var (id, state) in states)
        {
            if (previous.ContainsKey(id) || state.Left is not int left || state.Top is not int top)
                continue;
            previous[id] = new NotePlacement
            {
                Left = left, Top = top, Width = state.Width, Height = state.Height,
                Pixels = state.Pixels, Scale = state.Scale ?? preferences.Theme.Scale
            };
        }
        var visible = states.Where(entry => entry.Value.Visible).Select(entry => entry.Key).Append(Guid.Empty).ToHashSet();
        var positions = RestoreDisplayPositions(displayLayout, previous, visible, null);
        preferences = StoreDisplayPositions(preferences, displayLayout, positions);
        ApplyPreferences(preferences);
        RefreshDesktop();
    }

    private bool ApplyDisplayPositions()
    {
        var placements = new List<(DesktopSurface Surface, NotePlacement Placement)>();
        if (desktop is not null && preferences.Left is not null && preferences.Top is not null)
            placements.Add((desktop, NotePlacement.From(preferences)));
        foreach (var (id, textNote) in textNotes)
            if (preferences.TextNotePlacements?.GetValueOrDefault(id) is { } placement)
                placements.Add((textNote.Surface, placement));
        return DesktopSurface.ApplyDisplayPlacements(() =>
        {
            ApplyPreferences(preferences);
            foreach (var (id, textNote) in textNotes)
                if (preferences.TextNotePlacements?.GetValueOrDefault(id) is { } placement)
                    textNote.ApplyPlacement(placement);
        }, placements);
    }

    private void ApplyDisplayLayout(object? sender, EventArgs e)
    {
        displayTimer?.Stop();
        var next = DisplayLayout.Capture();
        restoringDisplayLayout = true;
        try
        {
            DesktopSurface.ResetDisplayGestures();
            if (next.Signature != displayLayout.Signature)
            {
                var previous = CaptureDisplayPositions();
                var visible = textNotes.Where(entry => entry.Value.Surface.VisibilityRequested).Select(entry => entry.Key).ToHashSet();
                if (preferences.WindowsVisible)
                    visible.Add(Guid.Empty);
                var positions = RestoreDisplayPositions(next, previous, visible, displayLayout);
                var saved = StoreDisplayPositions(preferences, displayLayout, previous);
                saved = StoreDisplayPositions(saved, next, positions);
                storage.Save(saved);
                preferences = saved;
                displayLayout = next;
            }
            retryDisplayPlacement = !ApplyDisplayPositions();
            if (retryDisplayPlacement)
                note.ShowNotice("显示器正在切换，稍后继续恢复窗口布局。");
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("DisplayLayout", ex);
            retryDisplayPlacement = true;
            note.ShowNotice("暂时无法保存显示布局，稍后会重试。");
        }
        finally
        {
            restoringDisplayLayout = false;
            displayChangePending = retryDisplayPlacement;
            if (retryDisplayPlacement)
                displayTimer?.Start();
        }
    }
}
