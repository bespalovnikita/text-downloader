using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace TextDownloader;

public partial class MainWindow
{
    private static bool IsComicArchive(string? path) =>
        string.Equals(Path.GetExtension(path), ".cbz", StringComparison.OrdinalIgnoreCase);

    private async void OnReadComic(object sender, RoutedEventArgs e) =>
        await OpenComicReaderAsync(SelectedItem?.Files.FirstOrDefault(IsComicArchive));

    private async Task OpenComicReaderAsync(string? path)
    {
        if (!IsComicArchive(path) || !await Task.Run(() => File.Exists(path)))
        {
            CurrentStatus = "Архив CBZ отсутствует или недоступен.";
            return;
        }

        if (_closing || IsUpdating) return;
        Window owner = OwnedWindows.OfType<HistoryWindow>().FirstOrDefault(window => window.IsVisible) as Window ?? this;
        new LocalComicReaderWindow(path!, ProfileDirectory) { Owner = owner }.Show();
    }

    private async Task AddImportedComicToHistoryAsync(string archive, string epub, string title, int pages, int chapters)
    {
        var entry = new HistoryEntry
        {
            Title = title,
            Url = new Uri(Path.GetFullPath(archive)).AbsoluteUri,
            CompletedAt = DateTimeOffset.UtcNow,
            Pages = pages,
            IsComic = true,
            ComicChapterCount = chapters,
            ComicTitle = title,
            Files = [epub, archive]
        };
        History.Insert(0, entry);
        try { await SaveOrThrowAsync(); }
        catch
        {
            History.Remove(entry);
            throw;
        }
    }
}
