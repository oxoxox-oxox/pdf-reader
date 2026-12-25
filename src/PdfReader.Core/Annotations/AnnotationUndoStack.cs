namespace PdfReader.Core.Annotations;

/// <summary>
/// Simple undo/redo command stack for per-document annotations.
/// </summary>
public sealed class AnnotationUndoStack
{
    public sealed record Command(Action Undo, Action Redo);

    private readonly Stack<Command> _undoStack = new();
    private readonly Stack<Command> _redoStack = new();
    private const int MaxDepth = 100;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void PushAndExecute(Action execute, Action undo)
    {
        execute();
        _undoStack.Push(new Command(undo, execute));
        _redoStack.Clear();

        if (_undoStack.Count > MaxDepth)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (var i = MaxDepth - 1; i >= 0; i--)
                _undoStack.Push(items[i]);
        }
    }

    public bool Undo()
    {
        if (!_undoStack.TryPop(out var cmd))
            return false;
        cmd.Undo();
        _redoStack.Push(cmd);
        return true;
    }

    public bool Redo()
    {
        if (!_redoStack.TryPop(out var cmd))
            return false;
        cmd.Redo();
        _undoStack.Push(cmd);
        return true;
    }

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
