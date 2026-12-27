using System.ComponentModel;
using System.Runtime.CompilerServices;
using FluxTube.Services;

namespace FluxTube.Models;

public sealed class DownloadItem : INotifyPropertyChanged
{
    public long Id { get; set; }
    public string Url { get; set; } = "";
    public string? VideoId { get; set; }
    public string Quality { get; set; } = "";
    public string? File { get; set; }
    public string? ThumbFile { get; set; }
    public long SizeBytes { get; set; }
    public double DurationS { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public string? Error { get; set; }
    /// <summary>A piece of the video only: start and end in seconds (-1 = the whole video).</summary>
    public double ClipFrom { get; set; } = -1;
    public double ClipTo { get; set; } = -1;
    public bool IsClip => ClipFrom >= 0 && ClipTo > ClipFrom;
    /// <summary>Sound only (the "audio" quality, or a file type that holds no picture).</summary>
    public bool IsAudioOnly => Quality == "audio" || (File is { } f && Path.GetExtension(f).ToLowerInvariant() is ".m4a" or ".opus" or ".mp3" or ".flac" or ".ogg" or ".wav" or ".aac" or ".mka");
    public string ClipText => IsClip ? $"{Fmt.Clock(ClipFrom)}–{Fmt.Clock(ClipTo)}" : "";

    private string _title = "";
    public string Title { get => _title; set => Set(ref _title, value); }

    private string _channel = "";
    public string Channel { get => _channel; set => Set(ref _channel, value); }

    private string _status = "queued";
    public string Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
            {
                On(nameof(StatusText));
                On(nameof(IsActive));
                On(nameof(IsDone));
                On(nameof(IsIndeterminate));
            }
        }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set
        {
            var wasZero = _progress <= 0;
            if (Set(ref _progress, value))
            {
                On(nameof(StatusText));
                if (wasZero != (_progress <= 0)) On(nameof(IsIndeterminate));
            }
        }
    }

    private string _speed = "";
    public string Speed { get => _speed; set { if (Set(ref _speed, value)) On(nameof(StatusText)); } }

    private bool _isPostProcessing;
    public bool IsPostProcessing
    {
        get => _isPostProcessing;
        set
        {
            if (Set(ref _isPostProcessing, value))
            {
                On(nameof(StatusText));
                On(nameof(IsIndeterminate));
            }
        }
    }

    private string _postProcessText = "";
    public string PostProcessText
    {
        get => _postProcessText;
        set { if (Set(ref _postProcessText, value)) On(nameof(StatusText)); }
    }

    public bool IsActive => Status is "queued" or "downloading";
    public bool IsDone => Status == "done";
    public bool IsIndeterminate => Status == "downloading" && (IsPostProcessing || Progress <= 0);

    public string Thumb => ThumbFile != null && System.IO.File.Exists(ThumbFile)
        ? new Uri(ThumbFile).AbsoluteUri
        : VideoId != null ? $"https://i.ytimg.com/vi/{VideoId}/mqdefault.jpg" : "https://i.ytimg.com/img/no_thumbnail.jpg";

    public string StatusText => Status switch
    {
        "queued" => L.T("В очереди", "Queued"),
        "downloading" => IsPostProcessing
            ? (!string.IsNullOrEmpty(PostProcessText) ? PostProcessText : L.T("Обработка файла…", "Processing file…"))
            : Progress <= 0 && string.IsNullOrEmpty(Speed)
                ? L.T("Подготовка…", "Preparing…")
                : string.IsNullOrEmpty(Speed)
                    ? $"{Progress:0.0}%"
                    : $"{Progress:0.0}% · {Speed}",
        "done" => IsClip
            ? $"{Fmt.Size(SizeBytes)} · {L.T("фрагмент", "clip")} {ClipText} · {Quality}"
            : $"{Fmt.Size(SizeBytes)} · {Fmt.Time(DurationS)} · {Quality}",
        "error" => L.T("Ошибка: ", "Error: ") + Error,
        "canceled" => L.T("Отменено", "Canceled"),
        _ => Status,
    };

    public void Refresh() { On(nameof(StatusText)); On(nameof(Thumb)); On(nameof(IsIndeterminate)); }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void On([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    private bool Set<T>(ref T f, T v, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(f, v)) return false;
        f = v; On(n); return true;
    }
}
