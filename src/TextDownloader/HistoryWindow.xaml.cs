using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TextDownloader.Core;

namespace TextDownloader;

public sealed partial class HistoryWindow : Window
{
    private static readonly ReadingChoice[] ReadingChoices =
    [
        new("Не начато", ComicReadingStatus.NotStarted),
        new("Читаю", ComicReadingStatus.Reading),
        new("Прочитано", ComicReadingStatus.Read)
    ];

    private readonly LibraryBook[] _books;
    private readonly Func<string?, Task>? _openComicReaderAsync;
    private readonly Action? _libraryChanged;
    private readonly CancellationTokenSource _coverStop = new();
    private readonly SemaphoreSlim _coverSlot = new(1, 1);
    private bool _changingSelection;
    private bool _openingReader;
    private bool _closed;

    public HistoryWindow(IEnumerable<HistoryEntry> history, Action<string?> openBook, Action<string?> openFolder,
        Func<string?, Task>? openComicReaderAsync = null, Action? libraryChanged = null)
    {
        _books = GroupDownloads(history);
        _openComicReaderAsync = openComicReaderAsync;
        _libraryChanged = libraryChanged;
        InitializeComponent();

        StatusFilter.ItemsSource = new[] { new ReadingChoice("Все", null) }.Concat(ReadingChoices);
        StatusFilter.SelectedIndex = 0;
        ReadingStatus.ItemsSource = ReadingChoices;
        ReadingStatus.IsEnabled = libraryChanged is not null;
        Search.TextChanged += (_, _) => RefreshTitles();
        StatusFilter.SelectionChanged += (_, _) => RefreshTitles();
        Titles.SelectionChanged += (_, _) => ShowBook();
        Downloads.SelectionChanged += (_, _) => { if (!_changingSelection) ShowDownload(); };
        Files.SelectionChanged += (_, _) => { if (!_changingSelection) UpdateFileActions(); };
        ReadingStatus.SelectionChanged += OnChangeReadingStatus;
        OpenButton.Click += (_, _) => openBook(SelectedPath);
        FolderButton.Click += (_, _) => openFolder(SelectedPath);
        ReadButton.Click += OnReadComic;
        RefreshTitles();
    }

    private string? SelectedPath => (Files.SelectedItem as LibraryFile)?.Path;

    private void RefreshTitles()
    {
        var current = Titles.SelectedItem as LibraryBook;
        var filter = (StatusFilter.SelectedItem as ReadingChoice)?.Value;
        string query = Search.Text.Trim();
        var matches = _books.Where(book =>
            (filter is null || book.IsComic && book.Status == filter) && book.Matches(query)).ToArray();
        Titles.ItemsSource = matches;
        Titles.SelectedItem = current is not null && matches.Contains(current) ? current : matches.FirstOrDefault();
        EmptyMessage.Text = _books.Length == 0 ? "Скачанные книги появятся здесь" : "По вашему запросу ничего не найдено";
        EmptyMessage.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowBook();
    }

    private void ShowBook()
    {
        var book = Titles.SelectedItem as LibraryBook;
        Details.Visibility = book is null ? Visibility.Hidden : Visibility.Visible;
        Details.DataContext = book;
        ReadingPanel.Visibility = book?.IsComic == true ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPanel.Visibility = book?.Downloads.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _changingSelection = true;
        try
        {
            ReadingStatus.SelectedItem = book?.IsComic == true
                ? ReadingChoices.First(choice => choice.Value == book.Status) : null;
            Downloads.ItemsSource = book?.Downloads;
            Downloads.SelectedIndex = book is null ? -1 : 0;
            ShowDownload();
        }
        finally { _changingSelection = false; }
    }

    private void ShowDownload()
    {
        if (Downloads.SelectedItem is not LibraryDownload download)
        {
            DownloadInfo.Text = "";
            Files.ItemsSource = null;
            UpdateFileActions();
            return;
        }

        var entry = download.Entry;
        var lines = new List<string> { entry.LocalDate };
        if (IsComic(entry))
        {
            if (entry.ComicChapterCount > 0) lines.Add($"Глав: {entry.ComicChapterCount}");
            lines.Add($"Страниц: {entry.Pages}");
            if (!string.IsNullOrWhiteSpace(entry.ComicLastChapter))
                lines.Add("Последняя скачанная глава — " + entry.ComicLastChapter);
        }
        else
            lines.Add($"Страниц или частей: {entry.Pages}");
        DownloadInfo.Text = string.Join(Environment.NewLine, lines);
        Files.ItemsSource = download.Files;
        Files.SelectedIndex = download.Files.Length == 0 ? -1 : 0;
        UpdateFileActions();
    }

    private void OnChangeReadingStatus(object sender, SelectionChangedEventArgs e)
    {
        if (_changingSelection || _libraryChanged is null || Titles.SelectedItem is not LibraryBook book ||
            ReadingStatus.SelectedItem is not ReadingChoice { Value: { } status } || book.Status == status) return;
        book.SetStatus(status);
        _libraryChanged();
        if (StatusFilter.SelectedIndex != 0) RefreshTitles();
    }

    private void UpdateFileActions()
    {
        OpenButton.IsEnabled = FolderButton.IsEnabled = SelectedPath is not null;
        ReadButton.Visibility = _openComicReaderAsync is not null && Titles.SelectedItem is LibraryBook { IsComic: true }
            ? Visibility.Visible : Visibility.Collapsed;
        ReadButton.IsEnabled = !_openingReader && FindReaderPath() is not null;
        ReaderMessage.Text = "";
    }

    private string? FindReaderPath()
    {
        if (Downloads.SelectedItem is not LibraryDownload download) return null;
        string? selected = SelectedPath;
        if (IsCbz(selected)) return selected;
        var archives = download.Files.Where(file => IsCbz(file.Path)).ToArray();
        if (archives.Length == 1) return archives[0].Path;
        string? paired = Path.ChangeExtension(selected, ".cbz");
        return archives.FirstOrDefault(archive => archive.Path.Equals(paired, StringComparison.OrdinalIgnoreCase))?.Path;
    }

    private async void OnReadComic(object sender, RoutedEventArgs e)
    {
        if (_openingReader || _openComicReaderAsync is null || FindReaderPath() is not { } path) return;
        _openingReader = true;
        ReadButton.IsEnabled = false;
        try
        {
            if (!await Task.Run(() => File.Exists(path)))
            {
                ReaderMessage.Text = "Файл CBZ отсутствует или недоступен.";
                return;
            }
            if (!_closed) await _openComicReaderAsync(path);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ReaderMessage.Text = "Не удалось открыть комикс. " + error.Message;
        }
        finally
        {
            _openingReader = false;
            ReadButton.IsEnabled = FindReaderPath() is not null;
        }
    }

    private void OnCoverLoaded(object sender, RoutedEventArgs e) => RequestCover(sender);
    private void OnCoverDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => RequestCover(sender);

    private void RequestCover(object sender)
    {
        if (!_closed && sender is Image { DataContext: LibraryBook { IsComic: true, CoverRequested: false } book })
        {
            book.CoverRequested = true;
            _ = LoadCoverAsync(book, _coverStop.Token);
        }
    }

    private async Task LoadCoverAsync(LibraryBook book, CancellationToken token)
    {
        try
        {
            await _coverSlot.WaitAsync(token);
            try
            {
                var cover = await Task.Run(() => ReadCoverAsync(book.Archives, token), token);
                if (!token.IsCancellationRequested) book.SetCover(cover);
            }
            finally { _coverSlot.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task<BitmapSource?> ReadCoverAsync(IEnumerable<string> archives, CancellationToken token)
    {
        foreach (string path in archives)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var archive = await CbzArchive.OpenAsync(path, token).ConfigureAwait(false);
                using var bytes = new MemoryStream();
                var info = await archive.CopyPageAsync(archive.Pages[0], bytes, token).ConfigureAwait(false);
                bytes.Position = 0;
                token.ThrowIfCancellationRequested();
                return ComicBitmapDecoder.DecodeCover(bytes, info);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                NotSupportedException or ArgumentException) { }
        }
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _coverStop.Cancel();
        _coverStop.Dispose();
        base.OnClosed(e);
    }

    private static LibraryBook[] GroupDownloads(IEnumerable<HistoryEntry> history)
    {
        var groups = new Dictionary<string, List<HistoryEntry>>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<List<HistoryEntry>>();
        foreach (var entry in history.OrderByDescending(entry => entry.CompletedAt))
        {
            string? key = ComicWorkKey(entry);
            if (key is null)
            {
                rows.Add([entry]);
                continue;
            }
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
                rows.Add(group);
            }
            group.Add(entry);
        }
        return rows.Select(entries => new LibraryBook(entries)).ToArray();
    }

    private static string? ComicWorkKey(HistoryEntry entry)
    {
        if (!IsComic(entry) || !Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile) return "file:" + uri.LocalPath;
        if (uri.Scheme is not ("http" or "https")) return null;
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if ((uri.Host is "mangalib.me" or "www.mangalib.me") && (path.Length is 2 or 3) && path[^2] == "manga")
        {
            string slug = path[^1];
            int delimiter = slug.IndexOf("--", StringComparison.Ordinal);
            string key = delimiter > 0 && slug[..delimiter].All(char.IsAsciiDigit) ? slug[..delimiter] : slug;
            return "mangalib:" + key;
        }
        if ((uri.Host is "com-x.life" or "www.com-x.life") && path.Length == 3 && path[0] == "reader")
            return "com-x:" + path[1];
        return null;
    }

    private static bool IsCbz(string? path) =>
        string.Equals(Path.GetExtension(path), ".cbz", StringComparison.OrdinalIgnoreCase);

    private static bool IsComic(HistoryEntry entry) => entry.IsComic || entry.Files.Any(IsCbz);

    private sealed record ReadingChoice(string Label, ComicReadingStatus? Value);

    private sealed record LibraryFile(string Path)
    {
        public string Label => System.IO.Path.GetFileName(Path);
    }

    private sealed class LibraryDownload(HistoryEntry entry)
    {
        public HistoryEntry Entry { get; } = entry;
        public string Label => $"{Entry.LocalDate} · {Entry.Title}";
        public LibraryFile[] Files { get; } = entry.Files.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => new LibraryFile(path)).ToArray();
    }

    private sealed class LibraryBook : INotifyPropertyChanged
    {
        public LibraryBook(IReadOnlyList<HistoryEntry> entries)
        {
            Downloads = entries.Select(entry => new LibraryDownload(entry)).ToArray();
            var latest = entries[0];
            IsComic = HistoryWindow.IsComic(latest);
            Title = entries.Select(entry => entry.ComicTitle).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
                ?? latest.Title ?? latest.Url ?? "Без названия";
            Source = Uri.TryCreate(latest.Url, UriKind.Absolute, out var uri)
                ? uri.IsFile ? "Локальный архив" : uri.Host
                : latest.Url ?? "";
            LastChapter = latest.ComicLastChapter ?? "—";
            Status = entries.Select(entry => entry.ReadingStatus).FirstOrDefault(status =>
                status is ComicReadingStatus.Reading or ComicReadingStatus.Read);
            Archives = Downloads.SelectMany(download => download.Files).Select(file => file.Path)
                .Where(IsCbz).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public string Title { get; }
        public string Source { get; }
        public string LastChapter { get; }
        public bool IsComic { get; }
        public ComicReadingStatus Status { get; private set; }
        public string StatusLabel => IsComic ? ReadingChoices.First(choice => choice.Value == Status).Label : "—";
        public IReadOnlyList<LibraryDownload> Downloads { get; }
        public string[] Archives { get; }
        public bool CoverRequested { get; set; }
        public BitmapSource? Cover { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Downloads.Any(download => $"{download.Entry.Title} {download.Entry.Url}".Contains(query, StringComparison.OrdinalIgnoreCase));

        public void SetStatus(ComicReadingStatus status)
        {
            foreach (var download in Downloads) download.Entry.ReadingStatus = status;
            Status = status;
            PropertyChanged?.Invoke(this, new(nameof(StatusLabel)));
        }

        public void SetCover(BitmapSource? image)
        {
            Cover = image;
            PropertyChanged?.Invoke(this, new(nameof(Cover)));
        }
    }
}
