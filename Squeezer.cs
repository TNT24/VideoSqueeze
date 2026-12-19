using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace VideoSqueeze;

public enum Mode { Auto, Manual, Lossless }
public enum Codec { Av1, X265, Nvenc }
public enum Speed { Fast, Balanced, Best }

public record Preset(string Name, string Description, Mode Mode, Codec Codec, Speed Speed, double TargetVmaf);

public class Settings
{
    public static readonly Preset[] Presets =
    {
        new("Fast — NVIDIA GPU (recommended)",
            "Looks identical to the original. ≈25 min per 2-hour 1080p movie.", Mode.Auto, Codec.Nvenc, Speed.Balanced, 95),
        new("Smallest files — AV1 (run overnight)",
            "Looks identical, typically 20–40% smaller than the GPU preset. ≈3–4 h per 2-hour movie.", Mode.Auto, Codec.Av1, Speed.Balanced, 95),
        new("Plays everywhere — HEVC",
            "Looks identical, best for older TVs and phones. ≈3 h per 2-hour movie.", Mode.Auto, Codec.X265, Speed.Balanced, 95),
    };

    /// <summary>Index into <see cref="Presets"/>; Presets.Length means "Custom".</summary>
    public int Preset { get; set; } = 0;
    public Mode Mode { get; set; } = Mode.Auto;
    public Codec Codec { get; set; } = Codec.Av1;
    public Speed Speed { get; set; } = Speed.Balanced;
    public double TargetVmaf { get; set; } = 95;
    public int ManualQuality { get; set; } = 30;
    public string Container { get; set; } = "mkv";
    public string OutputFolder { get; set; } = "";
    public bool DiscardIfLarger { get; set; } = true;
    public bool NotifyWhenDone { get; set; } = true;
    public bool CompareWhenDone { get; set; }
    /// <summary>The files are episodes of one series: reuse the quality found for an earlier, matching episode.</summary>
    public bool SameSeries { get; set; }

    /// <summary>(best quality, worst quality, sensible default) for the codec's CRF/CQ scale.</summary>
    public static (int Min, int Max, int Default) QualityRange(Codec c) => c switch
    {
        Codec.Av1 => (10, 55, 30),
        Codec.X265 => (10, 34, 20),
        _ => (10, 36, 24),
    };
}

public record SqueezeResult(bool Saved, string Status, long OutputSize = 0, string? OutputPath = null, bool QualityFlagged = false);

/// <summary>
/// What the episodes of a series have in common, kept in %LOCALAPPDATA%\VideoSqueeze\series.json so a later run (the next
/// season, say) starts from it too. Keyed by the settings and the kind of video, see <see cref="Squeezer.SeriesKey"/>.
/// </summary>
public class SeriesMemory
{
    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSqueeze", "series.json");
    const int KeptScores = 20;

    /// <summary>Quality found per kind of video.</summary>
    public Dictionary<string, int> Qualities { get; set; } = new();
    /// <summary>Spot-check VMAF of the latest finished episodes, per kind of video.</summary>
    public Dictionary<string, List<double>> SpotScores { get; set; } = new();

    public static SeriesMemory Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<SeriesMemory>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new();
    }

    public void AddScore(string key, double vmaf)
    {
        if (!SpotScores.TryGetValue(key, out var list)) SpotScores[key] = list = new();
        list.Add(vmaf);
        if (list.Count > KeptScores) list.RemoveRange(0, list.Count - KeptScores);
    }

    /// <summary>Saves; call while holding the lock on this object.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this));
            File.Move(tmp, FilePath, true);
        }
        catch { } // only a speed-up: never fail an encode over it
    }
}

/// <summary>Result of the quality search alone, without the full encode.</summary>
public record Estimate(int Quality, double Vmaf, long PredictedSize, long OriginalSize)
{
    public double SavedPercent => 100.0 * (1 - (double)PredictedSize / OriginalSize);
    public bool WorthIt => PredictedSize < OriginalSize * 0.95;
}

/// <summary>Compresses one file according to the settings.</summary>
class Squeezer
{
    const double SampleSeconds = 5;
    const string CompareFormat = "yuv420p10le";

    static readonly HashSet<string> X265LosslessPixFmts = new()
    {
        "yuv420p", "yuv422p", "yuv444p", "yuvj420p", "yuvj422p", "yuvj444p",
        "yuv420p10le", "yuv422p10le", "yuv444p10le", "yuv420p12le", "yuv422p12le", "yuv444p12le",
        "gray", "gray10le", "gray12le",
    };
    static readonly HashSet<string> Mp4Audio = new() { "aac", "mp3", "ac3", "eac3", "opus", "flac", "alac" };
    static readonly HashSet<string> TextSubs = new() { "subrip", "ass", "ssa", "mov_text", "webvtt", "text" };

    readonly Settings s;
    readonly Action<string> log;
    readonly Action<string, double> progress;
    string? vf; // deinterlace / field filter for the current file, see DecideScanAsync

    public Squeezer(Settings settings, Action<string> log, Action<string, double> progress)
    {
        s = settings;
        this.log = log;
        this.progress = progress;
    }

    /// <summary>Runs only the automatic quality search and predicts the output size.</summary>
    public async Task<Estimate> EstimateAsync(string src, CancellationToken ct)
    {
        progress("Analyzing", 0);
        var m = await MediaInfo.ProbeAsync(src, ct);
        log($"▶ Estimating {Path.GetFileName(src)} — {m.Describe()}");
        await DecideScanAsync(m, ct);
        var (q, vmaf, predicted) = await SearchQualityAsync(m, ct);
        var e = new Estimate(q, vmaf, predicted, m.Size);
        log($"  Estimate: {Format.Bytes(m.Size)} → ≈{Format.Bytes(predicted)} " +
            (e.WorthIt ? $"(≈{e.SavedPercent:0}% smaller) at quality {q}, VMAF ≈ {vmaf:0.0}" : "— no worthwhile saving, will be skipped"));
        return e;
    }

    /// <param name="known">A previous <see cref="EstimateAsync"/> result for the same settings, to skip the search.</param>
    public async Task<SqueezeResult> RunAsync(string src, CancellationToken ct, Estimate? known = null)
    {
        progress("Analyzing", 0);
        var m = await MediaInfo.ProbeAsync(src, ct);
        log($"▶ {Path.GetFileName(src)} — {m.Describe()}");

        bool ffv1 = s.Mode == Mode.Lossless && !X265LosslessPixFmts.Contains(m.PixFmt);
        string container = ffv1 ? "mkv" : s.Container;
        if (ffv1 && s.Container != "mkv") log("  Lossless FFV1 needs MKV; writing .mkv.");
        await DecideScanAsync(m, ct);

        // An encode of this video that was cut short last time (app closed, PC restarted): carry on from it, as long as
        // nothing that changes the picture is different now.
        var resume = ResumeStore.Get(src);
        int quality = 0;
        if (resume != null)
        {
            quality = s.Mode switch { Mode.Auto => resume.Quality, Mode.Manual => s.ManualQuality, _ => 0 };
            if (ArgsKey(m, quality, container, ffv1) != resume.ArgsKey || !resume.Segments.All(x => File.Exists(x.File)))
            {
                log("  An unfinished earlier encode of this video used different settings — starting it again.");
                ResumeStore.Discard(src);
                resume = null;
            }
            else log($"  Carrying on from last time at {Clock(resume.Done)} (quality {quality}).");
        }
        if (resume == null && s.Mode == Mode.Auto)
        {
            var (q, vmaf, predicted) = known != null && known.OriginalSize == m.Size
                ? (known.Quality, known.Vmaf, known.PredictedSize)
                : await SearchQualityAsync(m, ct);
            quality = q;
            log($"  {(known != null ? "Using earlier estimate: " : "")}quality {q} (VMAF ≈ {vmaf:0.0}); " +
                $"predicted size ≈ {Format.Bytes(predicted)} ({100.0 * predicted / m.Size:0}% of original)");
            if (s.DiscardIfLarger && predicted >= m.Size * 0.95)
            {
                log("  Skipped: this file is already efficiently compressed — re-encoding would save < 5%.");
                return new SqueezeResult(false, "Skipped (already efficient)");
            }
        }
        else if (resume == null && s.Mode == Mode.Manual)
            quality = s.ManualQuality;

        string outPath = resume != null && !File.Exists(resume.OutPath) ? resume.OutPath : OutputPath(src, container);
        bool keep = false;
        var temps = new List<string>();
        try
        {
            if (resume == null)
            {
                resume = new ResumePoint(src, SourceId(src), ArgsKey(m, quality, container, ffv1), quality, outPath, outPath + ".part", new());
                ResumeStore.Save(resume);
            }
            else resume = await KeepFinishedPartAsync(resume with { OutPath = outPath }, ct);

            double start = resume.Done;
            bool videoOnly = container == "mp4" || start > 0;
            await EncodeAsync(m, quality, container, ffv1, start, videoOnly, resume.Current, ct);

            string final = resume.Current;
            if (resume.Segments.Count > 0 || videoOnly)
            {
                var pieces = resume.Segments.Append(new Segment(resume.Current, 0)).ToList();
                if (pieces.Count > 1) await CheckJoinableAsync(pieces, ct);
                final = outPath + ".mux.part";
                temps.Add(final);
                await MuxAsync(m, pieces, container, ffv1, final, temps, ct);
            }

            await CheckVideoStartsFirstAsync(final, ct);
            await VerifyOutputAsync(m, final, container, ct);
            long outSize = new FileInfo(final).Length;
            if (s.DiscardIfLarger && outSize >= m.Size)
            {
                log($"  Output ({Format.Bytes(outSize)}) was not smaller than the original — discarded, original kept.");
                return new SqueezeResult(false, "Skipped (not smaller)");
            }
            var (spot, flagged) = Series != null && s.Mode == Mode.Auto ? await SpotCheckAsync(m, final, ct) : (null, false);
            File.Move(final, outPath);
            double saved = 100.0 * (1 - (double)outSize / m.Size);
            string change = saved >= 0 ? $"{saved:0.#}% smaller" : $"{-saved:0.#}% LARGER";
            log($"  ✔ {Format.Bytes(m.Size)} → {Format.Bytes(outSize)} ({change}) → {outPath}");
            string status = saved >= 0 ? $"Done (−{saved:0}%)" : $"Done (+{-saved:0}%)";
            if (spot is double v) status += flagged ? $" · ⚠ VMAF {v:0.#} — check" : $" · VMAF {v:0.#}";
            return new SqueezeResult(true, status, outSize, outPath, flagged);
        }
        catch (OperationCanceledException) when (KeepUnfinished())
        {
            keep = true;
            log("  Progress saved — this video carries on from here next time.");
            throw;
        }
        finally
        {
            foreach (var f in temps) try { File.Delete(f); } catch { }
            if (!keep)
            {
                try { ResumeStore.Discard(src); } catch { }
                if (resume != null) foreach (var f in resume.Files) try { File.Delete(f); } catch { }
            }
        }
    }

    /// <summary>Shared by every file of a run when <see cref="Settings.SameSeries"/> is on.</summary>
    public SeriesMemory? Series { get; init; }

    /// <summary>When cancelled, keep the unfinished encode to carry on with next time instead of deleting it.</summary>
    public Func<bool> KeepUnfinished { get; init; } = () => false;

    static string Clock(double s) => TimeSpan.FromSeconds(s).ToString(@"h\:mm\:ss");
    static string Num(double x) => x.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Identifies everything that shapes the encoded picture, so a resumed encode only continues an identical one.</summary>
    string ArgsKey(MediaInfo m, int quality, string container, bool ffv1) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\u001f", VideoCodecArgs(m, quality, container, ffv1).Append(vf ?? "").Append(container)))))[..16];

    List<string> VideoCodecArgs(MediaInfo m, int quality, string container, bool ffv1) =>
        // Without the MP4-only hvc1 tag: pieces are encoded to Matroska and the tag is set when they are joined (MuxAsync).
        StripTag(s.Mode == Mode.Lossless ? LosslessArgs(m, ffv1) : VideoArgs(m, quality, container));

    static List<string> StripTag(List<string> a)
    {
        int i = a.IndexOf("-tag:v");
        if (i >= 0) a.RemoveRange(i, 2);
        return a;
    }

    /// <summary>Encodes the video from <paramref name="start"/> seconds to the end into <paramref name="output"/>.</summary>
    async Task EncodeAsync(MediaInfo m, int quality, string container, bool ffv1, double start, bool videoOnly, string output, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };
        string? filter = vf;
        if (start > 0)
        {
            // Seek a little early (deinterlacing needs the frames around the join) and cut at exactly `start` after the
            // filters, so this piece begins with the first frame the earlier ones don't have.
            double seek = Math.Max(0, start - 5);
            args.AddRange(new[] { "-ss", Num(seek) });
            filter = (vf != null ? vf + "," : "") + $"trim=start={Num(start - seek - 0.25 / m.Fps)},setpts=PTS-STARTPTS";
        }
        args.AddRange(new[] { "-i", m.Path, "-map", $"0:{m.VideoIndex}" });
        args.AddRange(VideoCodecArgs(m, quality, container, ffv1));
        if (filter != null) args.AddRange(new[] { "-vf", filter });
        if (videoOnly)
            // Audio, subtitles and chapters come straight from the original when the pieces are joined (MuxAsync).
            args.AddRange(new[] { "-an", "-sn", "-dn" });
        else
        {
            args.AddRange(OtherStreamArgs(m, container, 0));
            args.AddRange(new[] { "-map_metadata", "0", "-map_chapters", "0", "-max_muxing_queue_size", "4096" });
            args.AddRange(new[] { "-metadata", $"{SourceTag}={SourceId(m.Path)}" });
            // Sparse tracks (e.g. DVD subtitles that first appear minutes in) otherwise make the muxer write seconds of
            // audio ahead of the first video frame; VLC then drops the opening keyframe → missing/blocky first seconds.
            // Wait up to 120 s for every track instead of the default 10 s.
            args.AddRange(new[] { "-max_interleave_delta", "120000000" });
        }
        // Always Matroska while encoding: unlike MP4 it stays readable if the app or PC stops mid-way, which resuming needs.
        args.AddRange(new[] { "-progress", "pipe:1", "-nostats", "-f", "matroska", output });

        var started = Tools.ActiveTime; // stands still while paused, so pauses don't inflate the ETA
        double from = m.Duration > 0 ? start / m.Duration : 0;
        await Tools.FfmpegAsync(args, ct, line =>
        {
            if (!line.StartsWith("out_time_us=") || m.Duration <= 0) return;
            if (!long.TryParse(line.AsSpan(12), out var us) || us < 0) return;
            double frac = Math.Clamp((start + us / 1e6) / m.Duration, 0, 1);
            var elapsed = Tools.ActiveTime - started;
            string eta = frac - from > 0.01 ? $" — {TimeSpan.FromSeconds(elapsed.TotalSeconds / (frac - from) * (1 - frac)):hh\\:mm\\:ss} left" : "";
            progress($"Encoding {frac:P0}{eta}", frac);
        });
    }

    /// <summary>
    /// Keeps what the interrupted encode wrote as one more finished segment: everything before its last keyframe in
    /// decoding order. (What follows it may be cut off mid-write, and it's re-encoded from there anyway.)
    /// </summary>
    async Task<ResumePoint> KeepFinishedPartAsync(ResumePoint resume, CancellationToken ct)
    {
        progress("Picking up where it stopped", 0);
        string old = resume.Current;
        var segments = new List<Segment>(resume.Segments);
        if (File.Exists(old) && await CutPointAsync(old, ct) is { } cut)
        {
            var seg = $"{resume.OutPath}.seg{segments.Count}.part";
            await Tools.FfmpegAsync(new[]
            {
                "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", old, "-map", "0:v:0", "-c", "copy",
                "-frames:v", cut.Packets.ToString(CultureInfo.InvariantCulture), "-f", "matroska", seg,
            }, ct);
            segments.Add(new Segment(seg, cut.Duration));
        }
        var next = resume with { Current = $"{resume.OutPath}.{segments.Count}.part", Segments = segments };
        ResumeStore.Save(next); // before the old piece is deleted, so stopping right here loses nothing
        if (!string.Equals(old, next.Current, StringComparison.OrdinalIgnoreCase)) try { File.Delete(old); } catch { }
        log($"  Kept the first {Clock(next.Done)} already encoded; encoding the rest.");
        return next;
    }

    /// <summary>
    /// Where an interrupted encode can be cut: the number of packets before its last keyframe, and how much video those
    /// cover. Null if it's unreadable or holds too little to bother.
    /// </summary>
    internal static async Task<(int Packets, double Duration)?> CutPointAsync(string file, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.Ffprobe, new[]
        {
            "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,duration_time,flags", "-of", "csv=p=0", file,
        }, ct, collectStdout: true);
        var pts = new List<double>();
        var durations = new List<double>();
        int lastKey = -1;
        foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var f = line.Split(',');
            if (f.Length < 3 || !double.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) break;
            if (f[2].Contains('C')) break; // corrupt: the file was cut off here
            if (f[2].StartsWith('K')) lastKey = pts.Count;
            pts.Add(p);
            if (double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) durations.Add(d);
        }
        if (lastKey < 2) return null;
        var kept = pts.Take(lastKey).OrderBy(x => x).ToList();
        var gaps = kept.Zip(kept.Skip(1), (a, b) => b - a).ToList();
        double frame = (durations.Count > 0 ? durations : gaps).OrderBy(x => x).ElementAt((durations.Count > 0 ? durations : gaps).Count / 2);
        // Must be every frame from the start with none missing, or the join would jump.
        if (frame <= 0 || kept[0] > frame / 2 || gaps.Any(g => g < frame / 2 || g > frame * 1.5)) return null;
        double duration = kept[^1] + frame;
        return duration < 10 ? null : (lastKey, duration);
    }

    /// <summary>The pieces can only be joined without re-encoding if they were encoded identically.</summary>
    static async Task CheckJoinableAsync(List<Segment> pieces, CancellationToken ct)
    {
        string? first = null;
        foreach (var p in pieces)
        {
            var r = await Tools.RunAsync(Tools.Ffprobe, new[]
            {
                "-v", "error", "-select_streams", "v:0", "-show_data_hash", "SHA256",
                "-show_entries", "stream=codec_name,profile,width,height,pix_fmt,extradata_hash", "-of", "default=nw=1", p.File,
            }, ct, collectStdout: true);
            first ??= r.Stdout;
            if (r.Stdout != first)
                throw new Exception("The video encoded before and after the pause doesn't match (was FFmpeg or the driver updated?), " +
                                    "so it can't be joined. Press Start to compress this video again from the beginning.");
        }
    }

    /// <summary>Joins the video pieces (stream copy) and adds audio, subtitles, chapters and tags from the original.</summary>
    async Task MuxAsync(MediaInfo m, List<Segment> pieces, string container, bool ffv1, string output, List<string> temps, CancellationToken ct)
    {
        progress("Saving the file", 1);
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error" };
        if (pieces.Count == 1) args.AddRange(new[] { "-i", pieces[0].File });
        else
        {
            var list = output + ".txt";
            temps.Add(list);
            var lines = new List<string> { "ffconcat version 1.0" };
            foreach (var p in pieces)
            {
                lines.Add($"file '{p.File.Replace('\\', '/').Replace("'", @"'\''")}'");
                if (p.Duration > 0) lines.Add($"duration {Num(p.Duration)}");
            }
            await File.WriteAllLinesAsync(list, lines, ct);
            args.AddRange(new[] { "-f", "concat", "-safe", "0", "-i", list });
        }
        args.AddRange(new[] { "-i", m.Path, "-map", "0:v:0", "-c:v", "copy" });
        bool hevc = s.Mode == Mode.Lossless ? !ffv1 : s.Codec != Codec.Av1;
        if (container == "mp4" && hevc) args.AddRange(new[] { "-tag:v", "hvc1" });
        args.AddRange(OtherStreamArgs(m, container, 1));
        args.AddRange(new[] { "-map_metadata", "1", "-map_chapters", "1", "-max_muxing_queue_size", "4096" });
        args.AddRange(new[] { "-metadata", $"{SourceTag}={SourceId(m.Path)}" });
        args.AddRange(new[] { "-max_interleave_delta", "120000000" }); // see EncodeAsync
        // use_metadata_tags: MP4 otherwise drops custom tags such as SourceTag.
        if (container == "mp4") args.AddRange(new[] { "-movflags", "+faststart+use_metadata_tags" });
        args.AddRange(new[] { "-f", container == "mp4" ? "mp4" : "matroska", output });
        await Tools.FfmpegAsync(args, ct);
    }

    /// <summary>Warns if the first video frame sits behind lots of other packets — players like VLC then show a broken start.</summary>
    async Task CheckVideoStartsFirstAsync(string file, CancellationToken ct)
    {
        var r = await Tools.RunAsync(Tools.Ffprobe, new[]
        {
            "-v", "error", "-show_entries", "packet=stream_index,codec_type", "-of", "csv=p=0", "-read_intervals", "%+#200", file,
        }, ct, collectStdout: true);
        var lines = r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int firstVideo = Array.FindIndex(lines, l => l.StartsWith("0"));
        if (firstVideo > 40)
            log($"  ⚠ Warning: the video starts {firstVideo} packets into the file; some players may show a broken first few seconds.");
    }

    /// <summary>Compares the finished file with the original; throws (so it's discarded and marked Failed) if anything is missing.</summary>
    async Task VerifyOutputAsync(MediaInfo src, string file, string container, CancellationToken ct)
    {
        progress("Checking the result", 1);
        var problem = OutputProblem(src, await MediaInfo.ProbeAsync(file, ct), container);
        if (problem == null && src.IsHdr)
        {
            // Recent FFmpeg carries HDR10 brightness info through every encoder; older builds drop it, and HDR TVs then
            // tone-map the picture wrongly.
            var missing = (await MediaInfo.HdrSideDataAsync(src.Path, ct)).Except(await MediaInfo.HdrSideDataAsync(file, ct)).ToList();
            if (missing.Count > 0) problem = $"the HDR info ({string.Join(", ", missing).ToLowerInvariant()}) was lost — update FFmpeg";
        }
        if (problem != null) throw new Exception($"Output check failed: {problem}. The compressed file was discarded.");
        log("  Output checked: length and tracks match the original.");
    }

    /// <summary>Why the output doesn't match the original (length, tracks), or null if it does.</summary>
    internal static string? OutputProblem(MediaInfo src, MediaInfo output, string container)
    {
        double tolerance = Math.Max(2, src.Duration * 0.002);
        if (src.Duration > 0 && Math.Abs(output.Duration - src.Duration) > tolerance)
            return $"it is {Clock(output.Duration)} long but the original is {Clock(src.Duration)}";
        if (src.VideoDuration > 0 && output.VideoDuration > 0 && output.VideoDuration < src.VideoDuration - tolerance)
            return $"the picture stops at {Clock(output.VideoDuration)} but the original runs to {Clock(src.VideoDuration)}";
        if (output.Audio.Count != src.Audio.Count)
            return $"it has {output.Audio.Count} audio track(s), the original has {src.Audio.Count}";
        // MP4 can only hold text subtitles; the others are left out on purpose (and logged).
        int subs = container == "mp4" ? src.Subtitles.Count(x => TextSubs.Contains(x.Codec)) : src.Subtitles.Count;
        if (output.Subtitles.Count != subs)
            return $"it has {output.Subtitles.Count} subtitle track(s), expected {subs}";
        return null;
    }

    static readonly Regex IdetCounts = new(@"Multi frame detection: TFF:\s*(\d+)\s+BFF:\s*(\d+)\s+Progressive:\s*(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// AV1 can't signal interlacing (and x265 doesn't by default), so an interlaced source encoded as-is plays without
    /// deinterlacing → combing on motion. Real interlaced video is deinterlaced to double rate (50/60 fps, keeps all
    /// motion); film that is merely flagged interlaced (most PAL DVDs) stays at its frame rate, marked progressive.
    /// </summary>
    async Task DecideScanAsync(MediaInfo m, CancellationToken ct)
    {
        vf = null;
        if (!m.FlaggedInterlaced || s.Mode == Mode.Lossless) return;
        long interlaced = 0, total = 0;
        var positions = m.Duration > 120 ? new[] { 0.25, 0.5, 0.75 }.Select(f => m.Duration * f).ToArray() : new[] { 0.0 };
        for (int i = 0; i < positions.Length; i++)
        {
            progress($"Checking interlacing {i + 1}/{positions.Length}", (double)i / positions.Length);
            var r = await Tools.FfmpegAsync(new[]
            {
                "-hide_banner", "-nostdin", "-ss", positions[i].ToString("0.###", CultureInfo.InvariantCulture), "-i", m.Path,
                "-t", "20", "-map", $"0:{m.VideoIndex}", "-vf", "idet", "-an", "-sn", "-dn", "-f", "null", "-",
            }, ct);
            foreach (Match match in IdetCounts.Matches(r.Stderr))
            {
                long tff = long.Parse(match.Groups[1].Value), bff = long.Parse(match.Groups[2].Value), prog = long.Parse(match.Groups[3].Value);
                interlaced += tff + bff;
                total += tff + bff + prog;
            }
        }
        // No verdict (unreadable samples): trust the flag.
        if (total == 0 || interlaced > total * 0.1)
        {
            vf = "bwdif=mode=send_field";
            m.Fps *= 2;
            log($"  Interlaced video ({interlaced} of {total} frames) — deinterlacing to {m.Fps:0.##} fps (keeps all motion).");
        }
        else
        {
            vf = "setfield=prog";
            log($"  Flagged interlaced but the picture is progressive ({total - interlaced} of {total} frames) — kept at {m.Fps:0.##} fps.");
        }
    }

    /// <summary>The settings that decide the quality, and the kind of video: size, frame rate, source codec, deinterlacing.</summary>
    internal string SeriesKey(MediaInfo m) => FormattableString.Invariant(
        $"{s.Codec}|{s.Speed}|{s.TargetVmaf}|{m.Width}x{m.Height}|{m.Fps:0.###}|{m.VideoCodec}|{vf}");

    // ---------- series spot check ----------

    const int SpotWindows = 6;
    const double SpotSeconds = 2;

    /// <summary>
    /// Measures the finished encode against the original in a few short windows spread through the video, and flags it
    /// if it clearly falls short of the target or of the other episodes of the series.
    /// </summary>
    async Task<(double? Vmaf, bool Flagged)> SpotCheckAsync(MediaInfo m, string output, CancellationToken ct)
    {
        try
        {
            double dur = m.Duration;
            int n = dur > SpotWindows * SpotSeconds * 3 ? SpotWindows : 1;
            double sum = 0, worst = 100;
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress($"Spot-checking quality {i + 1}/{n}", (double)i / n);
                double at = n == 1 ? 0 : dur * (i + 1) / (n + 1);
                double v = await VmafAsync(output, m.Path, m.Height > 1440, ct, at, n == 1 ? Math.Max(dur, 1) : SpotSeconds, vf,
                    refStream: m.VideoIndex);
                sum += v;
                worst = Math.Min(worst, v);
            }
            double avg = sum / n;
            double? seriesAvg;
            lock (Series!)
            {
                string key = SeriesKey(m);
                seriesAvg = Series.SpotScores.TryGetValue(key, out var earlier) && earlier.Count > 0 ? earlier.Average() : null;
                Series.AddScore(key, avg);
                Series.Save();
            }
            // Short windows are noisy, so only a clear gap counts: 2 points under the target, or 3 under the series.
            bool flagged = avg < s.TargetVmaf - 2 || (seriesAvg is double sa && avg < sa - 3);
            log($"  Spot check: VMAF {avg:0.0} (lowest window {worst:0.0})" +
                (seriesAvg is double a2 ? $", series so far {a2:0.0}" : "") +
                (flagged ? " — ⚠ noticeably below the rest; worth a look in Compare." : " — consistent."));
            return (avg, flagged);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log($"  Spot check skipped: {ex.Message.Split('\n')[0]}");
            return (null, false);
        }
    }

    // ---------- automatic quality search ----------

    /// <summary>
    /// Encodes short samples at different quality levels and measures each one against the original with VMAF,
    /// then returns the most compressed setting that still reaches the target score.
    /// </summary>
    async Task<(int Quality, double Vmaf, long PredictedSize)> SearchQualityAsync(MediaInfo m, CancellationToken ct)
    {
        var (qMin, qMax, qDefault) = Settings.QualityRange(s.Codec);
        var tmp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "VideoSqueeze", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // Pick sample positions spread through the video.
            var starts = new List<double>();
            double len = SampleSeconds;
            if (m.Duration < SampleSeconds * 4)
            {
                starts.Add(0);
                len = m.Duration > 0 ? m.Duration : 20;
            }
            else
            {
                int n = Math.Clamp((int)Math.Round(m.Duration / 300), 3, 8);
                for (int i = 0; i < n; i++) starts.Add(m.Duration * (i + 1) / (n + 1) - len / 2);
            }

            // Lossless reference clips (frame-exact, so encoded samples line up with them for VMAF).
            var refs = new List<string>();
            for (int i = 0; i < starts.Count; i++)
            {
                progress($"Preparing samples {i + 1}/{starts.Count}", (double)i / starts.Count);
                var refPath = Path.Combine(tmp, $"ref{i}.mkv");
                await Tools.FfmpegAsync(new[]
                {
                    "-hide_banner", "-nostdin", "-y", "-loglevel", "error",
                    "-ss", starts[i].ToString("0.###", CultureInfo.InvariantCulture), "-i", m.Path,
                    "-t", len.ToString("0.###", CultureInfo.InvariantCulture), "-map", $"0:{m.VideoIndex}",
                    // Same deinterlacing as the real encode, so VMAF compares like with like.
                    "-vf", (vf != null ? vf + "," : "") + "setpts=PTS-STARTPTS", "-c:v", "ffv1", "-pix_fmt", CompareFormat, "-an", "-sn", "-dn", refPath,
                }, ct);
                refs.Add(refPath);
            }

            log($"  Searching for the smallest size that keeps VMAF ≥ {s.TargetVmaf} ({refs.Count} sample(s))…");
            int step = 0;
            const int typicalSteps = 4;
            var results = new Dictionary<int, (double Vmaf, long Bytes)>();

            async Task<(double Vmaf, long Bytes)> Evaluate(int q)
            {
                step++;
                double vmafSum = 0;
                long bytes = 0;
                var perSample = new string[refs.Count];

                async Task<string> Encode(int i)
                {
                    var enc = Path.Combine(tmp, $"enc{i}_{q}.mkv");
                    var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", refs[i] };
                    args.AddRange(VideoArgs(m, q, "mkv"));
                    args.AddRange(new[] { "-an", "-f", "matroska", enc });
                    await Tools.FfmpegAsync(args, ct);
                    return enc;
                }

                // Encode the next sample while VMAF scores the current one: NVENC works on the GPU and VMAF on the CPU,
                // so the two overlap almost completely.
                Task<string>? next = Encode(0);
                try
                {
                    for (int i = 0; i < refs.Count; i++)
                    {
                        progress($"Finding best quality — try {step}, quality {q}, sample {i + 1}/{refs.Count}",
                            Math.Min(0.99, (step - 1 + (double)i / refs.Count) / typicalSteps));
                        var enc = await next!;
                        next = i + 1 < refs.Count ? Encode(i + 1) : null;
                        bytes += new FileInfo(enc).Length;
                        double v = await VmafAsync(enc, refs[i], m.Height > 1440, ct, subsample: 2);
                        vmafSum += v;
                        perSample[i] = v.ToString("0.0", CultureInfo.InvariantCulture);
                        File.Delete(enc);
                    }
                }
                finally
                {
                    if (next != null) try { await next; } catch { } // never leave an ffmpeg running behind us
                }
                var r = (vmafSum / refs.Count, bytes);
                results[q] = r;
                log($"    quality {q}: VMAF {r.Item1:0.00}" + (refs.Count > 1 ? $"  (samples: {string.Join(", ", perSample)})" : ""));
                return r;
            }

            // Find the highest (= most compressed) quality value that still meets the target. Over a few steps VMAF falls
            // almost in a straight line as the quality value rises, so aim at where that line crosses the target instead
            // of halving the range: this usually settles in about 3 tries instead of 5–6. Only a measured value is chosen.
            int? best = null, fail = null; // highest passing / lowest failing value measured so far
            // Another episode of the same series already found its quality: check that one value once and keep it if
            // it still reaches the target, instead of searching again. A darker or busier episode that misses it
            // carries on with the normal search from there.
            string seriesKey = SeriesKey(m);
            int? seriesQ = Series != null && Series.Qualities.TryGetValue(seriesKey, out var sq) ? sq : null;
            if (seriesQ != null) log($"  Same series: checking the quality an earlier episode used ({seriesQ}).");
            int q = Math.Clamp(seriesQ ?? qDefault, qMin, qMax);
            for (int guard = 0; guard < 12; guard++)
            {
                var (vmaf, _) = await Evaluate(q);
                if (vmaf >= s.TargetVmaf) best = Math.Max(best ?? q, q);
                else fail = Math.Min(fail ?? q, q);
                if (seriesQ != null && step == 1 && best != null) break;
                if (best == qMax || fail == qMin) break;
                if (best is int p && fail is int f)
                {
                    if (f - p <= 1) break;
                    // Interpolate between the two measurements either side of the target.
                    double vp = results[p].Vmaf, vfail = results[f].Vmaf;
                    double cross = vp > vfail ? p + (vp - s.TargetVmaf) / (vp - vfail) * (f - p) : (p + f) / 2.0;
                    int g = (int)Math.Floor(cross);
                    if (g <= p) break; // the line says p + 1 would already miss the target
                    q = Math.Min(g, f - 1);
                }
                else
                {
                    // Only one side measured so far: extrapolate, using the measured slope once there are two points.
                    double slope = 0.6; // typical VMAF lost per quality step near 95
                    if (results.Count >= 2)
                    {
                        var pts = results.OrderBy(kv => Math.Abs(kv.Value.Vmaf - s.TargetVmaf)).Take(2).ToArray();
                        double measured = (pts[0].Value.Vmaf - pts[1].Value.Vmaf) / (pts[1].Key - pts[0].Key);
                        if (measured > 0.05) slope = measured;
                    }
                    double cross = q + (vmaf - s.TargetVmaf) / slope;
                    // Aim one step past the crossing so the next try most likely lands on the other side of it.
                    q = best != null
                        ? Math.Clamp((int)Math.Ceiling(cross) + 1, best.Value + 1, qMax)
                        : Math.Clamp((int)Math.Floor(cross) - 1, qMin, fail!.Value - 1);
                }
            }
            if (best == null)
            {
                best = qMin;
                if (!results.ContainsKey(qMin)) await Evaluate(qMin);
                log($"  Target not reachable even at the highest quality — using quality {qMin}.");
            }

            if (Series != null) lock (Series) { Series.Qualities[seriesKey] = best.Value; Series.Save(); }
            var chosen = results[best.Value];
            double sampledSeconds = len * refs.Count;
            long predicted = (long)(chosen.Bytes / sampledSeconds * Math.Max(m.Duration, len)) + m.AudioBytes;
            return (best.Value, chosen.Vmaf, predicted);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    static readonly Regex VmafScore = new(@"VMAF score[:=]\s*([0-9.]+)", RegexOptions.Compiled);

    /// <param name="start">Optional: measure only <paramref name="length"/> seconds from this point of both files.</param>
    /// <param name="refFilter">Optional filter for the reference, e.g. the deinterlacer the encode used.</param>
    internal static async Task<double> VmafAsync(string distorted, string reference, bool uhd, CancellationToken ct,
        double? start = null, double length = 1, string? refFilter = null, int subsample = 1, int? refStream = null)
    {
        // The 4K model is calibrated for UHD viewing; the default model is for 1080p.
        string model = uhd ? "vmaf_4k_v0.6.1" : "vmaf_v0.6.1";
        // Pair frames by index, not timestamp: container timestamp rounding can otherwise shift one input by a frame,
        // which makes VMAF compare neighbouring frames and wildly under-report quality.
        string graph = $"[0:v]format={CompareFormat},settb=AVTB,setpts=N[d];" +
                       $"[1:{(refStream is int rs ? rs.ToString(CultureInfo.InvariantCulture) : "v")}]{(refFilter != null ? refFilter + "," : "")}format={CompareFormat},settb=AVTB,setpts=N[r];" +
                       $"[d][r]libvmaf=model=version={model}:n_threads={Environment.ProcessorCount}" +
                       (subsample > 1 ? $":n_subsample={subsample}" : "");
        var window = start is double s
            ? new[] { "-ss", s.ToString("0.###", CultureInfo.InvariantCulture), "-t", length.ToString("0.###", CultureInfo.InvariantCulture) }
            : Array.Empty<string>();
        var args = new List<string> { "-hide_banner", "-nostdin" };
        args.AddRange(window);
        args.AddRange(new[] { "-i", distorted });
        args.AddRange(window);
        args.AddRange(new[] { "-i", reference, "-lavfi", graph, "-f", "null", "-" });
        var r = await Tools.FfmpegAsync(args, ct);
        var match = VmafScore.Match(r.Stderr);
        if (!match.Success) throw new Exception("Couldn't read VMAF score:\r\n" + Tools.Tail(r.Stderr, 5));
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    // ---------- ffmpeg argument building ----------

    List<string> VideoArgs(MediaInfo m, int q, string container)
    {
        string qs = q.ToString(CultureInfo.InvariantCulture);
        int gop = Math.Max(24, (int)Math.Round(m.Fps * 10));
        var a = new List<string>();
        switch (s.Codec)
        {
            case Codec.Av1:
                a.AddRange(new[]
                {
                    "-c:v", "libsvtav1", "-crf", qs,
                    "-preset", s.Speed switch { Speed.Fast => "8", Speed.Balanced => "6", _ => "4" },
                    "-g", gop.ToString(), "-pix_fmt", "yuv420p10le",
                });
                break;
            case Codec.X265:
                a.AddRange(new[]
                {
                    "-c:v", "libx265", "-crf", qs,
                    "-preset", s.Speed switch { Speed.Fast => "fast", Speed.Balanced => "slow", _ => "slower" },
                    "-pix_fmt", "yuv420p10le", "-x265-params", "log-level=error",
                });
                if (container == "mp4") a.AddRange(new[] { "-tag:v", "hvc1" });
                break;
            case Codec.Nvenc:
                a.AddRange(new[]
                {
                    "-c:v", "hevc_nvenc", "-preset", s.Speed == Speed.Fast ? "p5" : "p7", "-tune", "hq",
                    // Without an explicit high maxrate NVENC silently caps the bitrate and ignores -cq on detailed footage.
                    "-rc", "vbr", "-cq", qs, "-b:v", "0", "-maxrate", "500M", "-bufsize", "1000M",
                    "-spatial-aq", "1", "-temporal-aq", "1",
                    "-rc-lookahead", "32", "-pix_fmt", "p010le", "-profile:v", "main10",
                });
                if (s.Speed == Speed.Best) a.AddRange(new[] { "-multipass", "fullres" });
                if (container == "mp4") a.AddRange(new[] { "-tag:v", "hvc1" });
                break;
        }
        a.AddRange(ColorArgs(m));
        return a;
    }

    List<string> LosslessArgs(MediaInfo m, bool ffv1)
    {
        var a = ffv1
            ? new List<string> { "-c:v", "ffv1", "-level", "3", "-g", "1", "-slices", "16", "-slicecrc", "1" }
            : new List<string> { "-c:v", "libx265", "-preset", "medium", "-x265-params", "lossless=1:log-level=error", "-pix_fmt", m.PixFmt };
        if (!ffv1 && s.Container == "mp4") a.AddRange(new[] { "-tag:v", "hvc1" });
        a.AddRange(ColorArgs(m));
        return a;
    }

    static IEnumerable<string> ColorArgs(MediaInfo m)
    {
        if (m.Primaries != null) { yield return "-color_primaries"; yield return m.Primaries; }
        if (m.Transfer != null) { yield return "-color_trc"; yield return m.Transfer; }
        if (m.Matrix != null) { yield return "-colorspace"; yield return m.Matrix; }
        if (m.Range != null) { yield return "-color_range"; yield return m.Range; }
    }

    /// <summary>Audio, subtitles and attachments are copied untouched (never re-compressed).</summary>
    IEnumerable<string> OtherStreamArgs(MediaInfo m, string container, int input)
    {
        var a = new List<string>();
        if (container == "mkv")
        {
            a.AddRange(new[] { "-map", $"{input}:a?", "-map", $"{input}:s?", "-map", $"{input}:t?", "-c:a", "copy", "-c:s", "copy", "-c:t", "copy" });
            return a;
        }

        // MP4 can't hold every audio/subtitle format.
        a.AddRange(new[] { "-map", $"{input}:a?" });
        for (int i = 0; i < m.Audio.Count; i++)
        {
            if (Mp4Audio.Contains(m.Audio[i].Codec))
                a.AddRange(new[] { $"-c:a:{i}", "copy" });
            else
            {
                a.AddRange(new[] { $"-c:a:{i}", "flac" });
                log($"  Audio track {i + 1} ({m.Audio[i].Codec}) isn't MP4-compatible; converting to FLAC (lossless).");
            }
        }
        int sOut = 0;
        foreach (var (index, codec) in m.Subtitles)
        {
            if (TextSubs.Contains(codec))
            {
                a.AddRange(new[] { "-map", $"{input}:{index}", $"-c:s:{sOut++}", "mov_text" });
            }
            else log($"  Subtitle track ({codec}) can't go in MP4 and was left out — choose MKV to keep it.");
        }
        a.AddRange(new[] { "-strict", "-2" });
        return a;
    }

    /// <summary>Tag in every output naming its source, so a same-named video from another folder isn't mistaken for done.</summary>
    const string SourceTag = "VIDEOSQUEEZE_SOURCE";

    /// <summary>Identifies a source file without writing its path into the output.</summary>
    internal static string SourceId(string src) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{Path.GetFullPath(src).ToUpperInvariant()}|{new FileInfo(src).Length}")))[..16];

    /// <summary>
    /// The earlier compressed copy of <paramref name="src"/>, if there is one: "name_squeezed*" next to it, or in
    /// <paramref name="outputFolder"/> carrying its <see cref="SourceTag"/>. A shared output folder can hold same-named
    /// copies of videos from other folders, so there the name alone isn't enough.
    /// </summary>
    internal static async Task<string?> FindOutputAsync(string src, string outputFolder, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(src) + "_squeezed";
        string own = Path.GetDirectoryName(src) ?? "";
        string id = SourceId(src);
        var dirs = new[] { own, outputFolder.Trim() }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var f in dirs.SelectMany(d => Directory.EnumerateFiles(d, name + "*"))
                              .Where(f => Path.GetExtension(f) is ".mkv" or ".mp4")
                              .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var tag = (await Tools.RunAsync(Tools.Ffprobe, new[]
            {
                "-v", "error", "-show_entries", $"format_tags={SourceTag}", "-of", "default=nw=1:nk=1", f,
            }, ct, collectStdout: true)).Stdout.Trim();
            // Untagged = made before tagging existed: trust it only next to its source, where names are unique.
            if (tag == id || (tag == "" && string.Equals(Path.GetDirectoryName(f), own, StringComparison.OrdinalIgnoreCase))) return f;
        }
        return null;
    }

    string OutputPath(string src, string container)
    {
        var dir = string.IsNullOrWhiteSpace(s.OutputFolder) ? Path.GetDirectoryName(src)! : s.OutputFolder;
        Directory.CreateDirectory(dir);
        var name = Path.GetFileNameWithoutExtension(src) + "_squeezed";
        var path = Path.Combine(dir, $"{name}.{container}");
        // Same-named videos from different folders can share a "Save to" folder: skip names an unfinished encode will use.
        for (int i = 2; File.Exists(path) || File.Exists(path + ".part") || ResumeStore.Claims(path); i++)
            path = Path.Combine(dir, $"{name} ({i}).{container}");
        return path;
    }
}
