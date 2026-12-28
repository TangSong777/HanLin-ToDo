using System;
using System.Linq;
using System.Runtime.CompilerServices;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    internal bool Transfer(NoteBlock block, TextNoteView destination)
    {
        var target = destination.editor;
        if (destination == this || destination.disconnected || disconnected || editor.IsReadOnly ||
            target.IsReadOnly || block.Length == 0 || !editor.Model.Blocks.Contains(block) ||
            editor.Workspace != target.Workspace) return false;

        var incoming = editor.Model.Keys[(block.First - 1)..block.Last];
        var occupied = target.Model.Keys.SelectMany(key => key.Ids).ToHashSet();
        if (incoming.SelectMany(key => key.Ids).Any(occupied.Contains)) return false;
        if (Flush?.Invoke() == false || destination.Flush?.Invoke() == false) return false;

        // Rebind the transient attachment tokens to the destination's catalog.
        string raw = editor.Document.GetText(block.Start, block.Length);
        var parts = TextNoteContentCodec.Capture(raw, editor.Attachments);
        string content = TextNoteContentCodec.Load(parts, target.Attachments.Add);
        if (parts.Length != incoming.Length) return false;

        var move = new PairedMove(this, destination);
        move.Apply(destination, () => target.Model.Append(content, incoming));
        if (target.Model.Find(block.Id)?.Id != block.Id || destination.Flush?.Invoke() == false)
        {
            move.Rollback(destination);
            return false;
        }

        // The destination is durable before the source can be removed.
        move.Apply(this, () => editor.Model.Remove(block));
        if (Flush?.Invoke() == false)
        {
            move.Rollback(this);
            move.Rollback(destination);
            return false;
        }
        move.Commit();
        IndexDocument();
        destination.IndexDocument();
        return true;
    }

    // A local undo must never remove the only remaining copy of a moved block.
    private readonly ConditionalWeakTable<object, PairedMove> moveUndo = new();
    private readonly ConditionalWeakTable<object, PairedMove> moveRedo = new();

    private void ForgetAbandonedMove(object? sender, DocumentChangeEventArgs args)
    {
        if (editor.Document.UndoStack.AcceptChanges)
            moveRedo.Remove(editor.Model.Revision);
    }

    internal bool CanReplayMove(bool redo)
    {
        var guards = redo ? moveRedo : moveUndo;
        if (!guards.TryGetValue(editor.Model.Revision, out var move) || move.Ready(this, redo))
            return true;
        ShowNotice("另一张便签有后续改动，请先撤销那里的改动。");
        return false;
    }

    private sealed class PairedMove(TextNoteView source, TextNoteView destination)
    {
        private sealed class Marker(PairedMove pair, TextNoteView owner) : IUndoableOperation
        {
            public void Undo() => pair.Sync(owner, false);
            public void Redo() => pair.Sync(owner, true);
        }

        private bool active;
        private bool syncing;
        private readonly object sourceBefore = source.editor.Model.Revision;
        private readonly object destinationBefore = destination.editor.Model.Revision;
        private object? sourceAfter;
        private object? destinationAfter;

        internal void Apply(TextNoteView owner, Action change)
        {
            var doc = owner.editor.Document;
            using (doc.RunUpdate())
            {
                change();
                doc.UndoStack.Push(new Marker(this, owner));
            }
        }

        internal void Commit()
        {
            active = true;
            sourceAfter = source.editor.Model.Revision;
            destinationAfter = destination.editor.Model.Revision;
            source.moveUndo.AddOrUpdate(sourceAfter, this);
            destination.moveUndo.AddOrUpdate(destinationAfter, this);
        }

        internal void Rollback(TextNoteView owner)
        {
            var stack = owner.editor.Document.UndoStack;
            stack.Undo();
            stack.ClearRedoStack();
            owner.Flush?.Invoke();
        }

        internal bool Ready(TextNoteView owner, bool redo)
        {
            var peer = owner == source ? destination : source;
            var expected = peer == source
                ? (redo ? sourceBefore : sourceAfter) : (redo ? destinationBefore : destinationAfter);
            var guards = redo ? peer.moveRedo : peer.moveUndo;
            return !peer.disconnected && expected != null && peer.editor.Model.Revision == expected &&
                guards.TryGetValue(expected, out var pair) && pair == this &&
                (redo ? peer.editor.CanRedo : peer.editor.CanUndo);
        }

        private void Sync(TextNoteView owner, bool redo)
        {
            if (!active || syncing) return;
            var peer = owner == source ? destination : source;
            var stack = peer.editor.Document.UndoStack;
            if (!Ready(owner, redo)) return;
            syncing = true;
            try
            {
                if (redo) stack.Redo();
                else stack.Undo();
                if (!redo)
                {
                    source.moveRedo.AddOrUpdate(sourceBefore, this);
                    destination.moveRedo.AddOrUpdate(destinationBefore, this);
                }
            }
            finally { syncing = false; }
        }
    }
}
