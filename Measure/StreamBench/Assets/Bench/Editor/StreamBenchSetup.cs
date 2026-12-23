using System.IO;
using Brian.FrameVideo;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>Creates the bench's scenes and builds its Windows player, from the menu or with -executeMethod.</summary>
public static class StreamBenchSetup
{
    const string Folder = "Assets/Bench/Generated";
    const string BootScene = Folder + "/StreamBench_Boot.unity";
    const string MaterialPath = Folder + "/BenchUnlit.mat";
    const int SurfaceCount = 10;

    static readonly (string name, string videoPath)[] Videos =
    {
        ("Ember", "Assets/Videos/Ember.mp4"),
        ("Sunrise", "Assets/Videos/Sunrise.mp4"),
    };

    [MenuItem("Stream Bench/Create Scenes")]
    public static void CreateScenes()
    {
        Directory.CreateDirectory(Folder);

        Material material = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
        if (material == null)
        {
            material = new Material(Shader.Find("Unlit/Texture"));
            AssetDatabase.CreateAsset(material, MaterialPath);
        }

        var boot = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("Boot", typeof(StreamBenchBoot));
        AddCamera();
        EditorSceneManager.SaveScene(boot, BootScene);

        foreach ((string name, string videoPath) in Videos)
        {
            FrameVideo video = BakedVideo(videoPath);
            int step = video.frameCount / SurfaceCount;

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AddCamera();

            FrameVideoSurface[] surfaces = new FrameVideoSurface[SurfaceCount];
            for (int k = 0; k < SurfaceCount; k++)
            {
                GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = $"Surface {k}";
                Object.DestroyImmediate(quad.GetComponent<Collider>());
                quad.transform.position = new Vector3((k % 5 - 2) * 1.7f, k < 5 ? 1f : -1f, 0);
                quad.transform.localScale = new Vector3(1.6f, 1.6f * video.height / Mathf.Max(1, video.width), 1);
                quad.GetComponent<MeshRenderer>().sharedMaterial = material;

                FrameVideoSurface surface = quad.AddComponent<FrameVideoSurface>();
                surface.video = video;
                surface.playOnEnable = false;
                surface.textureProperty = "_MainTex";

                // Use the middle of the start frame, or rounding could pick the frame before.
                surface.time = (step * k + 0.5f) / video.framesPerSecond;
                surfaces[k] = surface;

                // Keep it inactive, because StreamBench enables the surfaces to time their first frames.
                quad.SetActive(false);
            }

            StreamBench bench = new GameObject("StreamBench").AddComponent<StreamBench>();
            bench.surfaces = surfaces;
            bench.step = step;

            EditorSceneManager.SaveScene(scene, ScenePath(name));
        }

        AssetDatabase.SaveAssets();
    }

    [MenuItem("Stream Bench/Build Mono")]
    public static void Build()
    {
        BuildWith(ScriptingImplementation.Mono2x, "Build/StreamBench.exe");
    }

    [MenuItem("Stream Bench/Build IL2CPP")]
    public static void BuildIl2cpp()
    {
        BuildWith(ScriptingImplementation.IL2CPP, "Build-il2cpp/StreamBench.exe");
    }

    static void BuildWith(ScriptingImplementation backend, string location)
    {
        CreateScenes();

        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, backend);
        PlayerSettings.runInBackground = true;
        PlayerSettings.visibleInBackground = true;
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        PlayerSettings.defaultScreenWidth = 1280;
        PlayerSettings.defaultScreenHeight = 720;
        PlayerSettings.resizableWindow = true;
        PlayerSettings.usePlayerLog = true;

        BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { BootScene, ScenePath("Ember"), ScenePath("Sunrise") },
            target = BuildTarget.StandaloneWindows64,
            targetGroup = BuildTargetGroup.Standalone,
            options = BuildOptions.Development,
            locationPathName = location,
        });

        Debug.Log($"StreamBench build {backend}: {report.summary.result}, {report.summary.totalErrors} errors");
        if (Application.isBatchMode)
            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }

    static string ScenePath(string name)
    {
        return $"{Folder}/StreamBench_{name}.unity";
    }

    static void AddCamera()
    {
        Camera camera = new GameObject("Camera").AddComponent<Camera>();
        camera.transform.position = new Vector3(0, 0, -10);
        camera.orthographic = true;
        camera.orthographicSize = 2.2f;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
    }

    /// <summary>Returns the video at <paramref name="videoPath"/>, and bakes it first when its import didn't.</summary>
    /// <remarks>Throws when it still isn't baked or doesn't loop.</remarks>
    static FrameVideo BakedVideo(string videoPath)
    {
        FrameVideo video = AssetDatabase.LoadAssetAtPath<FrameVideo>(videoPath);
        if (video == null || !video.isBaked)
            video = FrameVideoImports.ImportAndBake(videoPath, false);

        if (video == null || !video.isBaked)
            throw new System.InvalidOperationException($"{videoPath} isn't baked. Run Setup-StreamBench.ps1, and check ffmpeg in Preferences > Frame Video.");

        if (video.wrap != FrameVideoWrap.Loop)
            throw new System.InvalidOperationException($"{videoPath} doesn't loop. Setup-StreamBench.ps1 sets wrap: 1 in its .meta.");

        Debug.Log($"StreamBench video {videoPath}: {video.frameCount} frames, {video.width}x{video.height}, {video.framesPerSecond} fps, stream {new FileInfo(video.streamPath).Length} bytes");
        return video;
    }
}
