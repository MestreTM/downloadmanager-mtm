using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Mdm.Core;

public sealed class BrowserDownload
{
    public string Url { get; set; } = "";
    public string? OriginalUrl { get; set; }
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    public string? FileName { get; set; }
    public long Size { get; set; } = -1;
    /// <summary>Qualidade escolhida no botão do vídeo (HLS).</summary>
    public string? VariantUrl { get; set; }
    /// <summary>Captura automática (e não um pedido explícito do usuário no navegador).</summary>
    public bool Auto { get; set; }
    public List<CookieRecord>? Cookies { get; set; }
}

public sealed class IpcRequest
{
    /// <summary>ping, show, download, batch</summary>
    public string Type { get; set; } = "";
    public BrowserDownload? Download { get; set; }
    public List<BrowserDownload>? Items { get; set; }
}

public sealed class IpcReply
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Version { get; set; }
    public bool Running { get; set; }
    public ExtensionConfig? Config { get; set; }
}

/// <summary>Preferências do programa que a extensão precisa conhecer.</summary>
public sealed class ExtensionConfig
{
    public bool Capture { get; set; } = true;
    public bool VideoPanel { get; set; } = true;
    public int MinSizeKB { get; set; }
    public List<string> Extensions { get; set; } = [];
    public List<string> ExcludedSites { get; set; } = [];

    public static ExtensionConfig From(Settings s) => new()
    {
        Capture = s.BrowserCapture, VideoPanel = s.BrowserVideoPanel, MinSizeKB = s.BrowserMinSizeKB, Extensions = s.CaptureExtensions, ExcludedSites = s.ExcludedSites,
    };
}

/// <summary>Canal local entre as instâncias, a ponte do navegador e o programa. Só aceita o mesmo usuário do Windows.</summary>
public static class Ipc
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxMessage = 32 * 1024 * 1024;

    public static string InstanceKey { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        WindowsIdentity.GetCurrent().User?.Value + "|" + AppPaths.DataDir.ToLowerInvariant())))[..16];

    private static string PipeName => "MDM." + InstanceKey;

    /// <summary>Mesmo formato do Native Messaging: 4 bytes de tamanho (little-endian) e JSON em UTF-8.</summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (await stream.ReadAtLeastAsync(header, 4, false, ct).ConfigureAwait(false) < 4) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessage) throw new InvalidDataException(T("Mensagem com tamanho inválido"));
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] data, CancellationToken ct = default)
    {
        var frame = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, data.Length);
        data.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task ServeAsync(Func<IpcRequest, IpcReply> handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                _ = HandleAsync(pipe, handler, ct);
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                if (ct.IsCancellationRequested) return;
                Log.Write("Canal local: " + ex.Message);
                await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream pipe, Func<IpcRequest, IpcReply> handler, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                if (await ReadFrameAsync(pipe, cts.Token).ConfigureAwait(false) is not { } data) return;
                IpcReply reply;
                try { reply = handler(JsonSerializer.Deserialize<IpcRequest>(data, Json) ?? new IpcRequest()); }
                catch (JsonException) { reply = new IpcReply { Error = T("Mensagem inválida") }; }
                await WriteFrameAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(reply, Json), cts.Token).ConfigureAwait(false);
                pipe.WaitForPipeDrain();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException) { Log.Write("Canal local: " + ex.Message); }
        }
    }

    /// <summary>Nulo quando o programa não está aberto.</summary>
    public static async Task<IpcReply?> SendAsync(byte[] message, int connectTimeoutMs)
    {
        await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var cts = new CancellationTokenSource(connectTimeoutMs + 15_000);
        try { await pipe.ConnectAsync(connectTimeoutMs, cts.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException) { return null; }
        await WriteFrameAsync(pipe, message, cts.Token).ConfigureAwait(false);
        return await ReadFrameAsync(pipe, cts.Token).ConfigureAwait(false) is { } reply ? JsonSerializer.Deserialize<IpcReply>(reply, Json) : null;
    }

    public static Task<IpcReply?> SendAsync(IpcRequest request, int connectTimeoutMs) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(request, Json), connectTimeoutMs);
}
