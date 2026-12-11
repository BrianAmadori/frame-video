using System;
using System.Globalization;
using Brian.FrameVideo;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// The first scene's only object. Reads the command line, sets the cache before any surface opens a reader, then loads the video's scene.
/// </summary>
public class StreamBenchBoot : MonoBehaviour
{
    void Start()
    {
        StreamBenchArgs.Read();

        if (StreamBenchArgs.cacheLimit >= 0)
            FrameVideoStreamCache.maxStreamSize = StreamBenchArgs.cacheLimit;

        SceneManager.LoadScene(StreamBenchArgs.video == "sunrise" ? "StreamBench_Sunrise" : "StreamBench_Ember");
    }
}

/// <summary>The bench's command line.</summary>
public static class StreamBenchArgs
{
    /// <summary>ember or sunrise, from -video.</summary>
    public static string video = "ember";

    /// <summary>Names the output files, from -benchLabel.</summary>
    public static string label = "bench";

    /// <summary>The cache's largest shared file in bytes, from -cacheLimit. -1 keeps the default. 0 turns the cache off.</summary>
    public static long cacheLimit = -1;

    /// <summary>True for -heapProbe: load cycles that measure the managed heap, instead of the two timed loops.</summary>
    public static bool isHeapProbe;

    /// <summary>
    /// True for -heapDiagnose, which also turns on the heap probe: a full collection after each cycle, then a check of whether the
    /// earlier loads' bytes are still alive.
    /// </summary>
    public static bool isHeapDiagnose;

    public static void Read()
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string next = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "-video":
                    video = next?.ToLowerInvariant() ?? video;
                    break;
                case "-benchLabel":
                    label = next ?? label;
                    break;
                case "-cacheLimit":
                    if (next != null)
                        cacheLimit = long.Parse(next, CultureInfo.InvariantCulture);
                    break;
                case "-heapProbe":
                    isHeapProbe = true;
                    break;
                case "-heapDiagnose":
                    isHeapProbe = true;
                    isHeapDiagnose = true;
                    break;
            }
        }
    }
}
