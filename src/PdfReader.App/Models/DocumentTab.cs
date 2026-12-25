using System.ComponentModel;
using System.Runtime.CompilerServices;
using PdfReader.Core.Annotations;
using PdfReader.Core.Engine;
using PdfReader.Core.Models;

namespace PdfReader.App.Models;

public enum ReaderToolMode
{
    Select,
    Highlighter,
    Pen,
    Eraser
}

public sealed class DocumentTab : INotifyPropertyChanged, IDisposable
{
    public PdfDocumentSession Session { get; private set; }
    public string Title => Session.FileName;
    public string DisplayTitle => _hasUnsavedChanges ? $"* {Title}" : Title;
    public string FilePath => Session.FilePath;
    public Dictionary<int, List<PageAnnotation>> AnnotationsByPage { get; }
    public AnnotationUndoStack UndoStack { get; } = new();

    public double ScrollX { get; set; }
    public double ScrollY { get; set; }
    public double Zoom { get; set; } = 1.0;
    public bool HasPendingFitWidth { get; set; } = true;
    public int CurrentPageIndex { get; set; }

    public string SearchQuery { get; set; } = string.Empty;
    public List<SearchMatch> SearchMatches { get; set; } = [];
    public int ActiveSearchMatchIndex { get; set; } = -1;

    private bool _hasUnsavedChanges;
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        set
        {
            if (_hasUnsavedChanges == value) return;
            _hasUnsavedChanges = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
        }
    }

    public DocumentTab(PdfDocumentSession session, Dictionary<int, List<PageAnnotation>> annotations)
    {
        Session = session;
        AnnotationsByPage = annotations;
    }

    public void ReplaceSession(PdfDocumentSession newSession)
    {
        Session = newSession;
        OnPropertyChanged(nameof(Session));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(FilePath));
    }

    public bool HasAnyDraftAnnotations() =>
        AnnotationsByPage.Values.Any(list => list.Count > 0);

    public List<PageAnnotation> GetPageAnnotations(int pageIndex)
    {
        if (!AnnotationsByPage.TryGetValue(pageIndex, out var list))
            return [];
        return list;
    }

    public void AddAnnotationLocal(PageAnnotation annotation)
    {
        if (!AnnotationsByPage.TryGetValue(annotation.PageIndex, out var list))
        {
            list = [];
            AnnotationsByPage[annotation.PageIndex] = list;
        }
        list.Add(annotation);
    }

    public void RemoveAnnotationLocal(PageAnnotation annotation)
    {
        if (AnnotationsByPage.TryGetValue(annotation.PageIndex, out var list))
            list.RemoveAll(a => a.Id == annotation.Id);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose() => Session.Dispose();
}
