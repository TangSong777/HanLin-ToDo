using System;
using System.Collections.Generic;
using System.Globalization;

namespace HanLin.ToDo;

internal sealed class TextNote
{
    private readonly TextNoteSession session;
    private readonly TextNoteView view;
    private readonly DesktopSurface desktop;
    private TextNoteState State => session.State;
    private NotePreferences preferences;

    public Guid Id { get; }
    internal TextNoteView EditorView => view;
    public bool Visible => State.Visible;
    public TextNoteInfo Info => new(State.Title, State.Date!.Value, State.Archive);
    public event Action? ArchiveRequested;
    public DesktopSurface Surface => desktop;
    public NotePlacement? DisplayPlacement => desktop.DisplayPlacement ??
        (preferences.Left is not null && preferences.Top is not null ? NotePlacement.From(preferences) : null);
    public event Action<TextNote>? InfoChanged;
    public event Action<NoteColorMode>? ColorModeRequested
    {
        add => view.ColorModeRequested += value;
        remove => view.ColorModeRequested -= value;
    }

    public TextNote(TextNoteStore store, Guid id, TextNoteState initial, NoteWorkspace workspace, NoteTheme theme, NotePlacement? placement,
        Func<IReadOnlyList<DesktopSurface.PlacementUpdate>, bool> savePlacements, Func<IntPtr, bool>? displayChangePending = null)
    {
        Id = id;
        initial = initial with { Date = initial.Date ?? DateOnly.FromDateTime(DateTime.Today) };
        var state = placement is null ? initial : initial with
        {
            Left = placement.Left, Top = placement.Top, Width = placement.Width, Height = placement.Height,
            Pixels = placement.Pixels, Scale = placement.Scale
        };
        preferences = new NotePreferences
        {
            Left = state.Left, Top = state.Top, Pinned = state.Pinned, Locked = state.Locked, Pixels = state.Pixels,
            Theme = (theme with
            {
                Width = state.Width, Height = state.Height,
                Scale = state.Locked ? state.Scale ?? theme.Scale : theme.Scale
            }).Normalize(preserveSize: state.Pixels is not null)
        };
        view = new TextNoteView(state.Title, state.Rtf, state.Content, id, state.BlockKeys, workspace);
        view.Apply(preferences);
        session = new TextNoteSession(store, id, state, view.Dispatcher, view.Snapshot, view.ShowNotice);
        view.Flush = session.Flush;
        desktop = new DesktopSurface(view, preferences, savePlacements, id, WindowCaption, displayChangePending);
        view.Edited += session.ContentChanged;
        view.CloseRequested += Close;
        desktop.CloseRequested += Close;
        view.SaveTitle = Rename;
        view.SetInfo(Info);
        view.ChangeDate = date => SaveInfo(State with { Date = date });
        view.ArchiveRequested += () => ArchiveRequested?.Invoke();
        view.TopMostRequested += () =>
        {
            session.Update(State with { Pinned = !State.Pinned });
            Apply(preferences with { Pinned = State.Pinned });
            view.FocusEditor();
        };
        view.LockRequested += () =>
        {
            desktop.EndDrag();
            bool locked = !State.Locked;
            session.Update(State with
            {
                Locked = locked, Scale = locked ? preferences.Theme.Scale : null,
                Width = preferences.Theme.Width, Height = preferences.Theme.Height
            });
            Apply(preferences with { Locked = State.Locked });
            view.FocusEditor();
        };
    }

    public void RefreshDesktop(bool windowsVisible) => desktop.SetVisible(windowsVisible && Visible);

    public void Show(bool focus = true)
    {
        if (!Visible)
        {
            session.Update(State with { Visible = true });
        }
        desktop.SetVisible(true);
        if (focus)
        {
            desktop.Activate();
            if (!view.IsTitleEditing)
                view.FocusEditor();
        }
    }

    internal bool Navigate(Guid block)
    {
        if (!view.CommitTitle(focusBody: false)) return false;
        Show();
        return view.Locate(block);
    }

    public void EditTitle()
    {
        Show(focus: false);
        desktop.Activate();
        view.BeginTitleEdit();
    }

    private string WindowCaption => "寒淋待办 · " + State.Title;

    private bool Rename(string text)
    {
        string title = TextNoteState.NormalizeTitle(text);
        var date = State.Date;
        int separator = title.IndexOf('-');
        if (separator > 0 && title[(separator + 1)..].Trim().Length > 0 &&
            DateOnly.TryParseExact(title[..separator].Trim(), "yyyy.M.d",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = parsed;
            title = title[(separator + 1)..].Trim();
        }
        return SaveInfo(State with { Title = title, Date = date });
    }

    public bool ArchiveTo(string? category)
    {
        if (!view.CommitTitle(focusBody: false))
            return false;
        desktop.EndDrag();
        if (!SaveInfo(State with { Archive = category, Visible = category is null && Visible }))
            return false;
        if (!Visible)
            desktop.SetVisible(false);
        return true;
    }

    private bool SaveInfo(TextNoteState next)
    {
        if (next == State)
            return true;
        if (!session.Save(next))
            return false;
        view.SetInfo(Info);
        desktop.SetCaption(WindowCaption);
        InfoChanged?.Invoke(this);
        return true;
    }

    public NotePlacement? PlacementWithTheme(NoteTheme theme) => preferences.Left is null || preferences.Top is null
        ? null : NotePlacement.From(WithTheme(theme));

    public void UpdateTheme(NoteTheme theme) => Apply(WithTheme(theme));

    private NotePreferences WithTheme(NoteTheme theme) => preferences with
    {
        Theme = (theme with
        {
            Width = preferences.Theme.Width, Height = preferences.Theme.Height,
            Scale = State.Locked ? preferences.Theme.Scale : theme.Scale
        }).Normalize(preserveSize: State.Locked || theme.Scale == preferences.Theme.Scale)
    };

    public bool PrepareForExit(bool recoverFocus = true)
    {
        desktop.EndDrag();
        if (view.CommitTitle(focusBody: false) && session.Save(State))
            return true;
        if (recoverFocus && desktop.VisibilityRequested)
            Show();
        return false;
    }

    public void ApplyPlacement(NotePlacement placement)
    {
        session.ApplyPlacement(State with
        {
            Left = placement.Left, Top = placement.Top, Width = placement.Width, Height = placement.Height,
            Pixels = placement.Pixels, Scale = placement.Scale
        });
        Apply(placement.ApplyTo(preferences));
    }

    private void Apply(NotePreferences next)
    {
        preferences = next;
        view.Apply(next);
        desktop.Apply(next);
    }

    private void Close()
    {
        if (!Visible || !view.CommitTitle(focusBody: false))
            return;
        desktop.EndDrag();
        if (!session.Save(State with { Visible = false }))
            return;
        desktop.SetVisible(false);
    }

    public void Release()
    {
        view.Edited -= session.ContentChanged;
        view.CloseRequested -= Close;
        desktop.CloseRequested -= Close;
        view.Disconnect();
        session.Dispose();
        desktop.Dispose();
    }
}
