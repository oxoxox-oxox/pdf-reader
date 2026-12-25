using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PdfReader.App.Models;
using PdfReader.App.Views;
using PdfReader.Core.Annotations;
using PdfReader.Core.Engine;
using PdfReader.Core.Models;
using PdfReader.Core.Storage;
using PdfReader.Core.Text;
using PdfReader.Core.Translation;

namespace PdfReader.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<DocumentTab> _tabs = [];
    private readonly AnnotationStore _store = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly AppSettings _settings;
    private readonly DeepSeekTranslator _translator = new();

    private DocumentTab? _activeTab;
    private bool _isUpdatingScrollbars;
    private bool _isUpdatingToc;
    private bool _isSaving;
    private bool _forceClose;
    private CancellationTokenSource? _translateCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _saveFlashCts;
    private TextSelectionResult? _lastSelection;

    public MainWindow()
    {
        InitializeComponent();

        _settings = _settingsStore.Load();
        TabsItemsControl.ItemsSource = _tabs;
        Viewport.HighlightColorHex = _settings.LastHighlightColor;
        Viewport.PenColorHex = _settings.LastPenColor;
        Viewport.PenWidthPt = _settings.LastPenWidthPt;
        PenWidthSlider.Value = _settings.LastPenWidthPt;
        AutoTranslateQuickCheck.IsChecked = _settings.AutoTranslateOnSelect;

        Viewport.ViewportStateChanged += SyncScrollbarsFromViewport;
        Viewport.CurrentPageChanged += OnCurrentPageChanged;
        Viewport.SelectionCompleted += OnSelectionCompleted;
        Viewport.AnnotationAdded += OnAnnotationAdded;
        Viewport.AnnotationRemoved += OnAnnotationRemoved;
        Viewport.AnnotationBatchChanged += UpdateUndoRedoButtons;

        RefreshRecentFilesUi();
        UpdateUiState();
    }

    public void HandleExternalOpenFiles(string[] args)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Focus();

        foreach (var raw in args)
        {
            var path = raw.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) &&
                path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                _ = OpenPdfAsync(path);
            }
        }
    }

    public async Task OpenPdfAsync(string filePath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无效的文件路径：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Reuse existing tab if already open
        var existing = _tabs.FirstOrDefault(t => string.Equals(t.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ActivateTab(existing);
            return;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var session = await PdfDocumentSession.OpenAsync(fullPath);
            var annotations = _store.LoadAnnotations(session.DocumentHash);
            var state = _store.LoadReadingState(session.DocumentHash);

            var tab = new DocumentTab(session, annotations)
            {
                HasUnsavedChanges = annotations.Values.Any(l => l.Count > 0)
            };
            if (state != null && state.Zoom >= 0.25 && state.Zoom <= 5.0)
            {
                tab.Zoom = state.Zoom;
                tab.ScrollY = Math.Max(0, state.ScrollY);
                tab.HasPendingFitWidth = false;
                tab.CurrentPageIndex = Math.Clamp(state.LastPageIndex, 0, Math.Max(0, session.PageCount - 1));
            }

            _tabs.Add(tab);
            _settings.AddRecentFile(fullPath);
            _settingsStore.Save(_settings);
            RefreshRecentFilesUi();

            ActivateTab(tab);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开 PDF 文件：\n{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void ActivateTab(DocumentTab? tab)
    {
        if (_activeTab != null)
        {
            SaveTabReadingState(_activeTab);
            _activeTab.IsActive = false;
        }

        _activeTab = tab;
        if (_activeTab != null)
            _activeTab.IsActive = true;

        SelectionPill.Visibility = Visibility.Collapsed;
        _lastSelection = null;
        Viewport.SetTab(_activeTab);

        PopulateToc(_activeTab, TocFilterTextBox.Text);
        UpdateSearchCountUi();
        UpdateUiState();
    }

    private async Task CloseTabAsync(DocumentTab tab)
    {
        if (tab.HasUnsavedChanges)
        {
            var choice = MessageBox.Show(
                this,
                $"是否保存对“{tab.Title}”的标注修改？",
                "未保存的标注",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
                return;

            if (choice == MessageBoxResult.Yes)
            {
                var saved = await SaveTabInPlaceAsync(tab, showSavedFlash: false);
                if (!saved)
                    return;
            }
            else
            {
                _store.DeleteAnnotationsForDocument(tab.Session.DocumentHash);
                tab.AnnotationsByPage.Clear();
                tab.UndoStack.Clear();
                tab.HasUnsavedChanges = false;
            }
        }

        SaveTabReadingState(tab);
        var idx = _tabs.IndexOf(tab);
        if (idx < 0) return;

        var wasActive = ReferenceEquals(tab, _activeTab);
        _tabs.RemoveAt(idx);

        if (wasActive)
        {
            DocumentTab? next = _tabs.Count == 0
                ? null
                : _tabs[Math.Clamp(idx, 0, _tabs.Count - 1)];
            ActivateTab(next);
        }

        tab.Dispose();
    }

    private void SaveTabReadingState(DocumentTab tab)
    {
        try
        {
            _store.SaveReadingState(new DocumentReadingState(
                tab.Session.DocumentHash,
                tab.FilePath,
                tab.CurrentPageIndex,
                tab.ScrollY,
                tab.Zoom,
                DateTimeOffset.UtcNow));
        }
        catch
        {
            // Non-fatal persistence error on close
        }
    }

    private void UpdateUiState()
    {
        var hasDoc = _activeTab != null;
        EmptyStatePanel.Visibility = hasDoc ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.IsEnabled = hasDoc && !_isSaving;
        PrevPageButton.IsEnabled = hasDoc;
        NextPageButton.IsEnabled = hasDoc;
        PageNumberTextBox.IsEnabled = hasDoc;

        if (hasDoc)
        {
            Title = $"{_activeTab!.Title} - PDF 阅读器";
            PageCountTextBlock.Text = $"/ {_activeTab.Session.PageCount}";
            PageNumberTextBox.Text = (_activeTab.CurrentPageIndex + 1).ToString();
            ZoomTextBlock.Text = $"{Math.Round(Viewport.Zoom * 100)}%";
        }
        else
        {
            Title = "PDF 阅读器";
            PageCountTextBlock.Text = "/ 0";
            PageNumberTextBox.Text = "0";
            ZoomTextBlock.Text = "100%";
        }

        UpdateUndoRedoButtons();
        SyncScrollbarsFromViewport();
    }

    private void UpdateUndoRedoButtons()
    {
        UndoButton.IsEnabled = _activeTab?.UndoStack.CanUndo == true;
        RedoButton.IsEnabled = _activeTab?.UndoStack.CanRedo == true;
    }

    private void SyncScrollbarsFromViewport()
    {
        if (_isUpdatingScrollbars) return;
        _isUpdatingScrollbars = true;
        try
        {
            VerticalScrollBar.Maximum = Viewport.MaxScrollY;
            VerticalScrollBar.ViewportSize = Math.Max(1, Viewport.ActualHeight);
            VerticalScrollBar.LargeChange = Math.Max(20, Viewport.ActualHeight * 0.85);
            VerticalScrollBar.SmallChange = 48;
            VerticalScrollBar.Value = Math.Clamp(Viewport.ScrollY, 0, VerticalScrollBar.Maximum);

            HorizontalScrollBar.Maximum = Viewport.MaxScrollX;
            HorizontalScrollBar.ViewportSize = Math.Max(1, Viewport.ActualWidth);
            HorizontalScrollBar.LargeChange = Math.Max(20, Viewport.ActualWidth * 0.85);
            HorizontalScrollBar.SmallChange = 48;
            HorizontalScrollBar.Value = Math.Clamp(Viewport.ScrollX, 0, HorizontalScrollBar.Maximum);

            if (_activeTab != null)
                ZoomTextBlock.Text = $"{Math.Round(Viewport.Zoom * 100)}%";

            // Hide selection pill while scrolling
            if (SelectionPill.Visibility == Visibility.Visible)
                SelectionPill.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _isUpdatingScrollbars = false;
        }
    }

    private void VerticalScrollBar_Scroll(object sender, ScrollEventArgs e)
    {
        if (_isUpdatingScrollbars) return;
        Viewport.SetScroll(Viewport.ScrollX, VerticalScrollBar.Value, notify: false);
    }

    private void HorizontalScrollBar_Scroll(object sender, ScrollEventArgs e)
    {
        if (_isUpdatingScrollbars) return;
        Viewport.SetScroll(HorizontalScrollBar.Value, Viewport.ScrollY, notify: false);
    }

    private void OnCurrentPageChanged(int pageIndex)
    {
        if (_activeTab == null) return;
        if (!PageNumberTextBox.IsFocused)
            PageNumberTextBox.Text = (pageIndex + 1).ToString();
    }

    private void OnSelectionCompleted(TextSelectionResult? selection, Rect anchorDip)
    {
        _lastSelection = selection;
        if (selection == null || selection.IsEmpty)
        {
            SelectionPill.Visibility = Visibility.Collapsed;
            return;
        }

        // Position floating action pill just above the selection (or below if near top edge)
        SelectionPill.Visibility = Visibility.Visible;
        SelectionPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var pillW = SelectionPill.DesiredSize.Width;
        var pillH = SelectionPill.DesiredSize.Height;

        var left = Math.Clamp(anchorDip.Left + (anchorDip.Width - pillW) * 0.5, 8, Math.Max(8, Viewport.ActualWidth - pillW - 8));
        var top = anchorDip.Top - pillH - 8;
        if (top < 8)
            top = Math.Min(Viewport.ActualHeight - pillH - 8, anchorDip.Bottom + 8);

        Canvas.SetLeft(SelectionPill, left);
        Canvas.SetTop(SelectionPill, Math.Max(8, top));

        if (_settings.AutoTranslateOnSelect)
            _ = TriggerTranslateSelectionAsync(selection);
    }

    private void OnAnnotationAdded(PageAnnotation annotation)
    {
        if (_activeTab == null) return;
        var tab = _activeTab;
        var docHash = tab.Session.DocumentHash;

        tab.UndoStack.PushAndExecute(
            execute: () =>
            {
                tab.AddAnnotationLocal(annotation);
                _store.SaveAnnotation(docHash, annotation);
                tab.HasUnsavedChanges = tab.HasAnyDraftAnnotations();
            },
            undo: () =>
            {
                tab.RemoveAnnotationLocal(annotation);
                _store.DeleteAnnotation(annotation.Id);
                tab.HasUnsavedChanges = tab.HasAnyDraftAnnotations();
            });

        UpdateUndoRedoButtons();
        Viewport.InvalidateVisual();
    }

    private void OnAnnotationRemoved(PageAnnotation annotation)
    {
        if (_activeTab == null) return;
        var tab = _activeTab;
        var docHash = tab.Session.DocumentHash;

        tab.UndoStack.PushAndExecute(
            execute: () =>
            {
                tab.RemoveAnnotationLocal(annotation);
                _store.DeleteAnnotation(annotation.Id);
                tab.HasUnsavedChanges = tab.HasAnyDraftAnnotations();
            },
            undo: () =>
            {
                tab.AddAnnotationLocal(annotation);
                _store.SaveAnnotation(docHash, annotation);
                tab.HasUnsavedChanges = tab.HasAnyDraftAnnotations();
            });

        UpdateUndoRedoButtons();
        Viewport.InvalidateVisual();
    }

    // --- TOC ---
    private void PopulateToc(DocumentTab? tab, string filter)
    {
        _isUpdatingToc = true;
        try
        {
            if (tab == null || tab.Session.Bookmarks.Count == 0)
            {
                TocTreeView.ItemsSource = null;
                TocEmptyTextBlock.Visibility = tab == null ? Visibility.Collapsed : Visibility.Visible;
                return;
            }

            TocEmptyTextBlock.Visibility = Visibility.Collapsed;
            var trimmed = (filter ?? string.Empty).Trim();
            TocTreeView.ItemsSource = string.IsNullOrEmpty(trimmed)
                ? tab.Session.Bookmarks
                : FilterBookmarks(tab.Session.Bookmarks, trimmed);
        }
        finally
        {
            _isUpdatingToc = false;
        }
    }

    private static List<BookmarkNode> FilterBookmarks(IReadOnlyList<BookmarkNode> nodes, string query)
    {
        var matches = new List<BookmarkNode>();
        foreach (var node in nodes)
        {
            var filteredChildren = FilterBookmarks(node.Children, query);
            if (node.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || filteredChildren.Count > 0)
            {
                var copy = new BookmarkNode
                {
                    Title = node.Title,
                    PageIndex = node.PageIndex,
                    NormalizedY = node.NormalizedY,
                    IsExpanded = filteredChildren.Count > 0
                };
                copy.Children.AddRange(filteredChildren);
                matches.Add(copy);
            }
        }
        return matches;
    }

    private void TocFilterTextBox_TextChanged(object sender, TextChangedEventArgs e) =>
        PopulateToc(_activeTab, TocFilterTextBox.Text);

    private void TocTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_isUpdatingToc || _activeTab == null) return;
        if (e.NewValue is BookmarkNode node && node.PageIndex >= 0)
        {
            Viewport.JumpToPage(node.PageIndex, node.NormalizedY);
            Viewport.Focus();
        }
    }

    // --- Translation ---
    private void ShowTranslatePanel(bool visible)
    {
        TranslateToggleButton.IsChecked = visible;
        TranslateColumn.Width = visible ? new GridLength(330) : new GridLength(0);
        TranslateSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task TriggerTranslateSelectionAsync(TextSelectionResult selection)
    {
        ShowTranslatePanel(true);

        _translateCts?.Cancel();
        _translateCts?.Dispose();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        SelectedTermTextBox.Text = selection.SelectedText;
        SelectedContextTextBox.Text = string.IsNullOrWhiteSpace(selection.SurroundingContext)
            ? "(无上下文)"
            : selection.SurroundingContext;
        TranslationOutputTextBox.Clear();
        TranslateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        TranslateStatusText.Text = "正在调用 DeepSeek...";

        try
        {
            await _translator.TranslateSelectionAsync(
                selection.SelectedText,
                selection.SurroundingContext,
                _settings,
                onDelta: delta =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!ct.IsCancellationRequested)
                            TranslationOutputTextBox.AppendText(delta);
                    });
                },
                cancellationToken: ct);

            if (!ct.IsCancellationRequested)
            {
                TranslateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
                TranslateStatusText.Text = "翻译完成";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer selection
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                TranslateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                TranslateStatusText.Text = "翻译失败";
                TranslationOutputTextBox.Text = ex.Message;
            }
        }
    }

    private void QuickTranslateButton_Click(object sender, RoutedEventArgs e)
    {
        SelectionPill.Visibility = Visibility.Collapsed;
        if (_lastSelection != null && !_lastSelection.IsEmpty)
            _ = TriggerTranslateSelectionAsync(_lastSelection);
    }

    private void QuickHighlightButton_Click(object sender, RoutedEventArgs e)
    {
        SelectionPill.Visibility = Visibility.Collapsed;
        Viewport.CommitActiveSelectionAsHighlight();
    }

    private void QuickCopyButton_Click(object sender, RoutedEventArgs e)
    {
        SelectionPill.Visibility = Visibility.Collapsed;
        if (_lastSelection != null && !string.IsNullOrEmpty(_lastSelection.SelectedText))
            Clipboard.SetText(_lastSelection.SelectedText);
    }

    private void CopyTranslationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TranslationOutputTextBox.Text))
            Clipboard.SetText(TranslationOutputTextBox.Text);
    }

    private void AutoTranslateQuickCheck_Changed(object sender, RoutedEventArgs e)
    {
        _settings.AutoTranslateOnSelect = AutoTranslateQuickCheck.IsChecked == true;
        _settingsStore.Save(_settings);
    }

    // --- Toolbar actions ---
    private void TabHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DocumentTab tab })
            ActivateTab(tab);
    }

    private async void CloseTabButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: DocumentTab tab })
            await CloseTabAsync(tab);
    }

    private void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开 PDF 文件",
            Filter = "PDF 文件 (*.pdf)|*.pdf|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            foreach (var file in dialog.FileNames)
                _ = OpenPdfAsync(file);
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab != null)
            await SaveTabInPlaceAsync(_activeTab, showSavedFlash: true);
    }

    private async Task<bool> SaveTabInPlaceAsync(DocumentTab tab, bool showSavedFlash)
    {
        if (_isSaving)
            return false;

        SaveTabReadingState(tab);

        if (!tab.HasAnyDraftAnnotations())
        {
            tab.HasUnsavedChanges = false;
            if (showSavedFlash)
                FlashSavedIndicator();
            return true;
        }

        _isSaving = true;
        SaveButton.IsEnabled = false;
        Mouse.OverrideCursor = Cursors.Wait;

        var filePath = tab.FilePath;
        var oldHash = tab.Session.DocumentHash;
        var oldSession = tab.Session;
        var scrollX = tab.ScrollX;
        var scrollY = tab.ScrollY;
        var zoom = tab.Zoom;
        var currentPage = tab.CurrentPageIndex;
        var wasActive = ReferenceEquals(tab, _activeTab);
        var tempPath = $"{filePath}.saving_{Guid.NewGuid():N}.tmp";

        var snapshot = tab.AnnotationsByPage.ToDictionary(
            kvp => kvp.Key,
            kvp => new List<PageAnnotation>(kvp.Value));

        var oldSessionDisposed = false;
        try
        {
            await PdfAnnotationExporter.ExportAnnotatedPdfAsync(filePath, tempPath, snapshot);

            if (wasActive)
                Viewport.SetTab(null);

            await oldSession.DisposeAsync();
            oldSessionDisposed = true;

            File.Move(tempPath, filePath, overwrite: true);

            _store.DeleteAnnotationsForDocument(oldHash);
            tab.AnnotationsByPage.Clear();
            tab.UndoStack.Clear();
            tab.HasUnsavedChanges = false;

            var newSession = await PdfDocumentSession.OpenAsync(filePath);
            tab.ReplaceSession(newSession);
            tab.ScrollX = scrollX;
            tab.ScrollY = scrollY;
            tab.Zoom = zoom;
            tab.CurrentPageIndex = Math.Clamp(currentPage, 0, Math.Max(0, newSession.PageCount - 1));
            tab.HasPendingFitWidth = false;

            SaveTabReadingState(tab);

            if (wasActive)
            {
                Viewport.SetTab(tab);
                PopulateToc(tab, TocFilterTextBox.Text);
                UpdateSearchCountUi();
                UpdateUiState();
            }

            if (showSavedFlash)
                FlashSavedIndicator();

            return true;
        }
        catch (Exception ex)
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }

            if (oldSessionDisposed && File.Exists(filePath))
            {
                try
                {
                    var recovered = await PdfDocumentSession.OpenAsync(filePath);
                    tab.ReplaceSession(recovered);
                    tab.ScrollX = scrollX;
                    tab.ScrollY = scrollY;
                    tab.Zoom = zoom;
                    tab.CurrentPageIndex = Math.Clamp(currentPage, 0, Math.Max(0, recovered.PageCount - 1));
                    tab.HasPendingFitWidth = false;
                    if (wasActive)
                        Viewport.SetTab(tab);
                }
                catch
                {
                }
            }
            else if (wasActive && !oldSessionDisposed)
            {
                Viewport.SetTab(tab);
            }

            MessageBox.Show(this, $"保存 PDF 失败：\n{ex.Message}", "保存错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _isSaving = false;
            SaveButton.IsEnabled = _activeTab != null;
            Mouse.OverrideCursor = null;
            UpdateUndoRedoButtons();
        }
    }

    private void FlashSavedIndicator()
    {
        _saveFlashCts?.Cancel();
        _saveFlashCts?.Dispose();
        _saveFlashCts = new CancellationTokenSource();
        var ct = _saveFlashCts.Token;

        SaveButton.Content = "已保存";
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, ct);
                if (!ct.IsCancellationRequested)
                {
                    await Dispatcher.BeginInvoke(() =>
                    {
                        if (!ct.IsCancellationRequested)
                            SaveButton.Content = "保存";
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);
    }

    private void TocToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var show = TocToggleButton.IsChecked == true;
        TocColumn.Width = show ? new GridLength(260) : new GridLength(0);
        TocSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TranslateToggleButton_Click(object sender, RoutedEventArgs e) =>
        ShowTranslatePanel(TranslateToggleButton.IsChecked == true);

    private void CloseTranslatePanel_Click(object sender, RoutedEventArgs e) =>
        ShowTranslatePanel(false);

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_settings, _translator) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _settingsStore.Save(_settings);
            AutoTranslateQuickCheck.IsChecked = _settings.AutoTranslateOnSelect;
        }
    }

    private void PrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        Viewport.JumpToPage(Math.Max(0, _activeTab.CurrentPageIndex - 1));
    }

    private void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        Viewport.JumpToPage(Math.Min(_activeTab.Session.PageCount - 1, _activeTab.CurrentPageIndex + 1));
    }

    private void PageNumberTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            JumpFromPageNumberBox();
            Viewport.Focus();
        }
    }

    private void PageNumberTextBox_LostFocus(object sender, RoutedEventArgs e) => JumpFromPageNumberBox();

    private void JumpFromPageNumberBox()
    {
        if (_activeTab == null) return;
        if (int.TryParse(PageNumberTextBox.Text.Trim(), out var pageNum))
        {
            var target = Math.Clamp(pageNum - 1, 0, _activeTab.Session.PageCount - 1);
            Viewport.JumpToPage(target);
            PageNumberTextBox.Text = (target + 1).ToString();
        }
        else
        {
            PageNumberTextBox.Text = (_activeTab.CurrentPageIndex + 1).ToString();
        }
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => Viewport.SetZoom(Viewport.Zoom * 1.18);
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => Viewport.SetZoom(Viewport.Zoom / 1.18);
    private void FitWidthButton_Click(object sender, RoutedEventArgs e) => Viewport.FitWidth();
    private void FitPageButton_Click(object sender, RoutedEventArgs e) => Viewport.FitPage();

    private void SetToolMode(ReaderToolMode mode)
    {
        Viewport.ToolMode = mode;
        SelectToolButton.IsChecked = mode == ReaderToolMode.Select;
        HighlightToolButton.IsChecked = mode == ReaderToolMode.Highlighter;
        PenToolButton.IsChecked = mode == ReaderToolMode.Pen;
        EraserToolButton.IsChecked = mode == ReaderToolMode.Eraser;
        HighlightStylePanel.Visibility = mode == ReaderToolMode.Highlighter ? Visibility.Visible : Visibility.Collapsed;
        PenStylePanel.Visibility = mode == ReaderToolMode.Pen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<ReaderToolMode>(tag, out var mode))
            SetToolMode(mode);
    }

    private void HighlightSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            Viewport.HighlightColorHex = hex;
            _settings.LastHighlightColor = hex;
            _settingsStore.Save(_settings);
        }
    }

    private void PenSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            Viewport.PenColorHex = hex;
            _settings.LastPenColor = hex;
            _settingsStore.Save(_settings);
        }
    }

    private void PenWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        Viewport.PenWidthPt = (float)e.NewValue;
        _settings.LastPenWidthPt = (float)e.NewValue;
        _settingsStore.Save(_settings);
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.UndoStack.Undo() == true)
        {
            UpdateUndoRedoButtons();
            Viewport.InvalidateVisual();
        }
    }

    private void RedoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.UndoStack.Redo() == true)
        {
            UpdateUndoRedoButtons();
            Viewport.InvalidateVisual();
        }
    }

    // --- Search ---
    private void SearchToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBar.Visibility == Visibility.Visible)
        {
            SearchCloseButton_Click(sender, e);
        }
        else
        {
            SearchBar.Visibility = Visibility.Visible;
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
        }
    }

    private async void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var query = SearchTextBox.Text;
            if (_activeTab == null) return;

            if (string.Equals(_activeTab.SearchQuery, query, StringComparison.Ordinal) && _activeTab.SearchMatches.Count > 0)
            {
                MoveSearchMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                return;
            }

            await RunSearchAsync(query);
        }
        else if (e.Key == Key.Escape)
        {
            SearchCloseButton_Click(sender, e);
        }
    }

    private async Task RunSearchAsync(string query)
    {
        if (_activeTab == null) return;
        var tab = _activeTab;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        tab.SearchQuery = query;
        tab.SearchMatches = [];
        tab.ActiveSearchMatchIndex = -1;
        SearchCountText.Text = "...";

        try
        {
            var matches = await tab.Session.SearchAllPagesAsync(query, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_activeTab, tab))
                return;

            tab.SearchMatches = matches;
            if (matches.Count > 0)
            {
                tab.ActiveSearchMatchIndex = 0;
                Viewport.JumpToSearchMatch(matches[0]);
            }
            UpdateSearchCountUi();
            Viewport.InvalidateVisual();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void MoveSearchMatch(int delta)
    {
        if (_activeTab == null || _activeTab.SearchMatches.Count == 0)
            return;

        var count = _activeTab.SearchMatches.Count;
        var next = (_activeTab.ActiveSearchMatchIndex + delta + count) % count;
        _activeTab.ActiveSearchMatchIndex = next;
        UpdateSearchCountUi();
        Viewport.JumpToSearchMatch(_activeTab.SearchMatches[next]);
    }

    private void UpdateSearchCountUi()
    {
        if (_activeTab == null || _activeTab.SearchMatches.Count == 0)
            SearchCountText.Text = "0/0";
        else
            SearchCountText.Text = $"{_activeTab.ActiveSearchMatchIndex + 1}/{_activeTab.SearchMatches.Count}";
    }

    private void SearchPrevButton_Click(object sender, RoutedEventArgs e) => MoveSearchMatch(-1);
    private void SearchNextButton_Click(object sender, RoutedEventArgs e) => MoveSearchMatch(1);

    private void SearchCloseButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBar.Visibility = Visibility.Collapsed;
        _searchCts?.Cancel();
        if (_activeTab != null)
        {
            _activeTab.SearchQuery = string.Empty;
            _activeTab.SearchMatches = [];
            _activeTab.ActiveSearchMatchIndex = -1;
            Viewport.InvalidateVisual();
        }
        UpdateSearchCountUi();
        Viewport.Focus();
    }

    // --- Drag & Drop / Recent Files ---
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            e.Effects = DragDropEffects.Copy;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files)
            {
                if (f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    _ = OpenPdfAsync(f);
            }
        }
    }

    private void RefreshRecentFilesUi()
    {
        var existing = _settings.RecentFiles.Where(File.Exists).Take(6).ToList();
        RecentFilesList.ItemsSource = existing;
        RecentFilesPanel.Visibility = existing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecentFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path })
            _ = OpenPdfAsync(path);
    }

    // --- Keyboard Shortcuts ---
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var typingInBox = Keyboard.FocusedElement is TextBox or PasswordBox;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (ctrl && e.Key == Key.O) { OpenFileButton_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { SaveButton_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.B)
        {
            TocToggleButton.IsChecked = TocToggleButton.IsChecked != true;
            TocToggleButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.F) { SearchToggleButton_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Z && !typingInBox) { UndoButton_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y && !typingInBox) { RedoButton_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add)) { Viewport.SetZoom(Viewport.Zoom * 1.15); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract)) { Viewport.SetZoom(Viewport.Zoom / 1.15); e.Handled = true; return; }
        if (ctrl && e.Key == Key.D0) { Viewport.SetZoom(1.0); e.Handled = true; return; }
        if (ctrl && e.Key == Key.C && !typingInBox && _lastSelection != null && !_lastSelection.IsEmpty)
        {
            Clipboard.SetText(_lastSelection.SelectedText);
            e.Handled = true;
            return;
        }

        if (typingInBox) return;

        switch (e.Key)
        {
            case Key.Space:
                Viewport.SetSpacePanActive(true);
                e.Handled = true;
                break;
            case Key.V: SetToolMode(ReaderToolMode.Select); break;
            case Key.H: SetToolMode(ReaderToolMode.Highlighter); break;
            case Key.P: SetToolMode(ReaderToolMode.Pen); break;
            case Key.E: SetToolMode(ReaderToolMode.Eraser); break;
            case Key.PageDown: Viewport.ScrollBy(0, Viewport.ActualHeight * 0.9); e.Handled = true; break;
            case Key.PageUp: Viewport.ScrollBy(0, -Viewport.ActualHeight * 0.9); e.Handled = true; break;
            case Key.Home: Viewport.SetScroll(Viewport.ScrollX, 0); e.Handled = true; break;
            case Key.End: Viewport.SetScroll(Viewport.ScrollX, Viewport.MaxScrollY); e.Handled = true; break;
            case Key.Escape:
                SelectionPill.Visibility = Visibility.Collapsed;
                Viewport.ClearSelection();
                break;
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            Viewport.SetSpacePanActive(false);
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceClose)
        {
            var dirtyTabs = _tabs.Where(t => t.HasUnsavedChanges).ToList();
            if (dirtyTabs.Count > 0)
            {
                e.Cancel = true;
                _ = PromptAndCloseWindowAsync(dirtyTabs);
                return;
            }
        }

        foreach (var tab in _tabs)
        {
            SaveTabReadingState(tab);
            tab.Dispose();
        }
        _tabs.Clear();
        _saveFlashCts?.Cancel();
        _saveFlashCts?.Dispose();
        _translateCts?.Dispose();
        _searchCts?.Dispose();
        _translator.Dispose();
        _store.Dispose();
    }

    private async Task PromptAndCloseWindowAsync(List<DocumentTab> dirtyTabs)
    {
        foreach (var tab in dirtyTabs)
        {
            var choice = MessageBox.Show(
                this,
                $"是否保存对“{tab.Title}”的标注修改？",
                "未保存的标注",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
                return;

            if (choice == MessageBoxResult.Yes)
            {
                var saved = await SaveTabInPlaceAsync(tab, showSavedFlash: false);
                if (!saved)
                    return;
            }
            else
            {
                _store.DeleteAnnotationsForDocument(tab.Session.DocumentHash);
                tab.AnnotationsByPage.Clear();
                tab.UndoStack.Clear();
                tab.HasUnsavedChanges = false;
            }
        }

        _forceClose = true;
        Close();
    }
}
