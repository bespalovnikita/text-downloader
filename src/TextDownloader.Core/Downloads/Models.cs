using System.Text.Json.Serialization;

namespace TextDownloader.Core;

public enum BookFormat { Epub, Fb2, Both }

public enum ComicExportMode { SingleBook, ByVolume, ByChapter }

public sealed record StoryPage(Uri Url, int Number, string Title, string? Author,
    string Fragment, Uri? NextUrl, int? TotalPages)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SefanContents? Contents { get; init; }
}

public sealed record BookChapter(string Title, Uri SourceUrl, IReadOnlyList<string> Paragraphs);

public sealed record ComicPage(string FilePath, string MediaType, long Length, string Sha256);

public sealed record ComicChapter(string Title, Uri SourceUrl, IReadOnlyList<ComicPage> Pages)
{
    public string? Volume { get; init; }
    public string? Number { get; init; }
}

public sealed record ComicCatalog(string Title, IReadOnlyList<ComicCatalogChapter> Chapters)
{
    public IReadOnlyList<string>? DefaultChapterIds { get; init; }
}

public sealed record ComicCatalogChapter(string Id, string Title, string? Volume, string? Number,
    Uri SourceUrl, bool IsAvailable);

public sealed record BookDocument(string Title, string? Author, Uri SourceUrl,
    IReadOnlyList<string> Paragraphs, int PageCount)
{
    /// <summary>Ordered logical chapters; null represents a story without separate chapters.</summary>
    public IReadOnlyList<BookChapter>? Chapters { get; init; }
    public IReadOnlyList<ComicChapter>? ComicChapters { get; init; }
    public string? ComicTitle { get; init; }
}

public enum DownloadLogLevel { Detail, Information, Warning, Error }

public sealed record DownloadLogEvent(DownloadLogLevel Level, string Message);

public sealed record DownloadProgress(int CompletedPages, int? TotalPages, string Message)
{
    public DownloadCheckpoint? Checkpoint { get; init; }
    public DownloadLogLevel LogLevel { get; init; }
}

public sealed record DownloadCheckpoint(Uri AttemptStartUrl, Uri? LastSuccessfulPageUrl, Uri? PendingPageUrl);

public sealed record DownloadRecovery(DownloadCheckpoint? Checkpoint, Uri? ReplacementPageUrl)
{
    public IReadOnlyList<string>? ComicChapterIds { get; init; }
}

public sealed class AgeConfirmationRequiredException : Exception
{
    public AgeConfirmationRequiredException() : this("Sefan") { }

    public AgeConfirmationRequiredException(string source) : base($"{source} запросил подтверждение возраста. Если вам исполнилось 18 лет, включите подтверждение в настройках задания.") { }
}
