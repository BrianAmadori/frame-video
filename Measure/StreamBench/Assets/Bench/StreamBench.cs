using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Brian.FrameVideo;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

/// <summary>
/// Plays ten surfaces of one video, each a tenth of the video apart, for two loops, and writes what each frame cost.
/// Runs first in every frame, so each row it writes describes the whole frame before.
/// With -heapProbe it instead loads the video twenty times and records the managed heap after each load.
/// </summary>
[DefaultExecutionOrder(-1000)]
public class StreamBench : MonoBehaviour
{
    const double HitchMs = 50;
    const int HeapCycles = 20;
    const int GarbageBytesPerFrame = 1024 * 1024;

    /// <summary>The ten surfaces, inactive in the scene until <see cref="Start"/> enables them.</summary>
    public FrameVideoSurface[] surfaces;

    /// <summary>Surface k starts at frame step * k.</summary>
    public int step;

    struct Row
    {
        public double time;
        public int loop;
        public double deltaMs;
        public double takeMs;
        public double uploadMs;
        public int late;
        public int lateAtStart;
    }

    readonly List<Row> rows = new List<Row>();
    readonly List<string> warnings = new List<string>();

    ProfilerRecorder takeRecorder;
    ProfilerRecorder uploadRecorder;

    bool[] hasStartLate;
    bool[] hasFirstFrame;
    int lateSinceRow;
    int lateAtStartSinceRow;

    string streamPath;
    long streamBytes;
    double length;
    double startTime;
    double previousDeltaMs = -1;
    bool isRunning;
    double firstFramesMs;
    int loadedCountAtStart;
    double loadEndMs = -1;
    byte[] garbage;

    void Awake()
    {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = 60;

        takeRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "FrameVideo.Take");
        uploadRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "FrameVideo.Upload");

        hasStartLate = new bool[surfaces.Length];
        hasFirstFrame = new bool[surfaces.Length];

        for (int k = 0; k < surfaces.Length; k++)
        {
            int index = k;
            surfaces[k].OnFrameReadLate += (s, frame) => RecordLate(index);
            surfaces[k].OnFrameChanged += (s, frame) => RecordFirstFrame(index, frame);
        }
    }

    void OnDestroy()
    {
        takeRecorder.Dispose();
        uploadRecorder.Dispose();
    }

    void Start()
    {
        FrameVideo video = surfaces[0].video;
        streamPath = video.streamPath;
        streamBytes = new FileInfo(streamPath).Length;
        length = video.length;
        loadedCountAtStart = FrameVideoStreamCache.loadedCount;

        if (StreamBenchArgs.isHeapProbe)
        {
            StartCoroutine(ProbeHeap());
            return;
        }

        // Enabling a surface shows the frame at its serialized time at once: its start frame, read and uploaded here.
        Stopwatch watch = Stopwatch.StartNew();
        EnableSurfaces();
        firstFramesMs = watch.Elapsed.TotalMilliseconds;

        PlaySurfaces();
        startTime = Time.realtimeSinceStartupAsDouble;
        isRunning = true;
    }

    void EnableSurfaces()
    {
        foreach (FrameVideoSurface surface in surfaces)
            surface.gameObject.SetActive(true);
    }

    void PlaySurfaces()
    {
        for (int k = 0; k < surfaces.Length; k++)
        {
            FrameVideoSurface surface = surfaces[k];

            // The same time the surface already shows, so the seek reads nothing new.
            surface.playbackTime = (k * step + 0.5) / surface.video.framesPerSecond;
            surface.Play();
        }
    }

    void RecordLate(int index)
    {
        if (!hasStartLate[index])
        {
            hasStartLate[index] = true;
            lateAtStartSinceRow++;
        }

        lateSinceRow++;
    }

    void RecordFirstFrame(int index, int frame)
    {
        if (hasFirstFrame[index])
            return;

        hasFirstFrame[index] = true;
        if (frame != step * index)
            warnings.Add($"Surface {index} first showed frame {frame}, not its start frame {step * index}.");
    }

    void Update()
    {
        if (!isRunning)
            return;

        double time = Time.realtimeSinceStartupAsDouble - startTime;
        if (loadEndMs < 0 && FrameVideoStreamCache.loadedCount > loadedCountAtStart)
            loadEndMs = time * 1000;

        // This frame's delta is the time the surfaces step this frame, so it goes with the late frames the next row counts.
        if (previousDeltaMs >= 0)
        {
            rows.Add(new Row
            {
                time = time,
                loop = (int)(time / length),
                deltaMs = previousDeltaMs,
                takeMs = takeRecorder.LastValue / 1e6,
                uploadMs = uploadRecorder.LastValue / 1e6,
                late = lateSinceRow,
                lateAtStart = lateAtStartSinceRow,
            });

            lateSinceRow = 0;
            lateAtStartSinceRow = 0;
        }

        previousDeltaMs = Time.unscaledDeltaTime * 1000.0;

        if (time >= 2 * length)
        {
            isRunning = false;
            WriteResults();
            Application.Quit();
        }
    }

    void WriteResults()
    {
        string folder = Path.GetDirectoryName(Application.dataPath);
        string label = StreamBenchArgs.label;

        StringBuilder csv = new StringBuilder("time,loop,deltaMs,takeMs,uploadMs,late,lateAtStart\n");
        foreach (Row row in rows)
            csv.AppendLine(string.Join(",", F(row.time), row.loop, F(row.deltaMs), F(row.takeMs), F(row.uploadMs), row.late, row.lateAtStart));

        File.WriteAllText(Path.Combine(folder, $"bench-{label}.csv"), csv.ToString());

        StringBuilder text = new StringBuilder();
        foreach (string warning in warnings)
            text.AppendLine("WARNING: " + warning);

        text.AppendLine($"label: {label}");
        text.AppendLine($"video: {StreamBenchArgs.video}");
        text.AppendLine($"streamBytes: {streamBytes}");
        text.AppendLine($"cacheLimit: {FrameVideoStreamCache.maxStreamSize}");
        text.AppendLine($"loadCount: {FrameVideoStreamCache.loadCount}");
        text.AppendLine($"loadedCount: {FrameVideoStreamCache.loadedCount - loadedCountAtStart}");
        text.AppendLine($"heldBytes: {FrameVideoStreamCache.heldBytes}");
        text.AppendLine($"loadEndMs: {(loadEndMs < 0 ? "none" : F(loadEndMs))}");
        text.AppendLine($"firstFramesMs (enabling ten surfaces): {F(firstFramesMs)}");
        text.AppendLine($"firstRowTakeMs: {(rows.Count > 0 ? F(rows[0].takeMs) : "none")}");
        text.AppendLine($"monoUsedBytes: {Profiler.GetMonoUsedSizeLong()}");
        text.AppendLine($"monoHeapBytes: {Profiler.GetMonoHeapSizeLong()}");

        for (int loop = 0; loop < 2; loop++)
        {
            List<Row> loopRows = rows.Where(r => r.loop == loop).ToList();
            List<Row> afterHitch = loopRows.Where(r => r.deltaMs > HitchMs).ToList();
            List<Row> plain = loopRows.Where(r => r.deltaMs <= HitchMs).ToList();

            text.AppendLine();
            text.AppendLine($"loop {loop + 1}: {loopRows.Count} frames");
            text.AppendLine($"  late, without start frames or hitches: {plain.Sum(r => r.late - r.lateAtStart)}");
            text.AppendLine($"  late at start: {loopRows.Sum(r => r.lateAtStart)}");
            text.AppendLine($"  late in the first second, without start frames or hitches: {plain.Where(r => r.time - loop * length < 1).Sum(r => r.late - r.lateAtStart)}");
            text.AppendLine($"  late after a hitch over {HitchMs} ms: {afterHitch.Sum(r => r.late - r.lateAtStart)} in {afterHitch.Count} hitches");
            if (loadEndMs >= 0)
                text.AppendLine($"  late after loadEndMs, without start frames or hitches: {plain.Where(r => r.time * 1000 >= loadEndMs).Sum(r => r.late - r.lateAtStart)}");

            text.AppendLine($"  deltaMs: {Stats(loopRows.Select(r => r.deltaMs))}");
            text.AppendLine($"  takeMs: {Stats(loopRows.Select(r => r.takeMs))}");
            text.AppendLine($"  uploadMs: {Stats(loopRows.Select(r => r.uploadMs))}");
        }

        File.WriteAllText(Path.Combine(folder, $"bench-{label}.txt"), text.ToString());
        Debug.Log("StreamBench wrote bench-" + label);
    }

    /// <summary>
    /// Twenty cycles of: disable the ten surfaces, wait 10 frames, enable them, wait for the load to end. Allocates 1 MB of garbage
    /// every frame throughout, and records the managed heap after each cycle.
    /// </summary>
    IEnumerator ProbeHeap()
    {
        StartCoroutine(MakeGarbage());

        StringBuilder text = new StringBuilder();
        text.AppendLine($"label: {StreamBenchArgs.label}");
        text.AppendLine($"video: {StreamBenchArgs.video}");
        text.AppendLine($"streamBytes: {streamBytes}");
        text.AppendLine($"cacheLimit: {FrameVideoStreamCache.maxStreamSize}");
        text.AppendLine("cycle,loaded,monoHeapBytes,monoUsedBytes");

        long firstHeap = 0;
        long lastHeap = 0;

        for (int cycle = 1; cycle <= HeapCycles; cycle++)
        {
            foreach (FrameVideoSurface surface in surfaces)
                surface.gameObject.SetActive(false);

            for (int i = 0; i < 10; i++)
                yield return null;

            int loadedBefore = FrameVideoStreamCache.loadedCount;
            EnableSurfaces();
            PlaySurfaces();

            bool isLoaded = false;
            for (int i = 0; i < 600 && !isLoaded; i++)
            {
                yield return null;
                isLoaded = FrameVideoStreamCache.loadedCount > loadedBefore;
            }

            lastHeap = Profiler.GetMonoHeapSizeLong();
            if (cycle == 1)
                firstHeap = lastHeap;

            text.AppendLine($"{cycle},{isLoaded},{lastHeap},{Profiler.GetMonoUsedSizeLong()}");
        }

        long growth = lastHeap - firstHeap;
        text.AppendLine($"growth after cycle 1: {growth} bytes, {(double)growth / streamBytes:0.00} stream sizes");
        text.AppendLine(growth <= 2 * streamBytes ? "PASS: within two stream sizes" : "FAIL: more than two stream sizes");

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.dataPath), $"bench-{StreamBenchArgs.label}.txt"), text.ToString());
        Debug.Log("StreamBench wrote bench-" + StreamBenchArgs.label);
        Application.Quit();
    }

    IEnumerator MakeGarbage()
    {
        while (true)
        {
            garbage = new byte[GarbageBytesPerFrame];
            garbage[garbage.Length - 1] = 1;
            yield return null;
        }
    }

    static string Stats(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
            return "none";

        double p95 = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
        return $"mean {F(sorted.Average())}, p95 {F(p95)}, max {F(sorted[sorted.Length - 1])}";
    }

    static string F(double value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
