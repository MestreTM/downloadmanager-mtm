using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Mdm.Core;

public static partial class FileNames
{
    private static readonly Dictionary<string, string> MimeExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/zip"] = "zip", ["application/x-zip-compressed"] = "zip", ["application/x-rar-compressed"] = "rar", ["application/vnd.rar"] = "rar",
        ["application/x-7z-compressed"] = "7z", ["application/gzip"] = "gz", ["application/x-gzip"] = "gz", ["application/x-tar"] = "tar",
        ["application/pdf"] = "pdf", ["application/msword"] = "doc", ["application/epub+zip"] = "epub", ["text/csv"] = "csv",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = "docx",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = "xlsx",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = "pptx",
        ["application/x-msdownload"] = "exe", ["application/x-msi"] = "msi", ["application/vnd.android.package-archive"] = "apk",
        ["application/x-iso9660-image"] = "iso", ["application/json"] = "json", ["application/xml"] = "xml", ["text/plain"] = "txt", ["text/html"] = "html",
        ["audio/mpeg"] = "mp3", ["audio/mp4"] = "m4a", ["audio/x-m4a"] = "m4a", ["audio/ogg"] = "ogg", ["audio/wav"] = "wav", ["audio/flac"] = "flac", ["audio/aac"] = "aac", ["audio/webm"] = "weba",
        ["video/mp4"] = "mp4", ["video/webm"] = "webm", ["video/x-matroska"] = "mkv", ["video/quicktime"] = "mov", ["video/x-msvideo"] = "avi", ["video/x-flv"] = "flv", ["video/mpeg"] = "mpg", ["video/mp2t"] = "ts",
        ["image/jpeg"] = "jpg", ["image/png"] = "png", ["image/gif"] = "gif", ["image/webp"] = "webp", ["image/svg+xml"] = "svg", ["image/avif"] = "avif",
    };

    /// <summary>Extensões de páginas dinâmicas: não dizem nada sobre o tipo real do arquivo.</summary>
    private static readonly HashSet<string> PageExt = new(StringComparer.OrdinalIgnoreCase) { "php", "asp", "aspx", "jsp", "cgi", "do", "ashx", "html", "htm", "xhtml" };

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Devolve um nome seguro para o Windows; nunca contém caminho.</summary>
    public static string Sanitize(string? name)
    {
        name ??= "";
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            // Os controles bidirecionais (U+202A–E, U+2066–9) permitem disfarçar "exe" de "jpg".
            if (c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') continue;
            else sb.Append(invalid.Contains(c) ? '_' : c);
        name = Spaces().Replace(sb.ToString(), " ").Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = "download";
        if (Reserved().IsMatch(name)) name = "_" + name;
        if (name.Length > 180)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 15) ext = "";
            name = name[..(180 - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        return name;
    }

    public static string FromUrl(Uri uri)
    {
        var last = uri.AbsolutePath.TrimEnd('/');
        last = Uri.UnescapeDataString(last[(last.LastIndexOf('/') + 1)..]);
        return last.Length == 0 ? Sanitize(uri.Host) : Sanitize(last);
    }

    public static string FromResponse(Uri uri, HttpContentHeaders headers)
    {
        var mime = headers.ContentType?.MediaType;
        var fromHeader = FromDisposition(headers);
        if (fromHeader is not null) return EnsureExtension(Sanitize(fromHeader), mime, false);

        // Links do tipo ?file=arquivo.zip
        var name = FromUrl(uri);
        var ext = Path.GetExtension(name).TrimStart('.');
        if (ext.Length == 0 || PageExt.Contains(ext))
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
            {
                var value = Uri.UnescapeDataString(pair[(pair.IndexOf('=') + 1)..].Replace('+', ' '));
                var qext = Path.GetExtension(value).TrimStart('.');
                if (qext.Length is >= 2 and <= 5 && MimeExt.ContainsValue(qext.ToLowerInvariant())) return Sanitize(value);
            }
        return EnsureExtension(name, mime, true);
    }

    private static string EnsureExtension(string name, string? mime, bool replacePageExt)
    {
        if (mime is null || !MimeExt.TryGetValue(mime, out var wanted)) return name;
        var ext = Path.GetExtension(name).TrimStart('.');
        if (replacePageExt && PageExt.Contains(ext)) return wanted == "html" ? name : Path.GetFileNameWithoutExtension(name) + "." + wanted;
        // "arquivo.v1" ou "projeto-2.0": só confia na extensão se parecer uma extensão mesmo.
        var plausible = ext.Length is >= 1 and <= 11 && ext.All(char.IsAsciiLetterOrDigit) && ext.Any(char.IsAsciiLetter);
        return plausible ? name : name + "." + wanted;
    }

    internal static string? FromDisposition(HttpContentHeaders headers)
    {
        if (!headers.TryGetValues("Content-Disposition", out var values)) return null;
        var raw = string.Join(";", values);

        var ext = Regex.Match(raw, @"filename\*\s*=\s*([\w-]+)'[^']*'([^;]+)", RegexOptions.IgnoreCase);
        if (ext.Success)
        {
            try
            {
                var encoding = ext.Groups[1].Value.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : Encoding.UTF8;
                return encoding.GetString(PercentDecode(ext.Groups[2].Value.Trim().Trim('"')));
            }
            catch (FormatException) { }
        }

        var m = Regex.Match(raw, @"filename\s*=\s*(""(?:\\.|[^""\\])*""|[^;]+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var name = m.Groups[1].Value.Trim();
        if (name.StartsWith('"')) name = Regex.Replace(name.Trim('"'), @"\\(.)", "$1");
        if (name.StartsWith("=?")) // RFC 2047 (servidores antigos)
            if (ContentDispositionHeaderValue.TryParse(raw, out var parsed) && parsed.FileName is { } fn) name = fn.Trim('"');
        name = FixUtf8(name);
        if (Regex.IsMatch(name, "%[0-9a-fA-F]{2}")) name = Uri.UnescapeDataString(name);
        return name.Length == 0 ? null : name;
    }

    /// <summary>O HttpClient decodifica cabeçalhos como Latin-1; muitos servidores mandam UTF-8 puro.</summary>
    private static string FixUtf8(string s)
    {
        if (s.All(c => c < 0x80) || s.Any(c => c > 0xFF)) return s;
        try { return new UTF8Encoding(false, true).GetString(Encoding.Latin1.GetBytes(s)); }
        catch (DecoderFallbackException) { return s; }
    }

    private static byte[] PercentDecode(string s)
    {
        var bytes = new List<byte>(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (s[i] == '%' && i + 2 < s.Length) { bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; }
            else bytes.AddRange(Encoding.UTF8.GetBytes([s[i]]));
        return [.. bytes];
    }

    /// <summary>Verdadeiro quando se esperava um arquivo e o servidor devolveu uma página (login vencido, aviso etc.).</summary>
    public static bool IsUnexpectedPage(string expectedName, HttpContentHeaders headers)
    {
        if (headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")) return false;
        if (headers.Contains("Content-Disposition")) return false;
        var ext = Path.GetExtension(expectedName).TrimStart('.');
        return ext.Length > 0 && !PageExt.Contains(ext) && MimeExt.ContainsValue(ext.ToLowerInvariant());
    }

    public static string Unique(string folder, string name, Func<string, bool>? taken = null)
    {
        bool Exists(string n) => File.Exists(Path.Combine(folder, n)) || Directory.Exists(Path.Combine(folder, n)) || taken?.Invoke(Path.Combine(folder, n)) == true;
        if (!Exists(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) { ext = stem[^4..] + ext; stem = stem[..^4]; }
        for (var i = 1; ; i++)
            if (!Exists($"{stem} ({i}){ext}")) return $"{stem} ({i}){ext}";
    }
}

public static class Format
{
    public static string Size(long bytes)
    {
        if (bytes < 0) return "";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : v.ToString(v >= 100 ? "0.0" : "0.00") + " " + units[i];
    }

    public static string Speed(double bps) => bps < 1 ? "" : Size((long)bps) + "/s";

    public static string Time(TimeSpan? t) => t is not { } v ? ""
        : v.TotalHours >= 1 ? $"{(int)v.TotalHours} h {v.Minutes:00} min"
        : v.TotalMinutes >= 1 ? $"{v.Minutes} min {v.Seconds:00} s"
        : $"{Math.Max(0, v.Seconds)} s";
}
