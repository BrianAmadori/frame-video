using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the ffmpeg and ffprobe executables the video bake runs, and installs a pinned ffmpeg build on Windows.
    /// It looks, in order, at the path set in Preferences > Frame Video, at the install folder, then at the PATH.
    /// ffmpeg runs only in the editor and never ships with the game.
    /// </summary>
    public static class FrameVideoFfmpeg
    {
        /// <summary>The ffmpeg version the installer downloads. Bakes made with the same version give the same frames on every machine.</summary>
        public const string Version = "9.1";

        /// <summary>The official Windows release build by gyan.dev, as published on its GitHub release page.</summary>
        const string DownloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";

        /// <summary>The SHA-256 of the file at <see cref="DownloadUrl"/>, as gyan.dev and GitHub publish it.</summary>
        const string DownloadSha256 = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";

        const long DownloadSize = 119467219;
        const string DownloadSource = "the essentials build by gyan.dev, from github.com/GyanD/codexffmpeg";
        const string PathPreferenceKey = "Brian.FrameVideo.FfmpegPath";
        const string PreferencesPage = "Preferences/Frame Video";
        const string DialogTitle = "Frame Video needs ffmpeg";

        /// <summary>Folders Homebrew and most package managers install to, which Unity started from the macOS Dock doesn't have on its PATH.</summary>
        static readonly string[] UnixFolders = { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" };

        /// <summary>Where <see cref="TryFind"/> found ffmpeg, or where its search stopped.</summary>
        public enum Location
        {
            /// <summary>Nowhere: no path is set, and neither the install folder nor the PATH holds ffmpeg.</summary>
            None,

            /// <summary>The path set in Preferences > Frame Video. When the path has no ffmpeg, the search stops there.</summary>
            Preferences,

            /// <summary>The folder the installer puts ffmpeg in.</summary>
            InstallFolder,

            /// <summary>A folder on the PATH, or a folder package managers install to.</summary>
            Path,
        }

        /// <summary>True once the user turned down the install in this editor session, so automatic bakes don't ask again.</summary>
        static bool IsInstallDeclined;

        /// <summary>
        /// The ffmpeg executable, or the folder holding it, set in Preferences > Frame Video. Empty when none is set.
        /// Surrounding spaces and quotes are dropped, so a path pasted from Explorer's Copy as path works.
        /// </summary>
        public static string PreferencePath
        {
            get => Unquote(EditorPrefs.GetString(PathPreferenceKey, ""));
            set => EditorPrefs.SetString(PathPreferenceKey, Unquote(value));
        }

        /// <summary>The folder the installer puts ffmpeg.exe and ffprobe.exe in: %LOCALAPPDATA%/FrameVideo/ffmpeg/&lt;version&gt;.</summary>
        public static string InstallFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrameVideo", "ffmpeg", Version);

        static bool IsWindows => Application.platform == RuntimePlatform.WindowsEditor;

        static string ExecutableExtension
        {
            get
            {
                if (IsWindows)
                    return ".exe";

                return "";
            }
        }

        /// <summary>
        /// Finds ffmpeg and ffprobe without asking the user anything. Returns false when either is missing.
        /// </summary>
        /// <param name="ffmpegPath">The full path of ffmpeg, or null.</param>
        /// <param name="ffprobePath">The full path of ffprobe, from the same folder as ffmpeg, or null.</param>
        /// <param name="location">Where the search found ffmpeg, or stopped: <see cref="Location.Preferences"/> when a set path has no ffmpeg.</param>
        public static bool TryFind(out string ffmpegPath, out string ffprobePath, out Location location)
        {
            location = Location.None;

            string preference = PreferencePath;
            if (!string.IsNullOrEmpty(preference))
            {
                // A preference that points nowhere is a mistake to fix, so the search stops there rather than finding another ffmpeg.
                location = Location.Preferences;
                return TryFindIn(PreferenceFolder(preference), out ffmpegPath, out ffprobePath);
            }

            if (TryFindIn(InstallFolder, out ffmpegPath, out ffprobePath))
            {
                location = Location.InstallFolder;
                return true;
            }

            string[] pathFolders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);

            for (int i = 0; i < pathFolders.Length; i++)
            {
                if (TryFindIn(pathFolders[i].Trim('"'), out ffmpegPath, out ffprobePath))
                {
                    location = Location.Path;
                    return true;
                }
            }

            if (IsWindows)
                return false;

            for (int i = 0; i < UnixFolders.Length; i++)
            {
                if (TryFindIn(UnixFolders[i], out ffmpegPath, out ffprobePath))
                {
                    location = Location.Path;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Finds ffmpeg and ffprobe, and when they're missing asks the user to install them (on Windows) or explains how to (elsewhere).
        /// Returns false when ffmpeg is still missing. Never asks in batch mode, or again once the user turned the install down this session.
        /// </summary>
        public static bool FindOrOfferInstall(out string ffmpegPath, out string ffprobePath)
        {
            if (TryFind(out ffmpegPath, out ffprobePath, out Location location))
                return true;

            bool canAsk = !Application.isBatchMode && !IsInstallDeclined;
            if (!canAsk)
                return false;

            if (location == Location.Preferences)
            {
                bool opensPreferences = EditorUtility.DisplayDialog(DialogTitle, $"The ffmpeg path set in Preferences > Frame Video has no ffmpeg and ffprobe:\n{PreferencePath}", "Open Preferences", "Cancel");
                if (opensPreferences)
                    SettingsService.OpenUserPreferences(PreferencesPage);

                return false;
            }

            if (!IsWindows)
            {
                bool opensPreferences = EditorUtility.DisplayDialog(DialogTitle, "Frame Video bakes videos with ffmpeg, and none was found.\n\nInstall it with Homebrew (brew install ffmpeg) or your system's package manager, or set the path of an ffmpeg executable in Preferences > Frame Video.", "Open Preferences", "Cancel");
                if (opensPreferences)
                    SettingsService.OpenUserPreferences(PreferencesPage);
                else
                    IsInstallDeclined = true;

                return false;
            }

            string message = $"Frame Video bakes videos with ffmpeg, and none was found.\n\nInstall ffmpeg {Version}, {DownloadSource}? It's a {DownloadSize:N0}-byte download, checked against a pinned SHA-256, and goes into:\n{InstallFolder}";
            int choice = EditorUtility.DisplayDialogComplex(DialogTitle, message, "Install", "Cancel", "Open Preferences");

            if (choice == 2)
            {
                SettingsService.OpenUserPreferences(PreferencesPage);
                return false;
            }

            if (choice != 0)
            {
                IsInstallDeclined = true;
                return false;
            }

            if (!Install())
                return false;

            return TryFind(out ffmpegPath, out ffprobePath, out location);
        }

        /// <summary>
        /// Downloads the pinned ffmpeg build, checks its SHA-256, and extracts ffmpeg.exe and ffprobe.exe into <see cref="InstallFolder"/>.
        /// Shows a progress bar the user can cancel. Returns false when the install is canceled or fails, and says why in a dialog.
        /// Windows only.
        /// </summary>
        public static bool Install()
        {
            string[] names = { "ffmpeg.exe", "ffprobe.exe" };

            string TargetNameOf(string entryPath)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    if (entryPath.EndsWith("/bin/" + names[i], StringComparison.OrdinalIgnoreCase))
                        return names[i];
                }

                return null;
            }

            FrameVideoToolInstall.Download download = new FrameVideoToolInstall.Download
            {
                label = $"ffmpeg {Version}",
                url = DownloadUrl,
                sha256 = DownloadSha256,
                size = DownloadSize,
            };

            return FrameVideoToolInstall.Install(download, InstallFolder, TargetNameOf, names, DialogTitle);
        }

        /// <summary>
        /// Returns the folder a Preferences path names: the folder itself, or the folder of an ffmpeg executable.
        /// Returns null when the path holds characters a path can't.
        /// </summary>
        static string PreferenceFolder(string preference)
        {
            if (string.IsNullOrEmpty(preference))
                return null;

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

        static string Unquote(string path)
        {
            if (path == null)
                return "";

            return path.Trim().Trim('"').Trim();
        }

        static bool TryFindIn(string folder, out string ffmpegPath, out string ffprobePath)
        {
            ffmpegPath = null;
            ffprobePath = null;

            if (string.IsNullOrEmpty(folder))
                return false;

            try
            {
                string ffmpeg = Path.Combine(folder, "ffmpeg" + ExecutableExtension);
                string ffprobe = Path.Combine(folder, "ffprobe" + ExecutableExtension);
                bool hasBoth = File.Exists(ffmpeg) && File.Exists(ffprobe);

                if (!hasBoth)
                    return false;

                ffmpegPath = Path.GetFullPath(ffmpeg);
                ffprobePath = Path.GetFullPath(ffprobe);
                return true;
            }
            catch (ArgumentException)
            {
                // A PATH entry with characters a path can't hold.
                return false;
            }
        }

        [SettingsProvider]
        static SettingsProvider CreatePreferences()
        {
            return new SettingsProvider(PreferencesPage, SettingsScope.User)
            {
                guiHandler = _ =>
                {
                    DrawPreferences();
                    FrameVideoBc7enc.DrawPreferences();
                },
                keywords = new[] { "ffmpeg", "ffprobe", "bc7enc", "video", "bake", "encode" },
            };
        }

        static void DrawPreferences()
        {
            EditorGUI.BeginChangeCheck();
            GUIContent qualityLabel = new GUIContent("Encode Quality (CRF)", "The H.264 CRF an image folder's encode starts at: lower is better quality and a larger file. 12 looks the same as the images for most effects.");
            int quality = EditorGUILayout.IntSlider(qualityLabel, FrameVideoImageEncoder.preferredQuality, 0, FfmpegArguments.MaxQuality);
            if (EditorGUI.EndChangeCheck())
                FrameVideoImageEncoder.preferredQuality = quality;

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("ffmpeg encodes image folders and bakes videos into frame videos. Leave the path empty to use the install folder, then the PATH.", EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space();

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                string path = EditorGUILayout.DelayedTextField(new GUIContent("ffmpeg Path", "The ffmpeg executable, or the folder that holds it. ffprobe must sit beside it."), PreferencePath);
                if (EditorGUI.EndChangeCheck())
                    PreferencePath = path;

                if (GUILayout.Button("Browse...", GUILayout.Width(80)))
                {
                    string chosen = EditorUtility.OpenFilePanel("Choose the ffmpeg executable", PreferenceFolder(PreferencePath) ?? "", ExecutableExtension.TrimStart('.'));
                    if (!string.IsNullOrEmpty(chosen))
                        PreferencePath = chosen;
                }
            }

            EditorGUILayout.Space();

            if (TryFind(out string ffmpegPath, out string _, out Location location))
            {
                string source = "the PATH";
                if (location == Location.Preferences)
                    source = "the path above";
                else if (location == Location.InstallFolder)
                    source = "the install folder";

                EditorGUILayout.HelpBox($"Using ffmpeg from {source}:\n{ffmpegPath}", MessageType.Info);
                return;
            }

            if (location == Location.Preferences)
            {
                EditorGUILayout.HelpBox("The path above has no ffmpeg and ffprobe.", MessageType.Warning);
                return;
            }

            if (!IsWindows)
            {
                EditorGUILayout.HelpBox("No ffmpeg found. Install it with Homebrew (brew install ffmpeg) or your system's package manager, or set its path above.", MessageType.Warning);
                return;
            }

            EditorGUILayout.HelpBox($"No ffmpeg found. Install ffmpeg {Version}, {DownloadSource}, into {InstallFolder}, or set its path above.", MessageType.Warning);

            if (GUILayout.Button($"Install ffmpeg {Version} ({DownloadSize / (1024 * 1024)} MB download)"))
            {
                Install();
                GUIUtility.ExitGUI();
            }
        }
    }
}
