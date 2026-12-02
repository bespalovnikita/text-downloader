using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TextDownloader;

internal static class ComicReaderUiTests
{
    public static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        string archivePath = Path.Combine(root, "Тестовый комикс.cbz");
        string profile = Path.Combine(root, "profile");
        byte[] frame = Convert.FromBase64String("UklGRjoAAABXRUJQVlA4IC4AAACQAQCdASoBAAIAAUAmJaACdLoAA5gA/vW4f/wG6+LaZf/k2X/k2X/k2X/JOAAA");
        using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            for (int page = 1; page <= 3; page++)
            {
                using var output = zip.CreateEntry($"001/{page:D3}.webp").Open();
                output.Write(frame);
            }
        }

        var first = new LocalComicReaderWindow(archivePath, profile);
        try
        {
            first.Show();
            await UntilAsync(() => HasPixels(first), "The reader did not decode and display the WebP page.");
            var scroll = (ScrollViewer)first.FindName("ComicScroll");
            var canvas = (Canvas)first.FindName("PagesCanvas");
            if (canvas.Width > scroll.ViewportWidth + 1)
                throw new InvalidOperationException("The default reader zoom did not fit the archive to the viewport.");
            var next = (Button)first.FindName("NextPage");
            if (!next.IsEnabled) throw new InvalidOperationException("A multi-page CBZ did not offer navigation.");
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => CurrentPage(first) == "Страница 2 из 3", "The Next button did not advance to the second CBZ page.");

            var zoom = (ComboBox)first.FindName("Zoom");
            zoom.SelectedIndex = 2;
            await UntilAsync(() => canvas.Width > scroll.ViewportWidth + 1 && CurrentPage(first) == "Страница 2 из 3",
                "Zoom did not preserve the selected page.");
        }
        finally { first.Close(); }

        var positions = new ComicReadPositionStore(archivePath, profile);
        await UntilAsync(async () => (await positions.ReadAsync(CancellationToken.None))?.PageName == "001/002.webp",
            "The closed reader did not persist the last page.");
        var restored = new LocalComicReaderWindow(archivePath, profile);
        try
        {
            restored.Show();
            await UntilAsync(() => CurrentPage(restored) == "Страница 2 из 3" && HasPixels(restored),
                "The reopened reader did not restore and render the saved page.");
        }
        finally { restored.Close(); }
        Console.WriteLine("PASS: real WPF comic reader, native WebP decoding, navigation, zoom and position restoration");
    }

    private static string CurrentPage(Window window) => ((TextBlock)window.FindName("PageStatus")).Text;

    private static bool HasPixels(Window window) => ((Canvas)window.FindName("PagesCanvas")).Children.OfType<Border>()
        .Select(border => border.Child).OfType<StackPanel>().SelectMany(stack => stack.Children.OfType<Image>())
        .Any(image => image.Source is BitmapSource { PixelWidth: 1, PixelHeight: 2, IsFrozen: true });

    private static Task UntilAsync(Func<bool> check, string message) => UntilAsync(() => Task.FromResult(check()), message);

    private static async Task UntilAsync(Func<Task<bool>> check, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await check())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException(message);
            await Task.Delay(20);
        }
    }
}
