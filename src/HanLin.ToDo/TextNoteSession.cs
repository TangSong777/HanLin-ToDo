using System;
using System.IO;
using System.Security;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed class TextNoteSession : IDisposable
{
    private readonly TextNoteStore store;
    private readonly Guid id;
    private readonly Func<BlockSnapshot> capture;
    private readonly Action<string?> notice;
    private readonly DispatcherTimer timer;
    private bool contentDirty;
    private bool dirty;

    internal TextNoteState State { get; private set; }

    internal TextNoteSession(TextNoteStore store, Guid id, TextNoteState state,
        Dispatcher dispatcher, Func<BlockSnapshot> capture, Action<string?> notice)
    {
        this.store = store;
        this.id = id;
        State = state;
        this.capture = capture;
        this.notice = notice;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        timer.Tick += OnTick;
    }

    // Display placements are already persisted by the multi-window layout transaction.
    internal void ApplyPlacement(TextNoteState next) => State = next;

    internal void ContentChanged()
    {
        contentDirty = true;
        Update(State);
    }

    internal void Update(TextNoteState next)
    {
        State = next;
        dirty = true;
        // Continuous typing must not postpone the first pending write.
        if (!timer.IsEnabled) timer.Start();
    }

    private void OnTick(object? sender, EventArgs args) => Save(State);

    internal bool Save(TextNoteState next)
    {
        timer.Stop();
        if (!dirty && next == State) return true;
        try
        {
            if (contentDirty)
            {
                var snapshot = capture();
                next = next with { Content = snapshot.Content, BlockKeys = snapshot.Keys, Rtf = null };
            }
            store.Save(id, next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            notice("保存失败，内容还在。");
            return false;
        }
        State = next;
        contentDirty = false;
        dirty = false;
        notice(null);
        return true;
    }

    internal bool Flush() => Save(State);

    public void Dispose()
    {
        timer.Stop();
        timer.Tick -= OnTick;
    }
}
