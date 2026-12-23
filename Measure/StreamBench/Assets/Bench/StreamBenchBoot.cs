using System;
using System.Globalization;
using Brian.FrameVideo;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Reads the command line, sets the cache's limit, then loads the video's scene.</summary>
/// <remarks>The limit has to be set before any surface opens a reader.</remarks>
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
    /// <summary>The video to play, ember or sunrise, from -video.</summary>
    public static string video = "ember";

    /// <summary>Names the output files, from -benchLabel.</summary>
    public static string label = "bench";

    /// <summary>The largest stream file, in bytes, that the cache loads for an Auto video, from -cacheLimit.</summary>
    /// <remarks>0 plays Auto videos from disk. A negative value keeps the project's limit.</remarks>
    public static long cacheLimit = -1;

    /// <summary>True for -heapProbe, which measures the managed heap instead of playing the two loops.</summary>
    public static bool isHeapProbe;

    /// <summary>True for -heapDiagnose, a heap probe that also checks whether the earlier loads' bytes are still alive.</summary>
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
