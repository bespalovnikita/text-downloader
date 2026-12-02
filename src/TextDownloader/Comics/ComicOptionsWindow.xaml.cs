using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TextDownloader.Core;

namespace TextDownloader;

internal partial class ComicOptionsWindow : Window
{
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string>? _initialChapters;
    private readonly Func<Window, bool, CancellationToken, Task<ComicCatalog>> _load;
    private readonly bool _canReadInBrowser;
    private readonly bool _requiresBrowser;
    private ChapterChoice[] _chapters = [];
    private HashSet<string>? _defaultChapters;
    private int _availableCount;
    private bool _bulkChange;

    public List<string>? ChapterIds { get; private set; }
    public ComicExportMode ExportMode { get; private set; }

    public ComicOptionsWindow(string title, List<string>? chapterIds, ComicExportMode mode, bool canReadInBrowser,
        bool requiresBrowser, Func<Window, bool, CancellationToken, Task<ComicCatalog>> load)
    {
        _initialChapters = chapterIds?.ToHashSet(StringComparer.Ordinal);
        _canReadInBrowser = canReadInBrowser;
        _requiresBrowser = requiresBrowser && canReadInBrowser;
        _load = load;
        InitializeComponent();
        WorkTitle.Text = title;
        Mode.SelectedValue = Enum.IsDefined(mode) ? mode : ComicExportMode.SingleBook;
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _stop.Cancel();
            _stop.Dispose();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (_requiresBrowser)
        {
            Status.Text = "Для этого источника настроен вход через браузер.";
            ReadInBrowser.Visibility = Visibility.Visible;
            return;
        }
        await LoadAsync(useBrowser: false);
    }

    private async void OnRetry(object sender, RoutedEventArgs e) => await LoadAsync(useBrowser: false);
    private async void OnReadInBrowser(object sender, RoutedEventArgs e) => await LoadAsync(useBrowser: true);

    private async Task LoadAsync(bool useBrowser)
    {
        CancellationToken token = _stop.Token;
        Retry.Visibility = ReadInBrowser.Visibility = Visibility.Collapsed;
        Status.Text = useBrowser ? "Получаем список глав через браузер…" : "Получаем список глав…";
        try
        {
            var catalog = await _load(this, useBrowser, token);
            if (token.IsCancellationRequested) return;
            Display(catalog);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            Status.Text = error is OperationCanceledException ? "Получение списка глав остановлено." : error.Message;
            Retry.Visibility = _requiresBrowser ? Visibility.Collapsed : Visibility.Visible;
            ReadInBrowser.Visibility = _canReadInBrowser ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Display(ComicCatalog catalog)
    {
        WorkTitle.Text = catalog.Title;
        _defaultChapters = catalog.DefaultChapterIds?.ToHashSet(StringComparer.Ordinal);
        var savedSelection = _initialChapters ?? _defaultChapters;
        _chapters = catalog.Chapters.Select((chapter, index) => new ChapterChoice(chapter, index,
            chapter.IsAvailable && (savedSelection is null || savedSelection.Contains(chapter.Id)))).ToArray();
        foreach (var choice in _chapters) choice.PropertyChanged += OnChapterChanged;
        var available = _chapters.Where(choice => choice.Chapter.IsAvailable).ToArray();
        _availableCount = available.Length;
        foreach (var group in available.GroupBy(choice => choice.RangeLabel, StringComparer.Ordinal).Where(group => group.Skip(1).Any()))
            foreach (var choice in group) choice.IncludeCatalogPosition = true;
        Chapters.ItemsSource = _chapters;
        RangeStart.ItemsSource = RangeEnd.ItemsSource = available;
        RangeStart.SelectedIndex = 0;
        RangeEnd.SelectedIndex = available.Length - 1;
        Volume.ItemsSource = available.Select(choice => choice.Volume).Distinct(StringComparer.Ordinal).ToArray();
        Volume.SelectedIndex = 0;
        DefaultSelection.Visibility = _defaultChapters is null ? Visibility.Collapsed : Visibility.Visible;
        SelectionTools.IsEnabled = Mode.IsEnabled = available.Length > 0;
        Status.Text = available.Length == 0 ? "У произведения нет открытых глав." : "";
        if (available.Length > 0 && _initialChapters is { } saved && _chapters.Count(choice => choice.Selected) != saved.Count)
            Status.Text = "Некоторые ранее выбранные главы сейчас недоступны.";
        UpdateSelection();
    }

    private void OnChapterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_bulkChange) return;
        Status.Text = "";
        UpdateSelection();
    }

    private void OnSelectAll(object sender, RoutedEventArgs e) => SelectChapters(_ => true);

    private void OnSelectDefault(object sender, RoutedEventArgs e) => SelectChapters(IsDefaultChapter);

    private void OnClear(object sender, RoutedEventArgs e) => SelectChapters(_ => false);

    private void OnSelectVolume(object sender, RoutedEventArgs e)
    {
        if (Volume.SelectedItem is string volume) SelectChapters(choice => choice.Volume == volume);
    }

    private void OnSelectRange(object sender, RoutedEventArgs e)
    {
        if (RangeStart.SelectedItem is not ChapterChoice first || RangeEnd.SelectedItem is not ChapterChoice last) return;
        if (first.Index > last.Index)
        {
            Status.Text = "Конечная глава должна идти не раньше начальной.";
            return;
        }
        SelectChapters(choice => choice.Index >= first.Index && choice.Index <= last.Index);
    }

    private bool IsDefaultChapter(ChapterChoice choice) =>
        _defaultChapters is null || _defaultChapters.Contains(choice.Chapter.Id);

    private void SelectChapters(Func<ChapterChoice, bool> choose)
    {
        _bulkChange = true;
        foreach (var choice in _chapters) choice.Selected = choice.Chapter.IsAvailable && choose(choice);
        _bulkChange = false;
        Status.Text = "";
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        int selected = _chapters.Count(choice => choice.Selected);
        SelectionCount.Text = $"Выбрано {selected} из {_availableCount} открытых глав";
        Save.IsEnabled = selected > 0;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!Save.IsEnabled || Mode.SelectedValue is not ComicExportMode mode) return;
        var selected = _chapters.Where(choice => choice.Selected).Select(choice => choice.Chapter.Id).ToList();
        var defaults = _chapters.Where(choice => choice.Chapter.IsAvailable && IsDefaultChapter(choice))
            .Select(choice => choice.Chapter.Id);
        ChapterIds = selected.SequenceEqual(defaults, StringComparer.Ordinal) ? null : selected;
        ExportMode = mode;
        DialogResult = true;
    }

    private sealed class ChapterChoice(ComicCatalogChapter chapter, int index, bool selected) : INotifyPropertyChanged
    {
        private bool _selected = selected;
        public ComicCatalogChapter Chapter { get; } = chapter;
        public int Index { get; } = index;
        public string Volume { get; } = string.IsNullOrWhiteSpace(chapter.Volume) ? "Без тома" : "Том " + chapter.Volume;
        public string Number { get; } = string.IsNullOrWhiteSpace(chapter.Number) ? "—" : chapter.Number;
        private string Coordinates => Number == "—" ? Chapter.Title : $"{Volume}, гл. {Number}";
        public bool IncludeCatalogPosition { get; set; }
        public string RangeLabel => IncludeCatalogPosition ? $"{Coordinates} · № {Index + 1} в списке" : Coordinates;
        public string Access => Chapter.IsAvailable ? "Открыта" : "Закрыта";
        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
