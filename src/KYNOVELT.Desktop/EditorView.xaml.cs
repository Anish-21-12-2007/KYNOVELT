using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Search;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

public partial class EditorView : UserControl
{
    private readonly TextDocument empty = new();
    private EditorTab? displayed;
    private bool? splitWebsite;
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;

    public EditorView()
    {
        InitializeComponent();
        SearchPanel.Install(Source.TextArea);
        Source.Options.EnableHyperlinks = false;
        Source.Options.EnableEmailHyperlinks = false;
        Source.TextArea.AllowDrop = false;
        DataObject.AddPastingHandler(Source.TextArea, CheckPaste);
        Source.TextArea.Caret.PositionChanged += (_, _) => UpdatePosition();
        Website.LayoutChanged += LayoutWebsite;
        DataContextChanged += OnWorkspaceChanged;
    }

    private void OnWorkspaceChanged(object sender, DependencyPropertyChangedEventArgs change)
    {
        if (change.OldValue is WorkspaceViewModel prior)
        {
            prior.PropertyChanged -= OnWorkspacePropertyChanged;
            prior.EditorLineRequested -= Jump;
        }
        if (change.NewValue is WorkspaceViewModel current)
        {
            current.PropertyChanged += OnWorkspacePropertyChanged;
            current.EditorLineRequested += Jump;
        }
        UpdateEditor();
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (string.IsNullOrEmpty(change.PropertyName) || change.PropertyName == nameof(Vm.SelectedEditorTab))
            UpdateEditor();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs change) => UpdateEditor();

    private void UpdateEditor()
    {
        var vm = DataContext as WorkspaceViewModel;
        var selection = vm?.SelectedEditorTab;
        if (!ReferenceEquals(selection, displayed))
        {
            if (displayed != null) displayed.PropertyChanged -= OnTabPropertyChanged;
            displayed = selection;
            if (displayed != null) displayed.PropertyChanged += OnTabPropertyChanged;
        }
        var document = selection?.Buffer ?? empty;
        if (!ReferenceEquals(Source.Document, document))
        {
            Source.Document = document;
            Source.SyntaxHighlighting = selection == null || SystemParameters.HighContrast ? null :
                HighlightingManager.Instance.GetDefinitionByExtension(System.IO.Path.GetExtension(selection.RelativePath));
        }
        bool ready = vm?.CanBrowseWorkspace == true && selection != null;
        bool editing = ready && vm!.CanWriteEditor && selection is { Conflict: false, Original.CanEditFormat: true };
        Source.IsReadOnly = !editing;
        CheckDiskButton.IsEnabled = ReloadButton.IsEnabled = GoButton.IsEnabled = ready;
        CloseTabButton.IsEnabled = vm?.Editable == true && selection != null;
        ContextButton.IsEnabled = ready && selection is { IsDirty: false, Conflict: false };
        PreviewSaveButton.IsEnabled = editing && selection!.IsDirty;
        SaveButton.IsEnabled = editing && selection!.Prepared != null && vm?.IsPaused == false;
        PreviewPageButton.Visibility = selection != null && ProjectPagePreview.Supports(selection.RelativePath) ? Visibility.Visible : Visibility.Collapsed;
        PreviewPageButton.IsEnabled = vm?.CanPreviewEditorPage(selection) == true;
        DiffPreview.Visibility = selection?.Prepared != null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePosition();
    }

    private void UpdatePosition()
    {
        FilePosition.Text = displayed == null ? "Open a text file from the project tree or search results." :
            $"{displayed.RelativePath}  ·  Ln {Source.TextArea.Caret.Line}, Col {Source.TextArea.Caret.Column}  ·  " +
            (displayed.Conflict ? "Disk conflict" : displayed.IsDirty ? "Unsaved" : "Saved") +
            $"  ·  {displayed.Original.Format}" + (Source.IsReadOnly ? "  ·  Read-only" : "");
    }

    private void CheckPaste(object sender, DataObjectPastingEventArgs args)
    {
        if (!args.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
            args.DataObject.GetData(DataFormats.UnicodeText) is not string text ||
            text.Length > ProjectIndexer.MaxFileBytes - Source.Document.TextLength + Source.SelectionLength)
            args.CancelCommand();
    }

    private async void OpenTreeFile(object sender, MouseButtonEventArgs args) => await OpenTreeSelection();
    private async void OpenTreeFileKey(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; await OpenTreeSelection(); } }
    private async Task OpenTreeSelection()
    {
        if (SourceTree.SelectedItem is ProjectTreeNode { IsDirectory: false } node)
            await Vm.OpenEditorFileAsync(node.RelativePath);
    }

    private async void SearchProject(object sender, RoutedEventArgs args) => await Vm.SearchProjectTextAsync();
    private async void SearchKey(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; await Vm.SearchProjectTextAsync(); } }
    private async void OpenMatch(object sender, MouseButtonEventArgs args) => await OpenMatchSelection();
    private async void OpenMatchKey(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; await OpenMatchSelection(); } }
    private async Task OpenMatchSelection()
    {
        if (Matches.SelectedItem is ProjectTextMatch match && await Vm.OpenEditorFileAsync(match.RelativePath) != null)
            Jump(match.LineNumber);
    }

    private void GoToLine(object sender, RoutedEventArgs args)
    {
        if (int.TryParse(LineNumber.Text, out int line)) Jump(line);
    }

    private void Jump(int line)
    {
        WorkspaceTabs.SelectedIndex = 0;
        Source.TextArea.Caret.Offset = Source.Document.GetLineByNumber(Math.Clamp(line, 1, Source.Document.LineCount)).Offset;
        Source.ScrollToLine(Source.TextArea.Caret.Line);
        Source.Focus();
    }

    private async void PreviewSave(object sender, RoutedEventArgs args) { if (displayed is { } tab) await Vm.PreviewEditorSaveAsync(tab); }
    private async void Save(object sender, RoutedEventArgs args) { if (displayed is { } tab) await Vm.SaveEditorAsync(tab); }
    private async void PreviewSavedPage(object sender, RoutedEventArgs args)
    {
        if (displayed is { } tab && IsVisible) await Website.OpenAsync(Vm, tab);
    }

    private void EditorCanvasSizeChanged(object sender, SizeChangedEventArgs args) => LayoutWebsite();

    private void LayoutWebsite()
    {
        if (Website == null || EditorCanvas == null) return;
        bool? split = Website.IsOpen ? EditorCanvas.ActualWidth >= 650 : null;
        if (split == splitWebsite) return;
        splitWebsite = split;
        SourceColumn.MinWidth = split == true ? 230 : 0;
        WebsiteColumn.MinWidth = split == true ? 310 : 0;
        SourceColumn.Width = split == false ? new(0) : new(1, GridUnitType.Star);
        WebsiteColumn.Width = split == null ? new(0) : new(1.1, GridUnitType.Star);
        PreviewGapColumn.Width = split == true ? new(10) : new(0);
        SourceFrame.Visibility = split == false ? Visibility.Collapsed : Visibility.Visible;
        WebsiteSplitter.Visibility = split == true ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void CheckDisk(object sender, RoutedEventArgs args) { if (displayed is { } tab) await Vm.CheckEditorDiskAsync(tab); }
    private async void Reload(object sender, RoutedEventArgs args)
    {
        if (displayed is { } tab && ConfirmDiscard(tab))
            await Vm.CheckEditorDiskAsync(tab, reload: true, discard: true);
    }

    private void CloseTab(object sender, RoutedEventArgs args)
    {
        if (displayed is { } tab && ConfirmDiscard(tab)) Vm.CloseEditorTab(tab, discard: true);
    }

    private bool ConfirmDiscard(EditorTab tab) => !tab.IsDirty || MessageBox.Show(Window.GetWindow(this),
        $"Discard unsaved changes to {tab.RelativePath}?", "Discard draft", MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void SelectContext(object sender, RoutedEventArgs args)
    {
        if (displayed is not { } tab) return;
        int first = Source.SelectionLength == 0 ? Source.TextArea.Caret.Line : tab.Buffer.GetLineByOffset(Source.SelectionStart).LineNumber;
        int last = Source.SelectionLength == 0 ? first : tab.Buffer.GetLineByOffset(Source.SelectionStart + Source.SelectionLength - 1).LineNumber;
        Vm.SelectEditorContext(tab, first, last);
    }

    private async void RunCli(object sender, RoutedEventArgs args) => await Vm.RunProjectCliAsync();
    private async void CliKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter) { args.Handled = true; await Vm.RunProjectCliAsync(); }
    }
}
