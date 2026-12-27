using System.Buffers.Binary;
using System.Text;

namespace Mdm.Core;

/// <summary>Um trecho já baixado. Group muda a cada EXT-X-DISCONTINUITY, quando os relógios do vídeo recomeçam.</summary>
internal sealed record MuxPart(string File, int Group, double Duration);

internal struct MuxSample
{
    public long Offset;
    public int Size;
    public uint Duration;
    public int Cts;
    public bool Sync;
}

/// <summary>Amostras contíguas de um arquivo, começando no instante Start (na escala da faixa).</summary>
internal sealed class MuxRun
{
    public required string File;
    public int Group;
    public long Start;
    public int Entry = 1;
    public readonly List<MuxSample> Samples = [];
}

internal sealed class MuxTrack
{
    public required string Handler;
    public uint Timescale;
    public uint Width, Height; // 16.16
    public byte[]? Matrix;
    public ushort Language = 0x55C4; // "und"
    /// <summary>Descrições de codec (conteúdo do stsd), copiadas como vieram.</summary>
    public readonly List<byte[]> Entries = [];
    public long EditMedia;
    public readonly List<MuxRun> Runs = [];
}

/// <summary>
/// Junta vídeo e áudio de listas HLS separadas em um MP4 comum (índice no início, faixas intercaladas).
/// Nada é recodificado: as amostras são copiadas byte a byte.
/// </summary>
internal static class Mp4Muxer
{
    private const uint MovieScale = 1000;

    internal static DownloadException Unsupported(string what) => new(F("Não foi possível juntar áudio e imagem deste vídeo ({0})", what));

    public static long Mux(string output, List<MuxPart> video, List<MuxPart> audio, string tempDir, CancellationToken ct, long wideFrom = uint.MaxValue - 256L * 1024 * 1024)
    {
        try
        {
            var tracks = new[] { Read(video, "vide", tempDir, ct), Read(audio, "soun", tempDir, ct) };
            return Write(output, tracks, video, wideFrom, ct);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or EndOfStreamException)
        {
            throw new DownloadException(T("Não foi possível juntar áudio e imagem deste vídeo (dados inválidos)"), ex);
        }
    }

    private static MuxTrack Read(List<MuxPart> parts, string handler, string tempDir, CancellationToken ct)
    {
        var head = new byte[4];
        using (var fs = File.OpenRead(parts[0].File)) fs.ReadAtLeast(head, 4, false);
        var track = head[0] == 0x47 || head.AsSpan(0, 3).SequenceEqual("ID3"u8) || (head[0] == 0xFF && (head[1] & 0xF6) == 0xF0)
            ? TsReader.Read(parts, handler, Path.Combine(tempDir, handler + ".es"), ct)
            : Fmp4Reader.Read(parts, handler, ct);
        track.Runs.RemoveAll(r => r.Samples.Count == 0);
        if (track.Runs.Count == 0) throw Unsupported(handler == "vide" ? T("sem imagem") : T("sem áudio"));
        return track;
    }

    // ---------- Linha do tempo ----------

    /// <summary>Alinha as faixas pelo relógio comum e devolve o instante (na escala da faixa) da primeira amostra de cada uma.</summary>
    private static long[] Align(MuxTrack[] tracks, List<MuxPart> video)
    {
        double FirstShown(MuxTrack t, int group)
        {
            var run = t.Runs.Find(r => r.Group == group);
            if (run is null) return double.MaxValue;
            var shown = run.Start + run.Samples.Take(32).Min(s => s.Cts) - t.EditMedia;
            // Amostras de aquecimento do áudio ficam antes do zero e não são tocadas.
            if (t.EditMedia > 0 && run.Start < t.EditMedia) shown = Math.Max(shown, 0);
            return (double)shown / t.Timescale;
        }

        var shift = new Dictionary<int, double>();
        foreach (var g in tracks.SelectMany(t => t.Runs).Select(r => r.Group).Distinct())
            shift[g] = video.Where(p => p.Group < g).Sum(p => p.Duration) - tracks.Min(t => FirstShown(t, g));

        var first = new long[tracks.Length];
        for (var n = 0; n < tracks.Length; n++)
        {
            var t = tracks[n];
            // Deslocamentos negativos viram positivos (ctts versão 0) e a diferença vai para o início da faixa.
            var lift = Math.Max(0, -(long)t.Runs.Min(r => r.Samples.Min(s => s.Cts)));
            long now = 0;
            for (var i = 0; i < t.Runs.Count; i++)
            {
                var run = t.Runs[i];
                var wanted = run.Start - t.EditMedia - lift + (long)Math.Round(shift[run.Group] * t.Timescale);
                if (i == 0) first[n] = now = wanted;
                else if (wanted != now)
                {
                    // Buraco ou sobreposição entre trechos: a última amostra anterior absorve, mantendo a sincronia.
                    var last = t.Runs[i - 1].Samples[^1];
                    var duration = (uint)Math.Clamp(last.Duration + (wanted - now), 1, int.MaxValue);
                    now += duration - (long)last.Duration;
                    last.Duration = duration;
                    t.Runs[i - 1].Samples[^1] = last;
                }
                for (var k = 0; k < run.Samples.Count; k++)
                {
                    var s = run.Samples[k];
                    now += s.Duration;
                    if (lift == 0) continue;
                    s.Cts += (int)lift;
                    run.Samples[k] = s;
                }
            }
        }
        return first;
    }

    // ---------- Gravação ----------

    private sealed record Chunk(int Track, MuxRun Run, int From, int Count, long Bytes, double Time)
    {
        public long Target;
    }

    private static long Write(string output, MuxTrack[] tracks, List<MuxPart> video, long wideFrom, CancellationToken ct)
    {
        var first = Align(tracks, video);

        // Blocos de até 1 s, em ordem de tempo, para áudio e imagem ficarem próximos no arquivo.
        var chunks = new List<Chunk>();
        for (var n = 0; n < tracks.Length; n++)
        {
            var now = first[n];
            foreach (var run in tracks[n].Runs)
                for (var from = 0; from < run.Samples.Count;)
                {
                    long bytes = 0, length = 0;
                    var to = from;
                    for (; to < run.Samples.Count && (to == from || length < tracks[n].Timescale); to++)
                    {
                        if (to > from && run.Samples[to].Offset != run.Samples[to - 1].Offset + run.Samples[to - 1].Size) break;
                        bytes += run.Samples[to].Size;
                        length += run.Samples[to].Duration;
                    }
                    chunks.Add(new(n, run, from, to - from, bytes, (double)now / tracks[n].Timescale));
                    now += length;
                    from = to;
                }
        }
        chunks = [.. chunks.OrderBy(c => c.Time).ThenBy(c => c.Track)];

        var data = chunks.Sum(c => c.Bytes);
        var ftyp = Box("ftyp", "isom"u8.ToArray(), U32(512), "isomiso2avc1mp41"u8.ToArray());
        var wide = data > wideFrom;
        // O tamanho do índice não depende dos endereços: monta uma vez para medir e outra com os valores certos.
        long position = ftyp.Length + Moov(tracks, chunks, first, wide).Length + (wide ? 16 : 8);
        foreach (var c in chunks) { c.Target = position; position += c.Bytes; }

        using var file = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        file.Write(ftyp);
        file.Write(Moov(tracks, chunks, first, wide));
        file.Write(wide ? [.. U32(1), .. "mdat"u8, .. U64((ulong)data + 16)] : [.. U32((uint)data + 8), .. "mdat"u8]);

        var inputs = new FileStream?[tracks.Length];
        try
        {
            var buffer = new byte[1 << 20];
            foreach (var c in chunks)
            {
                ct.ThrowIfCancellationRequested();
                var input = inputs[c.Track];
                if (input?.Name != Path.GetFullPath(c.Run.File))
                {
                    input?.Dispose();
                    inputs[c.Track] = input = new FileStream(c.Run.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                }
                input!.Position = c.Run.Samples[c.From].Offset;
                for (var left = c.Bytes; left > 0;)
                {
                    var n = (int)Math.Min(left, buffer.Length);
                    input.ReadExactly(buffer, 0, n);
                    file.Write(buffer, 0, n);
                    left -= n;
                }
            }
        }
        finally { foreach (var i in inputs) i?.Dispose(); }
        return file.Length;
    }

    private static byte[] Moov(MuxTrack[] tracks, List<Chunk> chunks, long[] first, bool wide)
    {
        var identity = new byte[36];
        BinaryPrimitives.WriteInt32BigEndian(identity, 0x10000);
        BinaryPrimitives.WriteInt32BigEndian(identity.AsSpan(16), 0x10000);
        BinaryPrimitives.WriteInt32BigEndian(identity.AsSpan(32), 0x40000000);

        uint movie = 0;
        var traks = new List<byte[]>();
        for (var n = 0; n < tracks.Length; n++)
        {
            var t = tracks[n];
            var mine = chunks.FindAll(c => c.Track == n);
            var samples = t.Runs.SelectMany(r => r.Samples).ToList();
            var media = samples.Sum(s => (long)s.Duration);
            var delay = Math.Max(0, first[n]);
            var skip = Math.Max(0, -first[n]);
            var delayMs = (uint)Math.Round((double)delay * MovieScale / t.Timescale);
            var lengthMs = (uint)Math.Round((double)Math.Max(0, media - skip) * MovieScale / t.Timescale);
            movie = Math.Max(movie, delayMs + lengthMs);
            var sound = t.Handler == "soun";

            var tkhd = Full("tkhd", 0, 3, new byte[8], U32((uint)n + 1), new byte[4], U32(delayMs + lengthMs), new byte[12], U16(sound ? 0x100 : 0), new byte[2], t.Matrix ?? identity, U32(t.Width), U32(t.Height));
            var edits = new List<byte[]>();
            if (delayMs > 0) edits.Add([.. U32(delayMs), .. U32(uint.MaxValue), .. U32(0x10000)]);
            edits.Add([.. U32(lengthMs), .. U32((uint)skip), .. U32(0x10000)]);
            var edts = Box("edts", Full("elst", 0, 0, [U32((uint)edits.Count), .. edits]));

            var mdhd = Full("mdhd", 1, 0, new byte[16], U32(t.Timescale), U64((ulong)media), U16(t.Language), new byte[2]);
            var hdlr = Full("hdlr", 0, 0, new byte[4], Encoding.ASCII.GetBytes(t.Handler), new byte[12], Encoding.ASCII.GetBytes(sound ? "SoundHandler\0" : "VideoHandler\0"));
            var header = sound ? Full("smhd", 0, 0, new byte[4]) : Full("vmhd", 0, 1, new byte[8]);
            var dinf = Box("dinf", Full("dref", 0, 0, U32(1), Full("url ", 0, 1)));

            var stbl = new List<byte[]>
            {
                Full("stsd", 0, 0, [U32((uint)t.Entries.Count), .. t.Entries]),
                RunLength("stts", samples.Select(s => s.Duration)),
            };
            if (samples.Any(s => s.Cts != 0)) stbl.Add(RunLength("ctts", samples.Select(s => (uint)s.Cts)));
            if (!sound && samples.Any(s => !s.Sync))
                stbl.Add(Table("stss", samples.Select((s, i) => (s.Sync, Number: (uint)i + 1)).Where(x => x.Sync).Select(x => x.Number).ToList(), 1));

            var stsc = new List<uint>();
            for (var i = 0; i < mine.Count; i++)
                if (i == 0 || mine[i].Count != mine[i - 1].Count || mine[i].Run.Entry != mine[i - 1].Run.Entry)
                    stsc.AddRange([(uint)i + 1, (uint)mine[i].Count, (uint)mine[i].Run.Entry]);
            stbl.Add(Table("stsc", stsc, 3));
            stbl.Add(Full("stsz", 0, 0, U32(0), U32((uint)samples.Count), Pack(samples.Select(s => (uint)s.Size).ToList())));
            stbl.Add(wide
                ? Full("co64", 0, 0, [U32((uint)mine.Count), .. mine.Select(c => U64((ulong)c.Target))])
                : Table("stco", mine.Select(c => (uint)c.Target).ToList(), 1));

            traks.Add(Box("trak", tkhd, edts, Box("mdia", mdhd, hdlr, Box("minf", header, dinf, Box("stbl", [.. stbl])))));
        }
        var mvhd = Full("mvhd", 0, 0, new byte[8], U32(MovieScale), U32(movie), U32(0x10000), U16(0x100), new byte[10], identity, new byte[24], U32((uint)tracks.Length + 1));
        return Box("moov", [mvhd, .. traks]);
    }

    private static byte[] RunLength(string type, IEnumerable<uint> values)
    {
        var pairs = new List<uint>();
        foreach (var v in values)
            if (pairs.Count > 0 && pairs[^1] == v) pairs[^2]++;
            else { pairs.Add(1); pairs.Add(v); }
        return Table(type, pairs, 2);
    }

    private static byte[] Table(string type, List<uint> values, int columns) => Full(type, 0, 0, U32((uint)(values.Count / columns)), Pack(values));

    private static byte[] Pack(List<uint> values)
    {
        var b = new byte[values.Count * 4];
        for (var i = 0; i < values.Count; i++) BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(i * 4), values[i]);
        return b;
    }

    internal static byte[] U16(int v) => [(byte)(v >> 8), (byte)v];
    internal static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    internal static byte[] U64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); return b; }

    internal static byte[] Box(string type, params byte[][] content)
    {
        var result = new byte[8 + content.Sum(c => c.Length)];
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        Encoding.ASCII.GetBytes(type, result.AsSpan(4));
        var at = 8;
        foreach (var c in content) { c.CopyTo(result, at); at += c.Length; }
        return result;
    }

    internal static byte[] Full(string type, byte version, uint flags, params byte[][] content) => Box(type, [U32((uint)version << 24 | flags), .. content]);
}

/// <summary>Lê MP4 fragmentado (fMP4/CMAF): um cabeçalho e uma série de pares moof + mdat.</summary>
internal static class Fmp4Reader
{
    private readonly record struct Atom(string Type, int Header, int Start, int End);

    private static uint U(byte[] d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));
    private static long L(byte[] d, int at) => BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(at));

    private static List<Atom> Children(byte[] d, int from, int to)
    {
        var list = new List<Atom>();
        while (from + 8 <= to)
        {
            long size = U(d, from);
            var start = from + 8;
            if (size == 1) { size = L(d, from + 8); start += 8; }
            else if (size == 0) size = to - from;
            if (size < start - from || from + size > to) break;
            list.Add(new(Encoding.ASCII.GetString(d, from + 4, 4), from, start, (int)(from + size)));
            from += (int)size;
        }
        return list;
    }

    private static Atom? Child(byte[] d, Atom parent, params string[] path)
    {
        Atom? at = parent;
        foreach (var name in path)
        {
            if (at is not { } a) return null;
            at = Children(d, a.Start, a.End).Select(x => (Atom?)x).FirstOrDefault(x => x!.Value.Type == name);
        }
        return at;
    }

    private sealed class State
    {
        public MuxTrack? Track;
        public uint Id, Duration, Size, Flags;
        /// <summary>Descrição de codec no arquivo de origem → posição na faixa final.</summary>
        public List<int> EntryMap = [];
        public long Next;
    }

    public static MuxTrack Read(List<MuxPart> parts, string handler, CancellationToken ct)
    {
        var state = new State();
        var header = new byte[16];
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            using var file = new FileStream(part.File, FileMode.Open, FileAccess.Read, FileShare.Read);
            for (long at = 0; at + 8 <= file.Length;)
            {
                file.Position = at;
                var got = file.ReadAtLeast(header, 16, false);
                long size = U(header, 0);
                if (size == 1 && got >= 16) size = L(header, 8);
                else if (size == 0) size = file.Length - at;
                if (size < 8 || at + size > file.Length) throw Mp4Muxer.Unsupported(T("trecho incompleto"));
                var type = Encoding.ASCII.GetString(header, 4, 4);
                if (type is "moov" or "moof")
                {
                    if (size > 64 * 1024 * 1024) throw Mp4Muxer.Unsupported(T("cabeçalho grande demais"));
                    var data = new byte[size];
                    file.Position = at;
                    file.ReadExactly(data);
                    var root = Children(data, 0, data.Length)[0];
                    if (type == "moov") Header(state, data, root, handler);
                    else Fragment(state, data, root, part, at, file.Length);
                }
                at += size;
            }
        }
        return state.Track ?? throw Mp4Muxer.Unsupported(T("formato desconhecido"));
    }

    private static void Header(State state, byte[] d, Atom moov, string handler)
    {
        foreach (var trak in Children(d, moov.Start, moov.End).Where(a => a.Type == "trak"))
        {
            if (Child(d, trak, "mdia", "hdlr") is not { } hdlr || Encoding.ASCII.GetString(d, hdlr.Start + 8, 4) != handler) continue;
            if (Child(d, trak, "tkhd") is not { } tkhd || Child(d, trak, "mdia", "mdhd") is not { } mdhd || Child(d, trak, "mdia", "minf", "stbl", "stsd") is not { } stsd) break;

            var scale = U(d, mdhd.Start + (d[mdhd.Start] == 1 ? 20 : 12));
            state.Id = U(d, tkhd.Start + (d[tkhd.Start] == 1 ? 20 : 12));
            if (scale == 0 || (state.Track is not null && state.Track.Timescale != scale)) throw Mp4Muxer.Unsupported(T("relógio varia entre os trechos"));

            if (state.Track is null)
            {
                var tail = tkhd.Start + (d[tkhd.Start] == 1 ? 36 : 24);
                state.Track = new MuxTrack { Handler = handler, Timescale = scale, Matrix = d[(tail + 16)..(tail + 52)], Width = U(d, tail + 52), Height = U(d, tail + 56), Language = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(mdhd.Start + (d[mdhd.Start] == 1 ? 32 : 20))) };
                if (Child(d, trak, "edts", "elst") is { } elst)
                {
                    var v1 = d[elst.Start] == 1;
                    for (int i = 0, at = elst.Start + 8; i < U(d, elst.Start + 4); i++, at += v1 ? 20 : 12)
                    {
                        var media = v1 ? L(d, at + 8) : (int)U(d, at + 4);
                        if (media < 0) continue;
                        state.Track.EditMedia = media;
                        break;
                    }
                }
            }

            state.EntryMap = [];
            foreach (var entry in Children(d, stsd.Start + 8, stsd.End))
            {
                if (entry.Type is "encv" or "enca") throw new DownloadException(T("Este vídeo é protegido por DRM e não pode ser baixado"));
                var bytes = d[entry.Header..entry.End];
                var known = state.Track.Entries.FindIndex(e => e.AsSpan().SequenceEqual(bytes));
                if (known < 0) { state.Track.Entries.Add(bytes); known = state.Track.Entries.Count - 1; }
                state.EntryMap.Add(known + 1);
            }

            state.Duration = state.Size = state.Flags = 0;
            if (Child(d, moov, "mvex") is { } mvex)
                foreach (var trex in Children(d, mvex.Start, mvex.End).Where(a => a.Type == "trex" && U(d, a.Start + 4) == state.Id))
                    (state.Duration, state.Size, state.Flags) = (U(d, trex.Start + 12), U(d, trex.Start + 16), U(d, trex.Start + 20));
            return;
        }
        throw Mp4Muxer.Unsupported(handler == "vide" ? T("sem imagem") : T("sem áudio"));
    }

    private static void Fragment(State state, byte[] d, Atom moof, MuxPart part, long moofAt, long fileLength)
    {
        if (state.Track is not { } track) throw Mp4Muxer.Unsupported(T("cabeçalho ausente"));
        foreach (var traf in Children(d, moof.Start, moof.End).Where(a => a.Type == "traf"))
        {
            if (Child(d, traf, "tfhd") is not { } tfhd || U(d, tfhd.Start + 4) != state.Id) continue;
            var flags = U(d, tfhd.Start) & 0xFFFFFF;
            var at = tfhd.Start + 8;
            long origin = moofAt;
            var (entry, duration, size, sampleFlags) = (1u, state.Duration, state.Size, state.Flags);
            // Endereço absoluto refere-se ao recurso original; só vale se couber no trecho baixado.
            if ((flags & 0x1) != 0) { var absolute = L(d, at); if (absolute >= 0 && absolute < fileLength) origin = absolute; at += 8; }
            if ((flags & 0x2) != 0) { entry = U(d, at); at += 4; }
            if ((flags & 0x8) != 0) { duration = U(d, at); at += 4; }
            if ((flags & 0x10) != 0) { size = U(d, at); at += 4; }
            if ((flags & 0x20) != 0) sampleFlags = U(d, at);
            if (Child(d, traf, "tfdt") is { } tfdt) state.Next = d[tfdt.Start] == 1 ? L(d, tfdt.Start + 4) : U(d, tfdt.Start + 4);

            var position = origin;
            foreach (var trun in Children(d, traf.Start, traf.End).Where(a => a.Type == "trun"))
            {
                flags = U(d, trun.Start) & 0xFFFFFF;
                var count = U(d, trun.Start + 4);
                at = trun.Start + 8;
                if ((flags & 0x1) != 0) { position = origin + (int)U(d, at); at += 4; }
                uint? firstFlags = null;
                if ((flags & 0x4) != 0) { firstFlags = U(d, at); at += 4; }
                var run = new MuxRun { File = part.File, Group = part.Group, Start = state.Next, Entry = entry >= 1 && entry <= state.EntryMap.Count ? state.EntryMap[(int)entry - 1] : 1 };
                for (var i = 0; i < count; i++)
                {
                    var s = new MuxSample { Offset = position, Duration = duration };
                    var (bytes, f) = (size, i == 0 && firstFlags is { } ff ? ff : sampleFlags);
                    if ((flags & 0x100) != 0) { s.Duration = U(d, at); at += 4; }
                    if ((flags & 0x200) != 0) { bytes = U(d, at); at += 4; }
                    if ((flags & 0x400) != 0) { f = U(d, at); at += 4; }
                    if ((flags & 0x800) != 0) { s.Cts = (int)U(d, at); at += 4; }
                    s.Size = checked((int)bytes);
                    s.Sync = (f & 0x10000) == 0;
                    if (position < 0 || position + s.Size > fileLength) throw Mp4Muxer.Unsupported(T("trecho incompleto"));
                    run.Samples.Add(s);
                    position += s.Size;
                    state.Next += s.Duration;
                }
                track.Runs.Add(run);
            }
        }
    }
}

/// <summary>Lê os formatos antigos do HLS: MPEG-TS (H.264 e AAC) e AAC puro com marca de tempo ID3.</summary>
internal static class TsReader
{
    private const long Wrap = 1L << 33;
    private static readonly int[] Rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private sealed record Pes(long Pts, long Dts, byte[] Data);

    /// <summary>As amostras são regravadas em um arquivo auxiliar, já no formato que o MP4 exige.</summary>
    public static MuxTrack Read(List<MuxPart> parts, string handler, string esFile, CancellationToken ct)
    {
        var track = new MuxTrack { Handler = handler, Timescale = 90000 };
        var video = handler == "vide";
        byte[]? sps = null, pps = null;
        long last = -1, next = 0;
        using var es = new FileStream(esFile, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);

        long Unroll(long t)
        {
            while (last >= 0 && t < last - Wrap / 2) t += Wrap;
            return last = t;
        }

        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            var data = File.ReadAllBytes(part.File);
            if (track.Runs.Count > 0 && track.Runs[^1].Group != part.Group) last = -1;

            if (video)
            {
                if (data.Length == 0 || data[0] != 0x47) throw Mp4Muxer.Unsupported(T("formato da imagem desconhecido"));
                var frames = Demux(data, true);
                if (frames.Count == 0) continue;
                var run = new MuxRun { File = esFile, Group = part.Group };
                var times = new List<long>();
                foreach (var f in frames)
                {
                    var dts = Unroll(f.Dts);
                    var sample = new MuxSample { Offset = es.Position, Cts = (int)(((f.Pts - f.Dts) % Wrap + Wrap) % Wrap) };
                    foreach (var nal in Nals(f.Data))
                    {
                        var bytes = f.Data.AsSpan(nal.Start, nal.End - nal.Start);
                        var type = bytes[0] & 0x1F;
                        if (type is 9 or 12) continue; // delimitador e enchimento
                        if (type == 7) { sps ??= bytes.ToArray(); if (bytes.SequenceEqual(sps)) continue; }
                        if (type == 8) { pps ??= bytes.ToArray(); if (bytes.SequenceEqual(pps)) continue; }
                        if (type == 5) sample.Sync = true;
                        es.Write(Mp4Muxer.U32((uint)bytes.Length));
                        es.Write(bytes);
                    }
                    sample.Size = (int)(es.Position - sample.Offset);
                    if (sample.Size == 0) continue;
                    run.Samples.Add(sample);
                    times.Add(dts);
                }
                if (times.Count == 0) continue;
                run.Start = times[0];
                for (var i = 0; i < times.Count; i++)
                {
                    var s = run.Samples[i];
                    // O último quadro repete o anterior; Align() ajusta pelo início do próximo trecho.
                    var length = i + 1 < times.Count ? times[i + 1] - times[i] : i > 0 ? times[i] - times[i - 1] : 3003;
                    s.Duration = (uint)Math.Clamp(length, 1, 90000L * 600);
                    run.Samples[i] = s;
                }
                track.Runs.Add(run);
                continue;
            }

            long? stamp = null;
            byte[] aac;
            if (data.Length > 0 && data[0] == 0x47)
            {
                var packets = Demux(data, false);
                if (packets.Count > 0) stamp = packets[0].Pts;
                aac = [.. packets.SelectMany(p => p.Data)];
            }
            else { aac = data; stamp = Id3Time(data); }

            var frame = new MuxRun { File = esFile, Group = part.Group };
            for (var at = 0; at + 7 <= aac.Length;)
            {
                if (aac.AsSpan(at).StartsWith("ID3"u8)) { at += Id3Length(aac, at); continue; }
                if (aac[at] != 0xFF || (aac[at + 1] & 0xF6) != 0xF0) { at++; continue; }
                var size = (aac[at + 3] & 3) << 11 | aac[at + 4] << 3 | aac[at + 5] >> 5;
                var head = (aac[at + 1] & 1) == 1 ? 7 : 9;
                if (size <= head || at + size > aac.Length) break;
                if (track.Entries.Count == 0)
                {
                    int profile = (aac[at + 2] >> 6) + 1, rate = aac[at + 2] >> 2 & 15, channels = (aac[at + 2] & 1) << 2 | aac[at + 3] >> 6;
                    if (rate >= Rates.Length) throw Mp4Muxer.Unsupported(T("áudio desconhecido"));
                    track.Timescale = (uint)Rates[rate];
                    track.Entries.Add(Mp4a(profile, rate, channels));
                }
                frame.Samples.Add(new MuxSample { Offset = es.Position, Size = size - head, Duration = 1024, Sync = true });
                es.Write(aac, at + head, size - head);
                at += size;
            }
            if (frame.Samples.Count == 0) continue;
            frame.Start = stamp is { } p ? (long)Math.Round(Unroll(p) * (double)track.Timescale / 90000) : next;
            next = frame.Start + 1024L * frame.Samples.Count;
            track.Runs.Add(frame);
        }

        if (track.Runs.Count == 0) throw Mp4Muxer.Unsupported(video ? T("a imagem não é H.264") : T("o áudio não é AAC"));
        if (video)
        {
            if (sps is null || pps is null) throw Mp4Muxer.Unsupported(T("a imagem não é H.264"));
            var info = Sps.Parse(sps);
            track.Width = (uint)info.Width << 16;
            track.Height = (uint)info.Height << 16;
            track.Entries.Add(Avc1(sps, pps, info));
        }
        return track;
    }

    private static List<Pes> Demux(byte[] d, bool video)
    {
        int pmt = -1, wanted = -1;
        var result = new List<Pes>();
        var pending = new MemoryStream();

        void Flush()
        {
            var p = pending.ToArray();
            pending.SetLength(0);
            if (p.Length < 14 || p[0] != 0 || p[1] != 0 || p[2] != 1 || (p[7] & 0x80) == 0) return;
            static long Time(byte[] b, int at) => (long)(b[at] >> 1 & 7) << 30 | (long)b[at + 1] << 22 | (long)(b[at + 2] >> 1) << 15 | (long)b[at + 3] << 7 | (long)(b[at + 4] >> 1);
            var pts = Time(p, 9);
            var start = Math.Min(p.Length, 9 + p[8]);
            var length = p[4] << 8 | p[5];
            var end = length > 0 ? Math.Min(p.Length, 6 + length) : p.Length;
            if (end > start) result.Add(new(pts, (p[7] & 0x40) != 0 ? Time(p, 14) : pts, p[start..end]));
        }

        for (var at = 0; at + 188 <= d.Length; at += 188)
        {
            if (d[at] != 0x47) { at -= 187; continue; } // perdeu o passo: procura o próximo pacote
            var pid = (d[at + 1] & 0x1F) << 8 | d[at + 2];
            var begins = (d[at + 1] & 0x40) != 0;
            var payload = at + 4;
            if ((d[at + 3] & 0x20) != 0) payload += 1 + d[at + 4];
            if ((d[at + 3] & 0x10) == 0 || payload >= at + 188) continue;

            if (pid == wanted)
            {
                if (begins) Flush();
                pending.Write(d, payload, at + 188 - payload);
            }
            else if (begins && (pid == 0 || pid == pmt))
            {
                var s = payload + 1 + d[payload];
                if (s + 12 > at + 188) continue;
                var end = Math.Min(at + 188, s + 3 + ((d[s + 1] & 0x0F) << 8 | d[s + 2])) - 4;
                if (pid == 0)
                {
                    for (var i = s + 8; i + 4 <= end; i += 4)
                        if ((d[i] << 8 | d[i + 1]) != 0) { pmt = (d[i + 2] & 0x1F) << 8 | d[i + 3]; break; }
                }
                else if (wanted < 0)
                    for (var i = s + 12 + ((d[s + 10] & 0x0F) << 8 | d[s + 11]); i + 5 <= end; i += 5 + ((d[i + 3] & 0x0F) << 8 | d[i + 4]))
                        if (d[i] == (video ? 0x1B : 0x0F)) { wanted = (d[i + 1] & 0x1F) << 8 | d[i + 2]; break; }
            }
        }
        Flush();
        return result;
    }

    private static IEnumerable<(int Start, int End)> Nals(byte[] d)
    {
        var start = -1;
        for (var i = 0; i + 3 <= d.Length; i++)
        {
            if (d[i] != 0 || d[i + 1] != 0 || d[i + 2] != 1) continue;
            if (start >= 0 && Trim(start, i) is var end && end > start) yield return (start, end);
            start = i + 3;
            i += 2;
        }
        if (start >= 0 && Trim(start, d.Length) is var tail && tail > start) yield return (start, tail);

        int Trim(int from, int to) { while (to > from && d[to - 1] == 0) to--; return to; }
    }

    private static int Id3Length(byte[] d, int at) => at + 10 > d.Length ? 10 : 10 + ((d[at + 6] & 127) << 21 | (d[at + 7] & 127) << 14 | (d[at + 8] & 127) << 7 | d[at + 9] & 127);

    private static long? Id3Time(byte[] d)
    {
        if (!d.AsSpan().StartsWith("ID3"u8)) return null;
        var tag = d.AsSpan(0, Math.Min(d.Length, Id3Length(d, 0)));
        var name = "com.apple.streaming.transportStreamTimestamp\0"u8;
        var i = tag.IndexOf(name);
        return i < 0 || i + name.Length + 8 > tag.Length ? null : BinaryPrimitives.ReadInt64BigEndian(tag[(i + name.Length)..]) & (Wrap - 1);
    }

    private static byte[] Avc1(byte[] sps, byte[] pps, Sps info)
    {
        byte[] config = [1, sps[1], sps[2], sps[3], 0xFF, 0xE1, .. Mp4Muxer.U16(sps.Length), .. sps, 1, .. Mp4Muxer.U16(pps.Length), .. pps];
        if (info.High) config = [.. config, (byte)(0xFC | info.Chroma), (byte)(0xF8 | info.LumaDepth), (byte)(0xF8 | info.ChromaDepth), 0];
        return Mp4Muxer.Box("avc1", new byte[6], Mp4Muxer.U16(1), new byte[16], Mp4Muxer.U16(info.Width), Mp4Muxer.U16(info.Height), Mp4Muxer.U32(0x480000), Mp4Muxer.U32(0x480000), new byte[4], Mp4Muxer.U16(1), new byte[32], Mp4Muxer.U16(0x18), Mp4Muxer.U16(0xFFFF), Mp4Muxer.Box("avcC", config));
    }

    private static byte[] Mp4a(int profile, int rate, int channels)
    {
        byte[] config = [(byte)(profile << 3 | rate >> 1), (byte)((rate & 1) << 7 | channels << 3)];
        byte[] decoder = [0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, (byte)config.Length, .. config];
        byte[] stream = [0, 0, 0, 4, (byte)decoder.Length, .. decoder, 6, 1, 2];
        return Mp4Muxer.Box("mp4a", new byte[6], Mp4Muxer.U16(1), new byte[8], Mp4Muxer.U16(channels), Mp4Muxer.U16(16), new byte[4], Mp4Muxer.U32((uint)Rates[rate] << 16), Mp4Muxer.Full("esds", 0, 0, [3, (byte)stream.Length, .. stream]));
    }

    /// <summary>Só o necessário do Sequence Parameter Set: dimensões e formato de cor.</summary>
    private sealed record Sps(int Width, int Height, bool High, int Chroma, int LumaDepth, int ChromaDepth)
    {
        public static Sps Parse(byte[] nal)
        {
            // Remove os bytes de proteção (00 00 03).
            var d = new List<byte>();
            for (var i = 1; i < nal.Length; i++)
                if (!(i >= 3 && nal[i] == 3 && nal[i - 1] == 0 && nal[i - 2] == 0)) d.Add(nal[i]);
            var bit = 24;
            int Bit() { var v = d[bit >> 3] >> (7 - (bit & 7)) & 1; bit++; return v; }
            int Bits(int n) { var v = 0; while (n-- > 0) v = v << 1 | Bit(); return v; }
            int Ue() { var zeros = 0; while (Bit() == 0 && zeros < 31) zeros++; return (1 << zeros) - 1 + Bits(zeros); }
            int Se() { var v = Ue(); return (v & 1) == 1 ? (v + 1) / 2 : -(v / 2); }

            var high = d[0] is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128;
            int chroma = 1, luma = 0, depth = 0, separate = 0;
            Ue();
            if (high)
            {
                chroma = Ue();
                if (chroma == 3) separate = Bit();
                luma = Ue();
                depth = Ue();
                Bit();
                if (Bit() == 1)
                    for (var i = 0; i < (chroma == 3 ? 12 : 8); i++)
                        if (Bit() == 1)
                            for (int k = 0, lastScale = 8, nextScale = 8; k < (i < 6 ? 16 : 64); k++)
                            {
                                if (nextScale != 0) nextScale = (lastScale + Se() + 256) % 256;
                                if (nextScale != 0) lastScale = nextScale;
                            }
            }
            Ue();
            var order = Ue();
            if (order == 0) Ue();
            else if (order == 1) { Bit(); Se(); Se(); for (var n = Ue(); n > 0; n--) Se(); }
            Ue();
            Bit();
            var width = (Ue() + 1) * 16;
            var units = Ue() + 1;
            var framesOnly = Bit();
            if (framesOnly == 0) Bit();
            Bit();
            var height = units * 16 * (2 - framesOnly);
            if (Bit() == 1)
            {
                var planar = separate == 0 && chroma is 1 or 2;
                int x = planar ? 2 : 1, y = (separate == 0 && chroma == 1 ? 2 : 1) * (2 - framesOnly);
                width -= (Ue() + Ue()) * x;
                height -= (Ue() + Ue()) * y;
            }
            return new(width, height, high, chroma, luma, depth);
        }
    }
}
