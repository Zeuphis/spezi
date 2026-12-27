using System.Buffers.Binary;
using Spezi.Core.Recording;
using Vortice.MediaFoundation;
using Xunit;
using Spezi.Core;
namespace Spezi.Tests;
public class DiagTemp
{
    [Fact]
    public void Variants()
    {
        var log = "";
        using var media = MultiTrackFileTests.Encode(2);
        void Try(string name, Action<byte[], List<int>> patch)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
            Recorder.WritePackets(path, media.VideoType, media.AudioType, media.Video, media.Audio);
            var d = File.ReadAllBytes(path);
            var at = new List<int>();
            for (var i = 4; i < d.Length - 100; i++) if (d[i] == 't' && d[i+1] == 'k' && d[i+2] == 'h' && d[i+3] == 'd' && d[i-1] is 92 or 104 && d[i-2] == 0 && d[i-3] == 0) if (d[i] == 't') at.Add(i + 4);
            patch(d, at);
            File.WriteAllBytes(path, d);
            var r = "";
            try
            {
                using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
                for (var i = 0; i < 5; i++)
                {
                    using var t = reader.GetNativeMediaType(i, 0);
                    t.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                    var sel = (bool)reader.GetStreamSelection(i);
                    if (major == MediaTypeGuids.Video) { r += sel ? "V+ " : "V- "; continue; }
                    reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
                    reader.SetStreamSelection(i, true); reader.SetCurrentPosition(0);
                    var p = new List<string>();
                    while (p.Count < 60) { using var s = reader.ReadSample(i, SourceReaderControlFlag.None, out _, out var f, out _); if (s != null) { using var b = s.ConvertToContiguousBuffer(); p.Add(Convert.ToHexString(H264Encoder.ReadBuffer(b))); } if (f.HasFlag(SourceReaderFlag.EndOfStream)) break; }
                    var track = Enumerable.Range(0, 4).MaxBy(k => { var own = media.Audio.Where(x => x.Track == k).Select(x => Convert.ToHexString(x.Data)).ToHashSet(); return p.Count(own.Contains); });
                    r += track + (sel ? "+ " : "- ");
                }
            }
            catch (Exception ex) { r += ex.Message; }
            log += $"DIAG {name}: tkhd={at.Count} {r}\n";
        }
        int Id(byte[] d, int a) => a + (d[a] == 1 ? 20 : 12);
        int Grp(byte[] d, int a) => a + (d[a] == 1 ? 46 : 34);
        void Ids(byte[] d, List<int> at, int[] ids) { for (var i = 0; i < at.Count; i++) BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(Id(d, at[i])), ids[i]); }
        Try("base", (_, _) => { });
        Try("ids reversed audio", (d, at) => Ids(d, at, [1, 5, 4, 3, 2]));
        Try("ids mix highest", (d, at) => Ids(d, at, [1, 5, 2, 3, 4]));
        Try("ids mix lowest video high", (d, at) => Ids(d, at, [5, 1, 2, 3, 4]));
        Try("group0", (d, at) => { foreach (var a in at) d[Grp(d, a) + 1] = 0; });
        Try("others flags0", (d, at) => { for (var i = 2; i < at.Count; i++) d[at[i] + 3] = 0; });
        Try("others flags0 group0", (d, at) => { for (var i = 1; i < at.Count; i++) { d[Grp(d, at[i]) + 1] = 0; if (i > 1) d[at[i] + 3] = 0; } });
        Try("others flags2 group0", (d, at) => { foreach (var a in at) d[Grp(d, a) + 1] = 0; });
        Try("mix flags7", (d, at) => d[at[1] + 3] = 7);
        Try("all flags7 group0", (d, at) => { foreach (var a in at) { d[a + 3] = 7; d[Grp(d, a) + 1] = 0; } });
        // physical order swap: exchange the trak boxes of the first and last audio track (equal sizes only if tables match)
        Assert.Fail("\n" + log);
    }
}
