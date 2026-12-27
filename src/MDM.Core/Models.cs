using System.Text.Json.Serialization;

namespace Mdm.Core;

public enum DownloadStatus { Queued, Connecting, Downloading, Finishing, Paused, Completed, Error }
public enum DownloadKind { Http, Ftp, Hls }

public sealed class Segment
{
    public long Start { get; set; }
    /// <summary>Fim exclusivo; -1 quando o tamanho é desconhecido.</summary>
    public long End { get; set; } = -1;
    public long Position { get; set; }
    [JsonIgnore] public bool Busy { get; set; }
    [JsonIgnore] public string State { get; set; } = "";
    [JsonIgnore] public long Remaining => End < 0 ? long.MaxValue : Math.Max(0, End - Position);
    [JsonIgnore] public bool Done => End >= 0 && Position >= End;
    public Segment Clone() => (Segment)MemberwiseClone();
}

public sealed class DownloadItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DownloadKind Kind { get; set; }
    public string Url { get; set; } = "";
    /// <summary>Endereço antes dos redirecionamentos do navegador; usado quando o link final expira.</summary>
    public string? OriginalUrl { get; set; }
    /// <summary>Playlist da qualidade escolhida (somente vídeo HLS).</summary>
    public string? VariantUrl { get; set; }
    /// <summary>Qualidade escolhida no navegador, antes de a lista principal ser consultada.</summary>
    public string? WantedVariant { get; set; }
    /// <summary>Playlist do áudio, quando o site o entrega separado da imagem.</summary>
    public string? AudioUrl { get; set; }
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    public string FileName { get; set; } = "download";
    /// <summary>O nome ainda é provisório e pode ser trocado pelo que o servidor informar.</summary>
    public bool AutoName { get; set; }
    public string Folder { get; set; } = "";
    public string? PartPath { get; set; }
    /// <summary>Já está todo em PartPath e só falta ir para a pasta final: uma nova tentativa não baixa de novo.</summary>
    public bool Downloaded { get; set; }
    public string Category { get; set; } = "Geral";
    public string? Description { get; set; }
    public long TotalBytes { get; set; } = -1;
    public bool Resumable { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public int Connections { get; set; }
    public int SpeedLimitKB { get; set; }
    public Guid? QueueId { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Paused;
    public string? Error { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime? LastTryAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int PartsDone { get; set; }
    public int PartsTotal { get; set; }
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }
    public string? CookiesProtected { get; set; }

    /// <summary>Cópia dos segmentos; a lista viva só é alterada pelo motor.</summary>
    public List<Segment> Segments
    {
        get { lock (SegLock) return LiveSegments.ConvertAll(s => s.Clone()); }
        set { lock (SegLock) LiveSegments = value; }
    }

    [JsonIgnore] internal List<Segment> LiveSegments = [];
    [JsonIgnore] internal readonly Lock SegLock = new();
    [JsonIgnore] internal readonly SpeedMeter Meter = new();
    [JsonIgnore] internal readonly SpeedLimiter Limiter = new();
    [JsonIgnore] internal long HlsBytes;
    /// <summary>Andamento da cópia para a pasta final, quando ela fica em outro disco.</summary>
    [JsonIgnore] public int? MovePercent { get; internal set; }

    [JsonIgnore] public string? Password { get => Secret.Unprotect(PasswordProtected); set => PasswordProtected = Secret.Protect(value); }
    [JsonIgnore]
    public List<CookieRecord>? Cookies
    {
        get => Secret.UnprotectJson<List<CookieRecord>>(CookiesProtected);
        set => CookiesProtected = value is { Count: > 0 } ? Secret.ProtectJson(value) : null;
    }

    [JsonIgnore] public string FullPath => Path.Combine(Folder, FileName);
    [JsonIgnore] public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Finishing;
    [JsonIgnore] public bool AuthRequired { get; set; }

    [JsonIgnore]
    public long DownloadedBytes
    {
        get
        {
            if (Status == DownloadStatus.Completed && TotalBytes >= 0) return TotalBytes;
            if (Kind == DownloadKind.Hls) return Interlocked.Read(ref HlsBytes);
            lock (SegLock)
            {
                long sum = 0;
                foreach (var s in LiveSegments) sum += s.Position - s.Start;
                return sum;
            }
        }
    }

    [JsonIgnore]
    public double Percent
    {
        get
        {
            if (Status == DownloadStatus.Completed) return 100;
            if (Kind == DownloadKind.Hls) return PartsTotal > 0 ? 100.0 * PartsDone / PartsTotal : 0;
            return TotalBytes > 0 ? Math.Min(100, 100.0 * DownloadedBytes / TotalBytes) : 0;
        }
    }

    [JsonIgnore] public double Speed => IsActive ? Meter.BytesPerSecond : 0;

    [JsonIgnore]
    public TimeSpan? Eta
    {
        get
        {
            var speed = Speed;
            if (Status != DownloadStatus.Downloading || speed < 1) return null;
            double left;
            if (Kind == DownloadKind.Hls)
            {
                if (PartsDone == 0) return null;
                left = (double)DownloadedBytes / PartsDone * (PartsTotal - PartsDone);
            }
            else if (TotalBytes > 0) left = TotalBytes - DownloadedBytes;
            else return null;
            return TimeSpan.FromSeconds(Math.Min(left / speed, 359_999));
        }
    }
}

public enum QueueEndAction { None, ExitApp, Sleep, Hibernate, Shutdown }

public sealed class DownloadQueue
{
    public static readonly Guid MainId = new("4d444d00-0000-0000-0000-000000000001");
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Nova fila";
    public int MaxConcurrent { get; set; } = 3;
    public bool ScheduleEnabled { get; set; }
    public TimeSpan StartAt { get; set; } = new(23, 0, 0);
    public bool StopEnabled { get; set; }
    public TimeSpan StopAt { get; set; } = new(7, 0, 0);
    public List<DayOfWeek> Days { get; set; } = [.. Enum.GetValues<DayOfWeek>()];
    public QueueEndAction EndAction { get; set; }
    public DateTime? LastStart { get; set; }
    public DateTime? LastStop { get; set; }
    [JsonIgnore] public bool Running { get; set; }
    /// <summary>Nome para mostrar: a fila que vem com o programa acompanha o idioma, até ser renomeada.</summary>
    [JsonIgnore] public string Display => Id == MainId && Name == "Fila principal" ? T(Name) : Name;
}

public sealed class Category
{
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public List<string> Extensions { get; set; } = [];

    private static readonly HashSet<string> BuiltIn = [N("Geral"), "Compactados", "Documentos", "Músicas", "Programas", "Vídeos"];
    /// <summary>As categorias que vêm com o programa acompanham o idioma; as criadas pelo usuário ficam como ele escreveu.</summary>
    public static string DisplayOf(string name) => BuiltIn.Contains(name) ? T(name) : name;
    [JsonIgnore] public string Display => DisplayOf(Name);
}

public enum ProxyMode { None, System, Manual }

/// <summary>Auto baixa e instala quando o programa está parado; Notify só avisa; Off não procura.</summary>
public enum UpdateMode { Auto, Notify, Off }

public sealed class Settings
{
    // Geral
    public bool StartWithWindows { get; set; } = true;
    public bool MonitorClipboard { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ShowInfoDialog { get; set; } = true;
    public bool ShowProgressDialog { get; set; } = true;
    public bool ShowCompleteDialog { get; set; } = true;
    public bool PlaySounds { get; set; } = true;
    public bool TrayHintShown { get; set; }
    public bool ExtensionWizardShown { get; set; }

    /// <summary>Código do idioma, ou "auto" para seguir o Windows.</summary>
    public string Language { get; set; } = Lang.Auto;

    // Atualizações
    public UpdateMode Updates { get; set; } = UpdateMode.Auto;
    /// <summary>Última versão cuja instalação foi iniciada.</summary>
    public string? UpdateTried { get; set; }
    public string? UpdateAnnounced { get; set; }
    /// <summary>Downloads e filas que estavam andando quando a atualização fechou o programa.</summary>
    public List<Guid>? ResumeAfterUpdate { get; set; }

    // Navegador
    public bool BrowserCapture { get; set; } = true;
    public bool BrowserVideoPanel { get; set; } = true;
    public int BrowserMinSizeKB { get; set; } = 200;
    public List<string> CaptureExtensions { get; set; } = [];
    public List<string> ExcludedSites { get; set; } = [];

    // Aparência
    public string Theme { get; set; } = "claro";
    /// <summary>Cor de destaque (#RRGGBB); vazio usa a do tema.</summary>
    public string? AccentColor { get; set; }

    // Pastas
    /// <summary>Onde os arquivos ficam enquanto baixam. Vazio: na própria pasta de destino.</summary>
    public string? TempFolder { get; set; }
    public List<Category> Categories { get; set; } = [];

    // Conexão
    public int Connections { get; set; } = 8;
    public int Retries { get; set; } = 10;
    public int TimeoutSeconds { get; set; } = 30;
    public int SpeedLimitKB { get; set; } = 1024;
    public bool SpeedLimitEnabled { get; set; }
    public string UserAgent { get; set; } = DefaultUserAgent;
    public ProxyMode Proxy { get; set; } = ProxyMode.System;
    public string? ProxyAddress { get; set; }
    public int ProxyPort { get; set; } = 8080;
    public string? ProxyUser { get; set; }
    public string? ProxyPasswordProtected { get; set; }
    [JsonIgnore] public string? ProxyPassword { get => Secret.Unprotect(ProxyPasswordProtected); set => ProxyPasswordProtected = Secret.Protect(value); }

    // Janela
    public Dictionary<string, double> ColumnWidths { get; set; } = [];
    public double WindowWidth { get; set; } = 1200;
    public double WindowHeight { get; set; } = 660;
    public bool WindowMaximized { get; set; }

    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) MDM/1.0";
    public const string General = "Geral";

    public void EnsureDefaults()
    {
        if (Categories.Count == 0)
        {
            var root = NativeMethods.DownloadsFolder();
            Category Make(string name, string? sub, string exts) => new()
            {
                Name = name,
                Folder = sub is null ? root : Path.Combine(root, sub),
                Extensions = [.. exts.Split(' ', StringSplitOptions.RemoveEmptyEntries)],
            };
            Categories =
            [
                Make(General, null, ""),
                Make(N("Compactados"), T("Compactados"), "zip rar 7z gz tgz bz2 xz tar zst cab arj lzh ace z iso img"),
                Make(N("Documentos"), T("Documentos"), "pdf doc docx odt rtf xls xlsx ods ppt pptx odp epub mobi csv"),
                Make(N("Músicas"), T("Músicas"), "mp3 wav wma flac ogg oga m4a aac opus mid aif aiff"),
                Make(N("Programas"), T("Programas"), "exe msi msix msixbundle appx appxbundle apk xapk jar deb rpm dmg pkg appimage"),
                Make(N("Vídeos"), T("Vídeos"), "mp4 mkv avi mov wmv flv webm mpg mpeg m4v 3gp ts m2ts ogv vob"),
            ];
        }
        if (Categories.All(c => c.Name != General))
            Categories.Insert(0, new Category { Name = General, Folder = NativeMethods.DownloadsFolder() });
        if (CaptureExtensions.Count == 0)
            CaptureExtensions = [.. Categories.SelectMany(c => c.Extensions).Append("bin").Append("torrent").Distinct()];
        Connections = Math.Clamp(Connections, 1, 32);
        Retries = Math.Clamp(Retries, 0, 100);
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 300);
    }

    public Category CategoryFor(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.');
        return (ext.Length > 0 ? Categories.FirstOrDefault(c => c.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) : null)
            ?? Categories.First(c => c.Name == General);
    }

    public string FolderFor(string category) => (Categories.FirstOrDefault(c => c.Name == category) ?? Categories.First(c => c.Name == General)).Folder;
}
