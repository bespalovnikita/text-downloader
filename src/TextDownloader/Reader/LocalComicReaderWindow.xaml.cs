using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TextDownloader.Core;

namespace TextDownloader;

internal sealed partial class LocalComicReaderWindow : Window
{
    private const double MarginWidth = 12;
    private const double PageGap = 8;
    private const double PreloadMargin = 180;
    private const double DefaultAspect = 1.55;

    private readonly string _path;
    private readonly ComicReadPositionStore _positions;
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _remember = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<int, Border> _visible = new();
    private readonly Dictionary<int, string> _errors = new();
    private CbzArchive? _archive;
    private Task _open = Task.CompletedTask;
    private Task _load = Task.CompletedTask;
    private Task _save = Task.CompletedTask;
    private CancellationTokenSource? _loading;
    private double[] _aspects = [];
    private double[] _offsets = [];
    private double _pageWidth;
    private double _zoom = 1;
    private int _loadingPage = -1;
    private bool _closed;
    private bool _layingOut;

    public LocalComicReaderWindow(string path, string profileDirectory)
    {
        _path = Path.GetFullPath(path);
        _positions = new ComicReadPositionStore(_path, profileDirectory);
        InitializeComponent();
        ComicTitle.Text = Path.GetFileNameWithoutExtension(_path);
        _refresh.Tick += (_, _) => RefreshViewport();
        _remember.Tick += (_, _) =>
        {
            _remember.Stop();
            QueuePositionSave();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _open = OpenAsync();
    }

    private async Task OpenAsync()
    {
        try
        {
            var (archive, position) = await Task.Run(async () =>
            {
                var previous = await _positions.ReadAsync(_stop.Token).ConfigureAwait(false);
                var book = await CbzArchive.OpenAsync(_path, _stop.Token).ConfigureAwait(false);
                return (book, previous);
            }, _stop.Token);
            if (_closed) { archive.Dispose(); return; }
            _archive = archive;
            _aspects = new double[archive.Pages.Count];
            Array.Fill(_aspects, DefaultAspect);
            _offsets = new double[_aspects.Length + 1];
            var anchor = new PagePosition(0, 0);
            if (position is not null)
            {
                for (int index = 0; index < archive.Pages.Count; index++)
                    if (archive.Pages[index].FullName == position.PageName)
                    {
                        anchor = new(index, position.Fraction);
                        break;
                    }
            }
            ComicTitle.Text = archive.Title;
            Title = archive.Title + " — Text Downloader";
            Zoom.IsEnabled = true;
            Reflow(anchor);
            ComicScroll.Focus();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!_closed) PageStatus.Text = "Не удалось открыть архив. " + error.Message;
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_archive is not null && !_layingOut && (e.WidthChanged || e.HeightChanged)) Reflow(CurrentPosition());
        ScheduleRefresh();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_archive is null || _layingOut) return;
        if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) Reflow(CurrentPosition());
        ScheduleRefresh();
        if (e.VerticalChange != 0)
        {
            _remember.Stop();
            _remember.Start();
        }
    }

    private void OnZoomChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_archive is null || Zoom.SelectedItem is not ComboBoxItem { Tag: string value } ||
            !double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double zoom)) return;
        _zoom = zoom;
        Reflow(CurrentPosition());
        ComicScroll.Focus();
    }

    private void Reflow(PagePosition anchor)
    {
        if (_archive is null || _aspects.Length == 0) return;
        _layingOut = true;
        try
        {
            double viewport = ComicScroll.ViewportWidth;
            if (!double.IsFinite(viewport) || viewport <= 0) viewport = Math.Max(1, ComicScroll.ActualWidth - 20);
            _pageWidth = Math.Max(1, (viewport - 2 * MarginWidth) * _zoom);
            PagesCanvas.Width = Math.Max(viewport, _pageWidth + 2 * MarginWidth);
            _offsets[0] = 0;
            for (int index = 0; index < _aspects.Length; index++)
                _offsets[index + 1] = _offsets[index] + GetPageHeight(index) + PageGap;
            // Leave enough space to position a short final page at the top of the viewport.
            PagesCanvas.Height = Math.Max(_offsets[^1], _offsets[^2] + ComicScroll.ViewportHeight);
            foreach (var (index, view) in _visible) LayoutPage(index, view);
            ComicScroll.UpdateLayout();
            ComicScroll.ScrollToVerticalOffset(_offsets[anchor.Index] + GetPageHeight(anchor.Index) * anchor.Fraction);
            ComicScroll.UpdateLayout();
        }
        finally { _layingOut = false; }
        ScheduleRefresh();
    }

    private double GetPageHeight(int index) => Math.Max(20, _pageWidth * _aspects[index]);

    private PagePosition CurrentPosition()
    {
        int index = PageAt(ComicScroll.VerticalOffset);
        return new(index, Math.Clamp((ComicScroll.VerticalOffset - _offsets[index]) / GetPageHeight(index), 0, 1));
    }

    private int PageAt(double offset)
    {
        int result = Array.BinarySearch(_offsets, offset + 0.25);
        return Math.Clamp(result >= 0 ? result : ~result - 1, 0, _aspects.Length - 1);
    }

    private void ScheduleRefresh()
    {
        if (!_closed && _archive is not null && !_refresh.IsEnabled) _refresh.Start();
    }

    private void RefreshViewport()
    {
        _refresh.Stop();
        if (_closed || _archive is null || _aspects.Length == 0) return;
        var (first, last) = VisibleRange();
        int center = CurrentPosition().Index;
        foreach (int index in _visible.Keys.Where(index => index < first || index > last).ToArray())
        {
            PagesCanvas.Children.Remove(_visible[index]);
            _visible.Remove(index);
        }
        for (int index = first; index <= last; index++)
        {
            if (_visible.ContainsKey(index)) continue;
            var page = new Border
            {
                Background = (Brush)FindResource("PanelBrush"),
                Child = PageHint(index, _errors.GetValueOrDefault(index) ?? "Загружаем страницу…")
            };
            PagesCanvas.Children.Add(page);
            _visible.Add(index, page);
            LayoutPage(index, page);
        }
        PreviousPage.IsEnabled = center > 0;
        NextPage.IsEnabled = center < _aspects.Length - 1;
        PageStatus.Text = $"Страница {center + 1} из {_aspects.Length}";
        if (!_load.IsCompleted)
        {
            if (_loadingPage < first || _loadingPage > last) _loading?.Cancel();
            return;
        }
        for (int index = Math.Clamp(center, first, last), distance = 0; distance <= last - first; distance++)
            if (TryLoad(index + distance, first, last) || distance != 0 && TryLoad(index - distance, first, last))
                break;
    }

    private (int First, int Last) VisibleRange()
    {
        double top = ComicScroll.VerticalOffset;
        return (PageAt(Math.Max(0, top - PreloadMargin)),
            PageAt(top + Math.Max(ComicScroll.ViewportHeight, 100) + PreloadMargin));
    }

    private bool TryLoad(int index, int first, int last)
    {
        if (index < first || index > last || _visible[index].Child is StackPanel || _errors.ContainsKey(index))
            return false;
        _loadingPage = index;
        _loading = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _load = LoadPageAsync(_archive!, index, _loading);
        return true;
    }

    private async Task LoadPageAsync(CbzArchive archive, int index, CancellationTokenSource request)
    {
        try
        {
            var page = archive.Pages[index];
            var (info, tiles) = await Task.Run(async () =>
            {
                using var buffer = new MemoryStream(checked((int)page.Length));
                var metadata = await archive.CopyPageAsync(page, buffer, request.Token).ConfigureAwait(false);
                buffer.Position = 0;
                return (metadata, ComicBitmapDecoder.DecodePage(buffer, metadata, 1600, request.Token));
            }, request.Token);
            if (_closed || request.IsCancellationRequested || !_visible.TryGetValue(index, out var view)) return;
            PagePosition anchor = CurrentPosition();
            _aspects[index] = (double)info.Height / info.Width;
            var stack = new StackPanel();
            foreach (var tile in tiles)
                stack.Children.Add(new Image { Source = tile, Stretch = Stretch.Fill });
            view.Child = stack;
            System.Windows.Automation.AutomationProperties.SetName(view, $"Страница {index + 1}");
            Reflow(anchor);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            NotSupportedException or DllNotFoundException or TypeInitializationException)
        {
            _errors[index] = "Не удалось показать страницу. " + error.Message;
            if (!_closed && _visible.TryGetValue(index, out var view))
                view.Child = PageHint(index, _errors[index]);
        }
        finally
        {
            _loading = null;
            _loadingPage = -1;
            request.Dispose();
            ScheduleRefresh();
        }
    }

    private TextBlock PageHint(int index, string message) => new()
    {
        Text = $"{index + 1}. {message}",
        Margin = new Thickness(12),
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)FindResource("MutedBrush"),
        VerticalAlignment = VerticalAlignment.Top
    };

    private void LayoutPage(int index, Border page)
    {
        Canvas.SetLeft(page, (PagesCanvas.Width - _pageWidth) / 2);
        Canvas.SetTop(page, _offsets[index]);
        page.Width = _pageWidth;
        page.Height = GetPageHeight(index);
        if (page.Child is not StackPanel stack) return;
        var images = stack.Children.Cast<Image>().ToArray();
        double pixelHeight = images.Sum(image => ((BitmapSource)image.Source).PixelHeight);
        foreach (var image in images)
            image.Height = page.Height * ((BitmapSource)image.Source).PixelHeight / pixelHeight;
    }

    private void OnPreviousPage(object sender, RoutedEventArgs e) => MovePage(-1);
    private void OnNextPage(object sender, RoutedEventArgs e) => MovePage(1);

    private void MovePage(int delta)
    {
        if (_archive is null || _aspects.Length == 0) return;
        int index = Math.Clamp(CurrentPosition().Index + delta, 0, _aspects.Length - 1);
        ComicScroll.ScrollToVerticalOffset(_offsets[index]);
        ComicScroll.Focus();
    }

    private void OnReaderKeyDown(object sender, KeyEventArgs e)
    {
        if (_archive is null || Zoom.IsDropDownOpen || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Left: MovePage(-1); break;
            case Key.Right: MovePage(1); break;
            case Key.PageUp: ComicScroll.PageUp(); break;
            case Key.PageDown: ComicScroll.PageDown(); break;
            case Key.Home: ComicScroll.ScrollToHome(); break;
            case Key.End: ComicScroll.ScrollToEnd(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void QueuePositionSave()
    {
        if (_archive is null || _aspects.Length == 0) return;
        var current = CurrentPosition();
        var position = new ComicReadPosition(_archive.Pages[current.Index].FullName, current.Fraction);
        _save = SaveAfterAsync(_save, position);
    }

    private async Task SaveAfterAsync(Task previous, ComicReadPosition position)
    {
        await previous;
        try { await Task.Run(() => _positions.SaveAsync(position)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refresh.Stop();
        _remember.Stop();
        QueuePositionSave();
        _stop.Cancel();
        _visible.Clear();
        PagesCanvas.Children.Clear();
        _ = FinishAsync();
        base.OnClosed(e);
    }

    private async Task FinishAsync()
    {
        try { await Task.WhenAll(_open, _load, _save); }
        finally
        {
            _archive?.Dispose();
            _stop.Dispose();
        }
    }

    private readonly record struct PagePosition(int Index, double Fraction);
}
