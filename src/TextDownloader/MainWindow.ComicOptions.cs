using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TextDownloader.Core;

namespace TextDownloader;

public partial class MainWindow
{
    public bool SupportsComicOptions
    {
        get
        {
            if (SelectedItem is not { } item) return false;
            using IStorySource source = _sourceFactory(_settings.GetPageDelay(), null);
            return source is IComicStorySource comic && comic.CanListComicChapters(new Uri(item.Url));
        }
    }

    private async void OnComicOptions(object sender, RoutedEventArgs e)
    {
        if (!CanReceiveInput || !CanEditSettings || !_store.CanWrite || SelectedItem is not { } item) return;
        var url = new Uri(item.Url);
        TimeSpan delay = _settings.GetPageDelay();
        bool canReadInBrowser;
        using (IStorySource available = _sourceFactory(delay, null))
        {
            if (available is not IComicStorySource comic || !comic.CanListComicChapters(url)) return;
            canReadInBrowser = available.CanReadInBrowser(url);
        }
        var rule = RuleFor(url);
        bool confirmAdult = ConfirmAdult;
        var dialog = new ComicOptionsWindow(item.DisplayTitle, item.ComicChapterIds, item.ComicExportMode,
            canReadInBrowser, rule?.Method == SiteAuthorizationMethod.Browser,
            (owner, useBrowser, token) => ReadComicCatalogAsync(owner, url, delay, confirmAdult, rule, useBrowser, token))
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true || !Items.Contains(item) || !CanEditSettings) return;

        var chapters = dialog.ChapterIds;
        bool chaptersChanged = !SameComicSelection(item.ComicChapterIds, chapters);
        if (!chaptersChanged && item.ComicExportMode == dialog.ExportMode) return;
        item.ComicChapterIds = chapters;
        item.ComicExportMode = dialog.ExportMode;
        if (chaptersChanged)
        {
            item.CompletedPages = 0;
            item.TotalPages = null;
            item.Checkpoint = null;
            item.ReplacementPageUrl = null;
        }
        item.Message = "Параметры глав и файлов обновлены.";
        item.Status = QueueStatus.Queued;
        CurrentStatus = "Нажмите «Скачать очередь», чтобы применить параметры.";
        await SaveSafelyAsync();
    }

    private async Task<ComicCatalog> ReadComicCatalogAsync(Window owner, Uri url, TimeSpan delay,
        bool confirmAdult, SiteAuthorization? rule, bool useBrowser, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        ReadingBrowserWindow? browser = null;
        EventHandler closed = (_, _) => stop.Cancel();
        try
        {
            if (useBrowser)
            {
                browser = OpenReadingBrowser(owner, rule?.Method == SiteAuthorizationMethod.Browser ? rule : null);
                browser.Closed += closed;
            }
            return await Task.Run(async () =>
            {
                using IStorySource source = CreateSourceFor(delay, null, rule, browser);
                if (source is not IComicStorySource comic || !comic.CanListComicChapters(url))
                    throw new InvalidDataException("Список глав для этой ссылки недоступен.");
                return await comic.GetComicCatalogAsync(url, confirmAdult, stop.Token).ConfigureAwait(false);
            }, stop.Token);
        }
        finally
        {
            if (browser is not null)
            {
                browser.Closed -= closed;
                if (browser.IsVisible) browser.Close();
            }
        }
    }

    private static bool SameComicSelection(List<string>? previous, List<string>? current) =>
        previous is null || current is null
            ? previous is null && current is null
            : previous.Count == current.Count && previous.ToHashSet(StringComparer.Ordinal).SetEquals(current);
}
