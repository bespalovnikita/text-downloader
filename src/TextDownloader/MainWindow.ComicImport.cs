using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using TextDownloader.Core;

namespace TextDownloader;

public partial class MainWindow
{
    public bool CanImportComicArchive => CanReceiveInput && CanEditSettings && _store.CanWrite && !_saveFailed;

    private async void OnImportComicArchive(object sender, RoutedEventArgs e)
    {
        await Ready;
        if (!CanImportComicArchive) return;
        var picker = new OpenFileDialog
        {
            Title = "Преобразовать CBZ в EPUB",
            Filter = "Архивы комиксов (*.cbz)|*.cbz",
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == true)
            await ImportComicArchivesAsync(picker.FileNames);
    }

    internal async Task ImportComicArchivesAsync(IEnumerable<string> paths)
    {
        await Ready;
        string[] archives = paths.Where(IsComicArchive).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (archives.Length == 0) return;
        if (!CanImportComicArchive)
        {
            if (IsBusy && !_closing)
                CurrentStatus = "Дождитесь завершения текущей операции, чтобы преобразовать CBZ.";
            return;
        }
        string directory = OutputDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
        {
            CurrentStatus = "Укажите полный путь к папке книг.";
            return;
        }

        _stopReason = StopReason.None;
        _sessionStop?.Dispose();
        _sessionStop = new CancellationTokenSource();
        IsBusy = true;
        _sessionTask = RunComicImportAsync(archives, directory, _sessionStop.Token);
        await _sessionTask;
        CurrentUpdateWindow?.RefreshInstallEligibility();
    }

    private async Task RunComicImportAsync(string[] archives, string directory, CancellationToken token)
    {
        int completed = 0, failed = 0;
        string? activeArchive = null;
        string? failure = null;
        try
        {
            foreach (string archive in archives)
            {
                if (token.IsCancellationRequested) break;
                string fileName = Path.GetFileName(archive);
                activeArchive = archive;
                CurrentStatus = "Читаем архив " + fileName;
                var progress = new Progress<DownloadProgress>(report =>
                {
                    if (activeArchive == archive && !token.IsCancellationRequested)
                        CurrentStatus = $"{fileName} · {report.Message}";
                });
                try
                {
                    var result = await CbzArchive.ConvertToEpubAsync(archive, directory, progress, token);
                    await AddImportedComicToHistoryAsync(archive, result.EpubPath, result.Title, result.PageCount, result.ChapterCount);
                    completed++;
                    Log("EPUB сохранён. " + result.EpubPath);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    failed++;
                    failure = error.Message;
                    Log($"{fileName} · {error.Message}", DownloadLogLevel.Error);
                    if (_saveFailed) break;
                }
                finally { activeArchive = null; }
            }
        }
        finally
        {
            string status = token.IsCancellationRequested ? "Преобразование CBZ остановлено." : "Преобразование CBZ завершено.";
            CurrentStatus = archives.Length == 1 && failure is not null
                ? "Не удалось преобразовать CBZ. " + failure
                : $"{status} Готово: {completed}. Ошибок: {failed}.";
            Log(CurrentStatus, failed > 0 ? DownloadLogLevel.Warning : DownloadLogLevel.Information);
            IsBusy = false;
            UpdateTray();
        }
    }
}
