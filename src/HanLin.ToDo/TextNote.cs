using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed class TextNote
{
    private readonly TextNoteStore store;
    private readonly TextNoteView view;
    private readonly DesktopSurface desktop;
    private readonly DispatcherTimer saveTimer;
    private TextNoteState state;
    private NotePreferences preferences;
    private bool contentDirty;
    private bool dirty;

    public Guid Id { get; }
    public bool Visible => state.Visible;
    public string Title => state.Title;
    public DesktopSurface Surface => desktop;
    public NotePlacement? DisplayPlacement => desktop.DisplayPlacement ??
        (preferences.Left is not null && preferences.Top is not null ? NotePlacement.From(preferences) : null);
    public event Action<TextNote>? TitleChanged;

    public TextNote(TextNoteStore store, Guid id, TextNoteState initial, NoteTheme theme, NotePlacement? placement,
        Func<IReadOnlyList<DesktopSurface.PlacementUpdate>, bool> savePlacements, Func<IntPtr, bool>? displayChangePending = null)
    {
        this.store = store;
        Id = id;
        state = placement is null ? initial : initial with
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
        view = new TextNoteView(state.Title, state.Rtf);
        view.Apply(preferences);
        desktop = new DesktopSurface(view, preferences, savePlacements, id, WindowCaption, displayChangePending);
        saveTimer = new DispatcherTimer(DispatcherPriority.Background, view.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        saveTimer.Tick += (_, _) => Flush();
        view.Edited += () =>
        {
            contentDirty = true;
            MarkDirty();
        };
        view.CloseRequested += Close;
        desktop.CloseRequested += Close;
        view.SaveTitle = Rename;
        view.TopMostRequested += () =>
        {
            state = state with { Pinned = !state.Pinned };
            Apply(preferences with { Pinned = state.Pinned });
            MarkDirty();
            view.FocusEditor();
        };
        view.LockRequested += () =>
        {
            desktop.EndDrag();
            bool locked = !state.Locked;
            state = state with
            {
                Locked = locked, Scale = locked ? preferences.Theme.Scale : null,
                Width = preferences.Theme.Width, Height = preferences.Theme.Height
            };
            Apply(preferences with { Locked = state.Locked });
            MarkDirty();
            view.FocusEditor();
        };
    }

    public void RefreshDesktop() => desktop.SetVisible(Visible);

    public void Show(bool focus = true)
    {
        if (!Visible)
        {
            state = state with { Visible = true };
            MarkDirty();
        }
        RefreshDesktop();
        if (focus)
        {
            desktop.Activate();
            if (!view.IsTitleEditing)
                view.FocusEditor();
        }
    }

    public void EditTitle()
    {
        Show(focus: false);
        desktop.Activate();
        view.BeginTitleEdit();
    }

    private string WindowCaption => "寒淋待办 · " + state.Title;

    private bool Rename(string text)
    {
        string title = TextNoteState.NormalizeTitle(text);
        if (title == state.Title)
            return true;
        dirty = true;
        if (!Flush(state with { Title = title }))
            return false;
        view.SetTitle(title);
        desktop.SetCaption(WindowCaption);
        TitleChanged?.Invoke(this);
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
            Scale = state.Locked ? preferences.Theme.Scale : theme.Scale
        }).Normalize(preserveSize: state.Locked || theme.Scale == preferences.Theme.Scale)
    };

    public bool PrepareForExit(bool recoverFocus = true)
    {
        desktop.EndDrag();
        if (view.CommitTitle(focusBody: false) && Flush())
            return true;
        if (recoverFocus)
            Show();
        return false;
    }

    private bool Flush() => Flush(state);

    private bool Flush(TextNoteState next)
    {
        saveTimer.Stop();
        if (!dirty)
            return true;
        if (contentDirty)
        {
            byte[] rtf = view.Capture(out bool empty);
            next = next with { Rtf = empty ? null : rtf };
            state = state with { Rtf = next.Rtf };
            contentDirty = false;
        }
        try
        {
            store.Save(Id, next);
            state = next;
            dirty = false;
            view.ShowNotice(null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            view.ShowNotice("保存失败，内容还在。");
            return false;
        }
    }

    public void ApplyPlacement(NotePlacement placement)
    {
        state = state with
        {
            Left = placement.Left, Top = placement.Top, Width = placement.Width, Height = placement.Height,
            Pixels = placement.Pixels, Scale = placement.Scale
        };
        Apply(placement.ApplyTo(preferences));
    }

    private void Apply(NotePreferences next)
    {
        preferences = next;
        view.Apply(next);
        desktop.Apply(next);
    }

    private void MarkDirty()
    {
        dirty = true;
        if (!saveTimer.IsEnabled)
            saveTimer.Start();
    }

    private void Close()
    {
        if (!Visible || !view.CommitTitle(focusBody: false))
            return;
        desktop.EndDrag();
        dirty = true;
        if (!Flush(state with { Visible = false }))
            return;
        desktop.SetVisible(false);
    }

    public void Release()
    {
        desktop.Dispose();
        saveTimer.Stop();
    }
}
