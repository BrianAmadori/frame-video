using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Brian.FrameVideo;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

/// <summary>Plays ten surfaces of one video for two loops, and writes what each frame cost.</summary>
/// <remarks>
/// The surfaces start a tenth of the video apart. Runs first in every frame, so each row describes the whole frame before it.
/// With -heapProbe, loads the video twenty times instead and records the managed heap after each load.
/// -heapDiagnose adds a full collection to each cycle and checks whether the earlier loads' bytes are still alive.
/// </remarks>
[DefaultExecutionOrder(-1000)]
public class StreamBench : MonoBehaviour
{
    const double HitchMs = 50;
    const int HeapCycles = 20;
    const int GarbageBytesPerFrame = 1024 * 1024;

    /// <summary>The ten surfaces, inactive in the scene until the bench enables them.</summary>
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

        // Time this, because enabling a surface reads and uploads its start frame.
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

            // Seek to the frame that already shows, so the surface doesn't read a new one.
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

        // Use the previous delta, because the late frames come from that step.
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

    /// <summary>Loads the video twenty times, and records the managed heap after each load.</summary>
    /// <remarks>
    /// Each cycle disables the ten surfaces, waits 10 frames, enables them, and waits up to 600 frames for the load to end.
    /// Allocates 1 MB of garbage every frame.
    /// </remarks>
    IEnumerator ProbeHeap()
    {
        StartCoroutine(MakeGarbage());

        StringBuilder text = new StringBuilder();
        text.AppendLine($"label: {StreamBenchArgs.label}");
        text.AppendLine($"video: {StreamBenchArgs.video}");
        text.AppendLine($"streamBytes: {streamBytes}");
        text.AppendLine($"cacheLimit: {FrameVideoStreamCache.maxStreamSize}");

        HeapDiagnosis diagnosis = StreamBenchArgs.isHeapDiagnose ? new HeapDiagnosis(streamPath, surfaces) : null;
        if (diagnosis != null)
        {
            text.AppendLine("diagnose: on. After each cycle's figures: a full collection, then the heap again and the earlier loads' bytes.");
            if (diagnosis.missing != null)
                text.AppendLine($"diagnose: can't see the cache's internals, missing {diagnosis.missing}. The weak-reference columns read -1.");

            text.AppendLine("cycle,loaded,monoHeapBytes,monoUsedBytes,heapAfterCollect,usedAfterCollect,previousBytesAlive,oldBytesAlive,oldHandlesAlive,entries,heldBytes");
        }
        else
            text.AppendLine("cycle,loaded,monoHeapBytes,monoUsedBytes");

        long firstHeap = 0;
        long lastHeap = 0;
        long firstUsed = 0;
        long lastUsed = 0;
        long firstHeapAfterCollect = 0;
        long lastHeapAfterCollect = 0;
        long firstUsedAfterCollect = 0;
        long lastUsedAfterCollect = 0;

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
            lastUsed = Profiler.GetMonoUsedSizeLong();
            if (cycle == 1)
            {
                firstHeap = lastHeap;
                firstUsed = lastUsed;
            }

            if (diagnosis == null)
            {
                text.AppendLine($"{cycle},{isLoaded},{lastHeap},{lastUsed}");
                continue;
            }

            HeapDiagnosis.CollectAll();
            lastHeapAfterCollect = Profiler.GetMonoHeapSizeLong();
            lastUsedAfterCollect = Profiler.GetMonoUsedSizeLong();
            if (cycle == 1)
            {
                firstHeapAfterCollect = lastHeapAfterCollect;
                firstUsedAfterCollect = lastUsedAfterCollect;
            }

            // Check the earlier cycles first, because the open surfaces still use this cycle's bytes.
            HeapDiagnosis.Check check = diagnosis.CheckOld();
            text.AppendLine($"{cycle},{isLoaded},{lastHeap},{lastUsed},{lastHeapAfterCollect},{lastUsedAfterCollect},"
                + $"{check.previousBytesAlive},{check.oldBytesAlive},{check.oldHandlesAlive},{check.entries},{FrameVideoStreamCache.heldBytes}");

            if (check.oldBytesAlive > 0 || check.oldHandlesAlive > 0)
                foreach (string line in diagnosis.DescribeHolders())
                    text.AppendLine("# " + line);

            diagnosis.Track(cycle);
        }

        long growth = lastHeap - firstHeap;
        text.AppendLine($"growth after cycle 1: {growth} bytes, {(double)growth / streamBytes:0.00} stream sizes");
        text.AppendLine($"used growth after cycle 1: {lastUsed - firstUsed} bytes, {(double)(lastUsed - firstUsed) / streamBytes:0.00} stream sizes");
        if (diagnosis != null)
        {
            long heapAfter = lastHeapAfterCollect - firstHeapAfterCollect;
            long usedAfter = lastUsedAfterCollect - firstUsedAfterCollect;
            text.AppendLine($"after a full collection: heap growth {heapAfter} bytes, {(double)heapAfter / streamBytes:0.00} stream sizes; "
                + $"used growth {usedAfter} bytes, {(double)usedAfter / streamBytes:0.00} stream sizes");
            text.AppendLine($"earlier loads' bytes still alive after the last collection: {diagnosis.lastOldBytesAlive} of {HeapCycles - 1}");
        }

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

/// <summary>Counts the loads whose bytes and handles are still alive after a full collection, for -heapDiagnose.</summary>
/// <remarks>
/// Keeps weak references to them. Reads the cache's table and the shared bytes through reflection, because they are internal to the package.
/// </remarks>
sealed class HeapDiagnosis
{
    const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public struct Check
    {
        public int previousBytesAlive;  // 1 if the previous cycle's bytes are alive, 0 if not, -1 if unknown
        public int oldBytesAlive;       // earlier cycles whose bytes are alive, or -1
        public int oldHandlesAlive;     // earlier cycles whose handle is alive, or -1
        public int entries;             // handles in the cache's table, or -1
    }

    struct Tracked
    {
        public int cycle;
        public WeakReference bytes;
        public WeakReference handle;
    }

    readonly string fileName;
    readonly FrameVideoSurface[] surfaces;
    readonly List<Tracked> tracked = new List<Tracked>();

    readonly object gate;
    readonly IDictionary entries;
    readonly FieldInfo bytesField;
    readonly FieldInfo readerCountField;
    readonly FieldInfo isInTableField;
    readonly PropertyInfo pathProperty;
    readonly FieldInfo surfaceReaderField;
    readonly FieldInfo readerStreamField;
    readonly FieldInfo sharedStreamHandleField;

    /// <summary>The members that reflection couldn't find, or null when it found them all.</summary>
    public readonly string missing;

    /// <summary>How many earlier cycles still had their bytes on the last <see cref="CheckOld"/>.</summary>
    public int lastOldBytesAlive;

    public HeapDiagnosis(string streamPath, FrameVideoSurface[] surfaces)
    {
        fileName = Path.GetFileName(streamPath);
        this.surfaces = surfaces;

        Type cache = typeof(FrameVideoStreamCache);
        Type shared = cache.Assembly.GetType("Brian.FrameVideo.FrameVideoSharedStream");
        Type sharedStream = cache.GetNestedType("SharedStream", BindingFlags.Public | BindingFlags.NonPublic);

        gate = cache.GetField("Gate", StaticFields)?.GetValue(null);
        entries = cache.GetField("Entries", StaticFields)?.GetValue(null) as IDictionary;
        bytesField = shared?.GetField("bytesValue", InstanceFields);
        readerCountField = shared?.GetField("readerCount", InstanceFields);
        isInTableField = shared?.GetField("isInTable", InstanceFields);
        pathProperty = shared?.GetProperty("path", InstanceFields);
        surfaceReaderField = typeof(FrameVideoSurface).GetField("reader", InstanceFields);
        readerStreamField = typeof(FrameVideoReader).GetField("stream", InstanceFields);
        sharedStreamHandleField = sharedStream?.GetField("shared", InstanceFields);

        var names = new List<string>();
        if (gate == null) names.Add("FrameVideoStreamCache.Gate");
        if (entries == null) names.Add("FrameVideoStreamCache.Entries");
        if (bytesField == null) names.Add("FrameVideoSharedStream.bytesValue");
        if (readerCountField == null) names.Add("FrameVideoSharedStream.readerCount");
        if (isInTableField == null) names.Add("FrameVideoSharedStream.isInTable");
        if (pathProperty == null) names.Add("FrameVideoSharedStream.path");
        if (surfaceReaderField == null) names.Add("FrameVideoSurface.reader");
        if (readerStreamField == null) names.Add("FrameVideoReader.stream");
        if (sharedStreamHandleField == null) names.Add("FrameVideoStreamCache.SharedStream.shared");
        missing = names.Count > 0 ? string.Join(", ", names) : null;
    }

    bool canSeeCache => gate != null && entries != null && bytesField != null && pathProperty != null;

    /// <summary>Runs a full, blocking collection, and another one after the finalizers.</summary>
    public static void CollectAll()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>Counts the earlier cycles whose bytes and handles are still alive. Call it after <see cref="CollectAll"/>.</summary>
    public Check CheckOld()
    {
        Check check = new Check { previousBytesAlive = -1, oldBytesAlive = -1, oldHandlesAlive = -1, entries = -1 };
        if (!canSeeCache)
            return check;

        check.oldBytesAlive = tracked.Count(t => t.bytes != null && t.bytes.IsAlive);
        check.oldHandlesAlive = tracked.Count(t => t.handle.IsAlive);
        if (tracked.Count > 0)
        {
            Tracked previous = tracked[tracked.Count - 1];
            check.previousBytesAlive = previous.bytes != null && previous.bytes.IsAlive ? 1 : 0;
        }

        lock (gate)
            check.entries = entries.Count;

        lastOldBytesAlive = check.oldBytesAlive;
        return check;
    }

    /// <summary>Tracks the current load's handle and bytes with weak references.</summary>
    /// <remarks>Must not be inlined, or its strong references could stay in the coroutine's state and keep them alive.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Track(int cycle)
    {
        if (!canSeeCache)
            return;

        object handle = FindHandle();
        if (handle == null)
            return;

        object bytes = bytesField.GetValue(handle);
        tracked.Add(new Tracked
        {
            cycle = cycle,
            bytes = bytes != null ? new WeakReference(bytes) : null,
            handle = new WeakReference(handle),
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object FindHandle()
    {
        lock (gate)
        {
            foreach (object handle in entries.Values)
                if (string.Equals(Path.GetFileName((string)pathProperty.GetValue(handle)), fileName, StringComparison.OrdinalIgnoreCase))
                    return handle;
        }

        return null;
    }

    /// <summary>Describes what might keep the earlier loads alive: the table's handles, the surfaces' open streams, and the loads still alive.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IEnumerable<string> DescribeHolders()
    {
        var lines = new List<string>();

        lock (gate)
        {
            lines.Add($"table: {entries.Count} handles, heldBytes {FrameVideoStreamCache.heldBytes}");
            foreach (object handle in entries.Values)
                lines.Add($"  handle {Path.GetFileName((string)pathProperty.GetValue(handle))}: readers {readerCountField?.GetValue(handle)}, "
                    + $"in table {isInTableField?.GetValue(handle)}, loaded {bytesField.GetValue(handle) != null}, {WhichCycle(handle)}");
        }

        for (int k = 0; k < surfaces.Length; k++)
        {
            object reader = surfaceReaderField?.GetValue(surfaces[k]);
            object stream = reader != null ? readerStreamField?.GetValue(reader) : null;
            object handle = stream != null && sharedStreamHandleField != null && sharedStreamHandleField.DeclaringType.IsInstanceOfType(stream)
                ? sharedStreamHandleField.GetValue(stream)
                : null;

            string streamText = stream == null ? "no open stream" : handle == null ? stream.GetType().Name : $"shared stream on {WhichCycle(handle)}";
            lines.Add($"  surface {k}: active {surfaces[k].isActiveAndEnabled}, reader {(reader != null ? "open" : "none")}, {streamText}");
        }

        foreach (Tracked old in tracked)
        {
            object handle = old.handle.Target;
            bool isBytesAlive = old.bytes != null && old.bytes.IsAlive;
            if (handle == null && !isBytesAlive)
                continue;

            string handleText = handle == null
                ? "handle collected, so something else holds the bytes"
                : $"handle alive: readers {readerCountField?.GetValue(handle)}, in table {isInTableField?.GetValue(handle)}, "
                    + $"still points at its bytes {bytesField.GetValue(handle) != null}";
            lines.Add($"  cycle {old.cycle}'s load: bytes alive {isBytesAlive}, {handleText}");
        }

        return lines;
    }

    string WhichCycle(object handle)
    {
        foreach (Tracked old in tracked)
            if (ReferenceEquals(old.handle.Target, handle))
                return $"cycle {old.cycle}'s load";

        return "the current load";
    }
}
