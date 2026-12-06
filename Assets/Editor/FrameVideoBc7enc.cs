using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the bc7enc_rdo executable that compresses the bake's chunks on every CPU core, and installs a pinned build of it.
    /// It looks, in order, at the path set in Preferences > Frame Video, at the install folder, then at the PATH.
    /// The builds come from this package's own GitHub release, made by its build-bc7enc workflow from a pinned upstream commit.
    /// Without bc7enc_rdo, the bake compresses with Unity's compressor instead, which is slower and gives the same kind of frames.
    /// It runs only in the editor and never ships with the game.
    /// </summary>
    public static class FrameVideoBc7enc
    {
        /// <summary>The upstream bc7enc_rdo commit the builds come from.</summary>
        public const string Version = "b9438627eef73a1157e84201b6fa6eb2ffd6d9f0";

        /// <summary>Which build of <see cref="Version"/> the release holds. It goes up when the workflow builds the same commit differently.</summary>
        public const string Build = "2";

        /// <summary>The release the builds come from, which also names the install folder.</summary>
        const string ReleaseName = "bc7enc-" + Version + "-" + Build;

        const string ReleaseUrl = "https://github.com/BrianAmadori/frame-video/releases/download/" + ReleaseName + "/";
        const string PathPreferenceKey = "Brian.FrameVideo.Bc7encPath";
        const string FailedPathKey = "Brian.FrameVideo.Bc7encFailedPath";
        const string PreferencesPage = "Preferences/Frame Video";
        const string DialogTitle = "Frame Video: faster bakes";

        /// <summary>The pinned build for each platform: its zip name, SHA-256 and size, as the build-bc7enc workflow published them.</summary>
        static readonly PinnedBuild[] PinnedBuilds =
        {
            new PinnedBuild { platform = "windows-x64", sha256 = "a2a4c94043418297dc356925897c5718cadbe6844f3987bf93ffa9158fea0137", size = 423390 },
            new PinnedBuild { platform = "macos-arm64", sha256 = "3714c19d38f0e85348301223f6ed5f6d7f8401b8712ccb2163ce65d5e77bdd61", size = 555463 },
            new PinnedBuild { platform = "macos-x64", sha256 = "3086b87b83124838d23dbf0bdfb37ea8ae81d0951e1d1f4034e35725fadc399d", size = 597765 },
            new PinnedBuild { platform = "linux-x64", sha256 = "ace9058b221dcabc0cd21cf3476c68c93bb95804eb18d1a39626dfaa91caf043", size = 601731 },
        };

        struct PinnedBuild
        {
            public string platform;
            public string sha256;
            public long size;
        }

        /// <summary>True once the user turned down the install in this editor session, so bakes don't ask again.</summary>
        static bool IsInstallDeclined;

        /// <summary>
        /// The bc7enc_rdo executable, or the folder holding it, set in Preferences > Frame Video. Empty when none is set.
        /// Surrounding spaces and quotes are dropped.
        /// </summary>
        public static string PreferencePath
        {
            get => EditorPrefs.GetString(PathPreferenceKey, "").Trim().Trim('"').Trim();
            set
            {
                EditorPrefs.SetString(PathPreferenceKey, (value ?? "").Trim().Trim('"').Trim());

                // A new path is a new try.
                FailedPath = "";
            }
        }

        /// <summary>The folder the installer puts bc7enc_rdo in: %LOCALAPPDATA%/FrameVideo/bc7enc/&lt;release&gt; on Windows.</summary>
        public static string InstallFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameVideo", "bc7enc", ReleaseName);

        static string ExecutableName
        {
            get
            {
                if (Application.platform == RuntimePlatform.WindowsEditor)
                    return "bc7enc.exe";

                return "bc7enc";
            }
        }

        /// <summary>
        /// The name of this machine's build, such as windows-x64, or null when the workflow builds none for it.
        /// </summary>
        static string PlatformName
        {
            get
            {
                bool isArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
                bool isX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;

                if (Application.platform == RuntimePlatform.WindowsEditor && isX64)
                    return "windows-x64";

                if (Application.platform == RuntimePlatform.LinuxEditor && isX64)
                    return "linux-x64";

                if (Application.platform == RuntimePlatform.OSXEditor && isArm)
                    return "macos-arm64";

                if (Application.platform == RuntimePlatform.OSXEditor && isX64)
                    return "macos-x64";

                return null;
            }
        }

        /// <summary>
        /// The bc7enc_rdo executable that failed a bake in this editor session, or empty when none did.
        /// Bakes then use Unity's compressor, until the editor restarts or the Preferences path changes.
        /// </summary>
        internal static string FailedPath
        {
            get => SessionState.GetString(FailedPathKey, "");
            set => SessionState.SetString(FailedPathKey, value ?? "");
        }

        /// <summary>
        /// Records that the bc7enc_rdo at <paramref name="path"/> failed a bake, so later bakes in this editor session use Unity's compressor
        /// without trying it again, and no bake offers the install.
        /// </summary>
        public static void ReportFailure(string path)
        {
            FailedPath = path;
        }

        /// <summary>
        /// Finds bc7enc_rdo without asking anything. Returns its full path, or null when it isn't found or failed a bake in this editor session.
        /// A Preferences path that holds no bc7enc_rdo stops the search there, since it's a mistake to fix.
        /// </summary>
        public static string TryFind()
        {
            string found = FindAnywhere();
            if (found == FailedPath)
                return null;

            return found;
        }

        static string FindAnywhere()
        {
            string preference = PreferencePath;
            if (!string.IsNullOrEmpty(preference))
                return FindIn(PreferenceFolder(preference));

            string installed = FindIn(InstallFolder);
            if (installed != null)
                return installed;

            string[] pathFolders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);

            for (int i = 0; i < pathFolders.Length; i++)
            {
                string found = FindIn(pathFolders[i].Trim('"'));
                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>
        /// Finds bc7enc_rdo, and when it's missing offers to install this machine's pinned build.
        /// Returns its path, or null when it's still missing: the bake then uses Unity's compressor.
        /// Never asks in batch mode, or again once the user turned the install down or a bc7enc_rdo failed a bake this session.
        /// </summary>
        public static string FindOrOfferInstall()
        {
            string found = TryFind();
            if (found != null)
                return found;

            PinnedBuild? build = PinnedBuildOfThisMachine();
            bool canAsk = build != null && !Application.isBatchMode && !IsInstallDeclined && string.IsNullOrEmpty(PreferencePath) && string.IsNullOrEmpty(FailedPath);
            if (!canAsk)
                return null;

            string message = $"Bakes run several times faster with bc7enc_rdo, which compresses frames on every CPU core. Without it, the bake uses Unity's compressor.\n\n"
                             + $"Install bc7enc_rdo, built by Frame Video's own GitHub workflow? It's a {build.Value.size:N0}-byte download, checked against a pinned SHA-256, and goes into:\n{InstallFolder}";
            int choice = EditorUtility.DisplayDialogComplex(DialogTitle, message, "Install", "Use Unity's Compressor", "Open Preferences");

            if (choice == 2)
            {
                SettingsService.OpenUserPreferences(PreferencesPage);
                return null;
            }

            if (choice != 0)
            {
                IsInstallDeclined = true;
                return null;
            }

            if (!Install(build.Value))
            {
                IsInstallDeclined = true;
                return null;
            }

            return TryFind();
        }

        static PinnedBuild? PinnedBuildOfThisMachine()
        {
            string platform = PlatformName;

            for (int i = 0; i < PinnedBuilds.Length; i++)
            {
                if (PinnedBuilds[i].platform == platform)
                    return PinnedBuilds[i];
            }

            return null;
        }

        static bool Install(PinnedBuild build)
        {
            string executable = ExecutableName;

            // The Windows zip also holds the OpenMP runtime, vcomp140.dll, so the tool runs without the Visual C++ redistributable.
            string TargetNameOf(string entryPath)
            {
                bool isFolder = entryPath.EndsWith("/", StringComparison.Ordinal);
                if (isFolder)
                    return null;

                return Path.GetFileName(entryPath);
            }

            FrameVideoToolInstall.Download download = new FrameVideoToolInstall.Download
            {
                label = "bc7enc_rdo",
                url = $"{ReleaseUrl}bc7enc-{build.platform}.zip",
                sha256 = build.sha256,
                size = build.size,
            };

            return FrameVideoToolInstall.Install(download, InstallFolder, TargetNameOf, new[] { executable }, DialogTitle);
        }

        static string PreferenceFolder(string preference)
        {
            if (Directory.Exists(preference))
                return preference;

            try
            {
                return Path.GetDirectoryName(preference);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        static string FindIn(string folder)
        {
            if (string.IsNullOrEmpty(folder))
                return null;

            try
            {
                string path = Path.Combine(folder, ExecutableName);
                if (!File.Exists(path))
                    return null;

                return Path.GetFullPath(path);
            }
            catch (ArgumentException)
            {
                // A PATH entry with characters a path can't hold.
                return null;
            }
        }

        /// <summary>Draws the bc7enc_rdo part of Preferences > Frame Video.</summary>
        internal static void DrawPreferences()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("bc7enc_rdo compresses baked frames on every CPU core. Without it, bakes use Unity's slower compressor.", EditorStyles.wordWrappedLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                string path = EditorGUILayout.DelayedTextField(new GUIContent("bc7enc_rdo Path", "The bc7enc_rdo executable, or the folder that holds it."), PreferencePath);
                if (EditorGUI.EndChangeCheck())
                    PreferencePath = path;

                if (GUILayout.Button("Browse...", GUILayout.Width(80)))
                {
                    string chosen = EditorUtility.OpenFilePanel("Choose the bc7enc_rdo executable", PreferenceFolder(PreferencePath) ?? "", "");
                    if (!string.IsNullOrEmpty(chosen))
                        PreferencePath = chosen;
                }
            }

            string found = FindAnywhere();
            bool hasFailed = found != null && found == FailedPath;
            if (hasFailed)
            {
                EditorGUILayout.HelpBox($"This bc7enc_rdo failed a bake, so bakes use Unity's compressor until the editor restarts or the path changes. The console says why.\n{found}", MessageType.Warning);
                return;
            }

            if (found != null)
            {
                EditorGUILayout.HelpBox($"Using bc7enc_rdo:\n{found}", MessageType.Info);
                return;
            }

            if (!string.IsNullOrEmpty(PreferencePath))
            {
                EditorGUILayout.HelpBox("The path above has no bc7enc_rdo.", MessageType.Warning);
                return;
            }

            PinnedBuild? build = PinnedBuildOfThisMachine();
            if (build == null)
            {
                EditorGUILayout.HelpBox("No bc7enc_rdo found, and none is published for this machine. Bakes use Unity's compressor. Set a path above to use your own build.", MessageType.Info);
                return;
            }

            EditorGUILayout.HelpBox("No bc7enc_rdo found. Bakes use Unity's compressor.", MessageType.Info);

            if (GUILayout.Button($"Install bc7enc_rdo ({build.Value.size / (1024f * 1024f):0.0} MB download)"))
            {
                Install(build.Value);
                GUIUtility.ExitGUI();
            }
        }
    }
}
