using System.Buffers.Binary;
using System.Text;
using Mdm.Core;
using static Mdm.Core.Mp4Muxer;

namespace Mdm.Tests;

/// <summary>fMP4 sintético: cada amostra traz a faixa e o número dela, para conferir a ordem no arquivo final.</summary>
internal static class SplitMedia
{
    public const int Segments = 12;
    /// <summary>Amostras por trecho de 2 s: imagem a 30 q/s (escala 600), áudio de 1000 em 48000.</summary>
    public static int PerSegment(string kind) => kind == "vide" ? 60 : 96;
    public static uint Length(string kind) => kind == "vide" ? 20u : 1000u;
    public static uint Scale(string kind) => kind == "vide" ? 600u : 48000u;
    public static byte[] Sample(string kind, int n) => [.. Encoding.ASCII.GetBytes($"{kind}{n:000000}"), .. new byte[n % 7]];
    /// <summary>Imagem com quadros reordenados: a apresentação difere da decodificação.</summary>
    public static int Cts(string kind, int n) => kind == "vide" ? (n % 3) * 20 : 0;

    public static byte[] Init(string kind, string? codec = null)
    {
        var video = kind == "vide";
        var entry = Box(codec ?? (video ? "avc1" : "mp4a"), new byte[video ? 78 : 28]);
        return [.. Box("ftyp", "iso5"u8.ToArray(), U32(0)), .. Box("moov",
            Full("mvhd", 0, 0, new byte[96]),
            Box("trak", Full("tkhd", 0, 3, new byte[8], U32(7), new byte[24], new byte[36], U32(video ? 640u << 16 : 0), U32(video ? 360u << 16 : 0)),
                Box("mdia", Full("mdhd", 0, 0, new byte[8], U32(Scale(kind)), U32(0), U16(0x55C4), U16(0)), Full("hdlr", 0, 0, new byte[4], Encoding.ASCII.GetBytes(kind), new byte[13]),
                    Box("minf", Box("stbl", Full("stsd", 0, 0, U32(1), entry))))),
            Box("mvex", Full("trex", 0, 0, U32(7), U32(1), U32(Length(kind)), U32(0), U32(0x10000))))];
    }

    public static byte[] Segment(string kind, int index, double clock = 10)
    {
        var count = PerSegment(kind);
        var samples = Enumerable.Range(index * count, count).ToArray();
        byte[] Moof(uint offset) => Box("moof", Full("mfhd", 0, 0, U32((uint)index + 1)), Box("traf",
            Full("tfhd", 0, 0x20000, U32(7)),
            Full("tfdt", 1, 0, U64((ulong)(clock * Scale(kind)) + (ulong)samples[0] * Length(kind))),
            Full("trun", 0, 0xA05, [U32((uint)count), U32(offset), U32(0x2000000), .. samples.SelectMany(n => new[] { U32((uint)Sample(kind, n).Length), U32((uint)Cts(kind, n)) })])));
        return [.. Moof((uint)Moof(0).Length + 8), .. Box("mdat", [.. samples.Select(n => Sample(kind, n))])];
    }
}

/// <summary>Leitor mínimo de MP4 comum, independente do gravador.</summary>
internal sealed class Mp4File
{
    public sealed record Track(double[] Shown, byte[][] Samples, int Sync, bool Wide);
    public readonly Dictionary<string, Track> Tracks = [];

    public Mp4File(byte[] d)
    {
        uint U(int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));
        IEnumerable<(string Type, int Start, int End)> Kids(int a, int b)
        {
            while (a < b)
            {
                int size = (int)U(a), head = 8;
                if (size == 1) { size = (int)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(a + 8)); head = 16; }
                yield return (Encoding.ASCII.GetString(d, a + 4, 4), a + head, a + size);
                a += size;
            }
            Assert.Equal(b, a);
        }
        (int Start, int End) Find(int a, int b, params string[] path) { foreach (var p in path) (_, a, b) = Kids(a, b).First(k => k.Type == p); return (a, b); }
        Assert.Equal(["ftyp", "moov", "mdat"], Kids(0, d.Length).Select(k => k.Type));
        var moov = Find(0, d.Length, "moov");
        foreach (var trak in Kids(moov.Start, moov.End).Where(k => k.Type == "trak"))
        {
            var kind = Encoding.ASCII.GetString(d, Find(trak.Start, trak.End, "mdia", "hdlr").Start + 8, 4);
            double scale = U(Find(trak.Start, trak.End, "mdia", "mdhd").Start + 20);
            var elst = Find(trak.Start, trak.End, "edts", "elst").Start;
            double shift = 0;
            for (var i = 0; i < U(elst + 4); i++)
                if (U(elst + 12 + i * 12) == uint.MaxValue) shift += U(elst + 8 + i * 12) / 1000.0; else shift -= U(elst + 12 + i * 12) / scale;
            var stbl = Find(trak.Start, trak.End, "mdia", "minf", "stbl");
            var boxes = Kids(stbl.Start, stbl.End).ToDictionary(k => k.Type, k => k.Start);
            uint[] Table(string type, int columns) => boxes.TryGetValue(type, out var at) ? [.. Enumerable.Range(0, (int)U(at + 4) * columns).Select(i => U(at + 8 + i * 4))] : [];
            uint[] Expand(uint[] t) => [.. t.Chunk(2).SelectMany(p => Enumerable.Repeat(p[1], (int)p[0]))];
            var count = (int)U(boxes["stsz"] + 8);
            uint[] lengths = Expand(Table("stts", 2)), cts = Expand(Table("ctts", 2)), stsc = Table("stsc", 3);
            Assert.Equal(count, lengths.Length);
            var wide = boxes.ContainsKey("co64");
            var chunks = wide ? [.. Table("co64", 2).Chunk(2).Select(p => (long)p[0] << 32 | p[1])] : Table("stco", 1).Select(v => (long)v).ToArray();
            var (samples, shown, now, n) = (new byte[count][], new double[count], 0L, 0);
            for (var c = 0; c < chunks.Length; c++)
            {
                var per = stsc.Chunk(3).Last(r => r[0] <= c + 1)[1];
                for (var at = (int)chunks[c]; per > 0; per--, n++)
                {
                    var size = (int)U(boxes["stsz"] + 12 + n * 4);
                    samples[n] = d[at..(at + size)];
                    shown[n] = shift + (now + (cts.Length > 0 ? cts[n] : 0)) / scale;
                    now += lengths[n];
                    at += size;
                }
            }
            Assert.Equal(count, n);
            Tracks[kind] = new(shown, samples, Table("stss", 1).Length, wide);
        }
    }

    public void AssertSplitMedia(int segments = SplitMedia.Segments)
    {
        foreach (var kind in new[] { "vide", "soun" })
        {
            var t = Tracks[kind];
            Assert.Equal(segments * SplitMedia.PerSegment(kind), t.Samples.Length);
            for (var n = 0; n < t.Samples.Length; n++)
            {
                Assert.True(SplitMedia.Sample(kind, n).AsSpan().SequenceEqual(t.Samples[n]), $"{kind} {n}");
                Assert.Equal((n * SplitMedia.Length(kind) + SplitMedia.Cts(kind, n)) / (double)SplitMedia.Scale(kind), t.Shown[n], 0.0011);
            }
        }
        Assert.Equal(segments, Tracks["vide"].Sync);
    }
}

public sealed class Mp4Tests
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(AppPaths.DataDir, "mp4-" + Guid.NewGuid().ToString("N"))).FullName;

    private List<MuxPart> Parts(string kind, int count, Func<int, int> group, Func<int, double> clock, string? codec = null)
    {
        MuxPart Save(string name, byte[] data, int g) { var f = Path.Combine(_dir, $"{kind}-{name}"); File.WriteAllBytes(f, data); return new(f, g, name == "init" ? 0 : 2); }
        return [Save("init", SplitMedia.Init(kind, codec), 0), .. Enumerable.Range(0, count).Select(i => Save(i.ToString(), SplitMedia.Segment(kind, i, clock(i)), group(i)))];
    }

    private Mp4File Join(int count, Func<int, int> group, Func<int, double> clock, long wideFrom = long.MaxValue)
    {
        var output = Path.Combine(_dir, "saida.mp4");
        var size = Mux(output, Parts("vide", count, group, clock), Parts("soun", count, group, clock), _dir, default, wideFrom);
        var data = File.ReadAllBytes(output);
        Assert.Equal(data.Length, size);
        return new Mp4File(data);
    }

    [Theory, InlineData(long.MaxValue), InlineData(0)]
    public void IndiceComumEGrande(long wideFrom)
    {
        var file = Join(5, _ => 0, _ => 10, wideFrom);
        file.AssertSplitMedia(5);
        Assert.All(file.Tracks.Values, t => Assert.Equal(wideFrom == 0, t.Wide));
    }

    // Depois de um corte (propaganda, por exemplo) o relógio recomeça de outro valor, mas o vídeo segue contínuo.
    [Fact] public void RelogioQueRecomeca() => Join(6, i => i / 3, i => i < 3 ? 10 : 500).AssertSplitMedia(6);

    [Fact] public void ProtegidoPorDrm()
    {
        var ex = Assert.Throws<DownloadException>(() => Mux(Path.Combine(_dir, "x.mp4"), Parts("vide", 1, _ => 0, _ => 0, "encv"), Parts("soun", 1, _ => 0, _ => 0), _dir, default));
        Assert.Contains("DRM", ex.Message);
    }

    [Fact] public void TrechoIncompleto()
    {
        var video = Parts("vide", 2, _ => 0, _ => 0);
        File.WriteAllBytes(video[2].File, File.ReadAllBytes(video[2].File)[..^50]);
        Assert.Throws<DownloadException>(() => Mux(Path.Combine(_dir, "x.mp4"), video, Parts("soun", 2, _ => 0, _ => 0), _dir, default));
    }
}
