using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the ffmpeg and ffprobe executables that encodes and bakes run, and installs a pinned ffmpeg build on Windows.
    /// It looks at the path set in Preferences > Frame Video first, then at the install folder, then at the PATH.
    /// ffmpeg runs only in the editor and never ships with the game.
    /// </summary>
    public static class FrameVideoFfmpeg
    {
        /// <summary>The ffmpeg version that the installer downloads. Bakes made with the same version give the same frames on every machine.</summary>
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

        /// <summary>Folders that Homebrew and most package managers install to. A Unity started from the macOS Dock doesn't have them on its PATH.</summary>
        static readonly string[] UnixFolders = { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" };

        /// <summary>Where <see cref="TryFind"/> found ffmpeg, or where its search stopped.</summary>
        public enum Location
        {
            /// <summary>Not found. Preferences has no path set, and neither the install folder nor the PATH holds ffmpeg.</summary>
            None,

            /// <summary>The path set in Preferences > Frame Video. The search stops there even when the path has no ffmpeg.</summary>
            Preferences,

            /// <summary>The folder that the installer puts ffmpeg in.</summary>
            InstallFolder,

            /// <summary>A folder on the PATH, or a folder that package managers install to.</summary>
            Path,
        }

        /// <summary>True once the user turned down the install in this editor session, so automatic bakes don't ask again.</summary>
        static bool IsInstallDeclined;

        /// <summary>
        /// Finds ffmpeg or offers to install it like <see cref="FindOrOfferInstall"/>, even when the user turned the install down earlier in the session.
        /// Call it when the user just asked for the install, as with an Install button.
        /// </summary>
        public static bool FindOrAskToInstall(out string ffmpegPath, out string ffprobePath)
        {
            IsInstallDeclined = false;
            return FindOrOfferInstall(out ffmpegPath, out ffprobePath);
        }

        /// <summary>
        /// The ffmpeg executable, or the folder that holds it, set in Preferences > Frame Video. Empty when the user set none.
        /// Drops surrounding spaces and quotes, so a path pasted with Explorer's Copy as path works.
        /// </summary>
        public static string PreferencePath
        {
            get => Unquote(EditorPrefs.GetString(PathPreferenceKey, ""));
            set => EditorPrefs.SetString(PathPreferenceKey, Unquote(value));
        }

        /// <summary>The folder that the installer puts ffmpeg.exe and ffprobe.exe in, which is %LOCALAPPDATA%/FrameVideo/ffmpeg/&lt;version&gt;.</summary>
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

        /// <summary>When true, <see cref="TryFind"/> finds no ffmpeg, so a test can play a machine without one.</summary>
        internal static bool isHiddenForTests;

        /// <summary>
        /// Finds ffmpeg and ffprobe without asking the user anything. Returns false when either is missing.
        /// </summary>
        /// <param name="ffmpegPath">The full path of ffmpeg, or null.</param>
        /// <param name="ffprobePath">The full path of ffprobe, from the same folder as ffmpeg, or null.</param>
        /// <param name="location">Where the search found ffmpeg, or where it stopped. It is <see cref="Location.Preferences"/> when a set path has no ffmpeg.</param>
        public static bool TryFind(out string ffmpegPath, out string ffprobePath, out Location location)
        {
            location = Location.None;

            if (isHiddenForTests)
            {
                ffmpegPath = null;
                ffprobePath = null;
                return false;
            }

            string preference = PreferencePath;
            if (!string.IsNullOrEmpty(preference))
            {
                // Stop at the Preferences path even when it has no ffmpeg, because a wrong path is a mistake to fix.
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
        /// Finds ffmpeg and ffprobe. When they're missing, asks the user to install them (on Windows) or explains how to (elsewhere).
        /// Returns false when ffmpeg is still missing. Never asks in batch mode, or after the user turned the install down this session.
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

        /// <summary>The answers of <see cref="HasFilter"/> by ffmpeg path and filter name, kept because each question runs ffmpeg.</summary>
        static readonly Dictionary<string, bool> FilterAnswers = new Dictionary<string, bool>();

        /// <summary>When set, <see cref="HasFilter"/> answers with it instead of asking ffmpeg, so a test can play an ffmpeg that lacks a filter.</summary>
        internal static Func<string, string, bool> hasFilterForTests;

        /// <summary>
        /// Returns true when the ffmpeg at <paramref name="ffmpegPath"/> has the filter <paramref name="filterName"/>, such as zscale (only builds with libzimg have it).
        /// Reads ffmpeg's filter list once per path and filter, and keeps the answer for the editor session.
        /// Returns false when ffmpeg can't list its filters.
        /// </summary>
        public static bool HasFilter(string ffmpegPath, string filterName)
        {
            if (hasFilterForTests != null)
                return hasFilterForTests(ffmpegPath, filterName);

            string key = ffmpegPath + "|" + filterName;
            if (FilterAnswers.TryGetValue(key, out bool known))
                return known;

            bool hasFilter;

            try
            {
                hasFilter = ListsFilter(FfmpegProcess.Run(ffmpegPath, "-hide_banner -filters"), filterName);
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
            {
                Debug.LogWarning($"{ffmpegPath} couldn't list its filters: {exception.Message}");
                return false;
            }

            FilterAnswers[key] = hasFilter;
            return hasFilter;
        }

        /// <summary>
        /// Returns true when <paramref name="filterList"/>, the output of ffmpeg -filters, names <paramref name="filterName"/>.
        /// A filter's line holds its flags, its name, its inputs and outputs (such as V->V), then its description, so the name is the second word.
        /// The name must match whole, so scale isn't zscale.
        /// </summary>
        internal static bool ListsFilter(string filterList, string filterName)
        {
            string[] lines = filterList.Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                string[] words = lines[i].Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);

                // Skip the legend above the list, because it has no inputs and outputs such as V->V.
                bool isFilterLine = words.Length >= 3 && words[2].Contains("->");
                if (isFilterLine && words[1] == filterName)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Downloads the pinned ffmpeg build, checks its SHA-256, and extracts ffmpeg.exe and ffprobe.exe into <see cref="InstallFolder"/>.
        /// Shows a progress bar that the user can cancel. Returns false when the install is canceled or fails, and says why in a dialog.
        /// Windows only.
        /// </summary>
        public static bool Install()
        {
            const string ProgressTitle = "Installing ffmpeg";
            string downloadFolder = Path.Combine(Path.GetTempPath(), "FrameVideo-ffmpeg-" + Guid.NewGuid().ToString("N"));
            string zipPath = Path.Combine(downloadFolder, Path.GetFileName(DownloadUrl));
            string extractFolder = InstallFolder + ".partial";

            try
            {
                Directory.CreateDirectory(downloadFolder);

                if (!Download(zipPath, ProgressTitle))
                    return false;

                if (!HasPinnedHash(zipPath, ProgressTitle))
                    return false;

                EditorUtility.DisplayProgressBar(ProgressTitle, "Extracting ffmpeg and ffprobe", 1f);

                if (Directory.Exists(extractFolder))
                    Directory.Delete(extractFolder, true);

                Directory.CreateDirectory(extractFolder);
                ExtractExecutables(zipPath, extractFolder);

                // Move the whole folder in at once, so TryFind never finds a half-written install.
                if (Directory.Exists(InstallFolder))
                    Directory.Delete(InstallFolder, true);

                Directory.Move(extractFolder, InstallFolder);
                Debug.Log($"Installed ffmpeg {Version} into {InstallFolder}.");

                // Offer to bake the frame videos that were imported while ffmpeg was missing.
                EditorApplication.delayCall += FrameVideoImports.OfferWhenIdle;
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                EditorUtility.DisplayDialog(DialogTitle, $"The ffmpeg install failed: {exception.Message}", "OK");
                return false;
            }
            finally
            {
                EditorUtility.ClearProgressBar();

                string[] leftovers = { downloadFolder, extractFolder };

                for (int i = 0; i < leftovers.Length; i++)
                {
                    try
                    {
                        if (Directory.Exists(leftovers[i]))
                            Directory.Delete(leftovers[i], true);
                    }
                    catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"The ffmpeg install couldn't remove its temp folder {leftovers[i]}: {exception.Message}");
                    }
                }
            }
        }

        static bool Download(string zipPath, string progressTitle)
        {
            using (UnityWebRequest request = UnityWebRequest.Get(DownloadUrl))
            {
                request.downloadHandler = new DownloadHandlerFile(zipPath) { removeFileOnAbort = true };
                request.SendWebRequest();

                while (!request.isDone)
                {
                    long received = (long)request.downloadedBytes;
                    string info = $"Downloading ffmpeg {Version}: {received / (1024 * 1024)} of {DownloadSize / (1024 * 1024)} MB";
                    bool isCanceled = EditorUtility.DisplayCancelableProgressBar(progressTitle, info, (float)received / DownloadSize);

                    if (isCanceled)
                    {
                        request.Abort();
                        return false;
                    }

                    Thread.Sleep(50);
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    EditorUtility.DisplayDialog(DialogTitle, $"The ffmpeg download failed: {request.error}\n{DownloadUrl}", "OK");
                    return false;
                }
            }

            return true;
        }

        static bool HasPinnedHash(string zipPath, string progressTitle)
        {
            byte[] buffer = new byte[1024 * 1024];

            using (SHA256 sha = SHA256.Create())
            {
                using (FileStream file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long length = file.Length;
                    int count;

                    while ((count = file.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, count, null, 0);

                        bool isCanceled = EditorUtility.DisplayCancelableProgressBar(progressTitle, "Checking the download's SHA-256", (float)file.Position / length);
                        if (isCanceled)
                            return false;
                    }
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                string hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();

                if (hash != DownloadSha256)
                {
                    EditorUtility.DisplayDialog(DialogTitle, $"The ffmpeg download doesn't match its pinned SHA-256, so it wasn't installed.\nExpected {DownloadSha256}\nGot {hash}", "OK");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Extracts every bin/ffmpeg.exe and bin/ffprobe.exe of the zip into <paramref name="folder"/>.
        /// Throws <see cref="InvalidDataException"/> when the zip lacks either.
        /// </summary>
        static void ExtractExecutables(string zipPath, string folder)
        {
            string[] names = { "ffmpeg.exe", "ffprobe.exe" };
            bool[] isExtracted = new bool[names.Length];

            using (ZipArchive archive = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read))
            {
                for (int entryIndex = 0; entryIndex < archive.Entries.Count; entryIndex++)
                {
                    ZipArchiveEntry entry = archive.Entries[entryIndex];
                    string entryPath = entry.FullName.Replace('\\', '/');

                    for (int i = 0; i < names.Length; i++)
                    {
                        bool isWanted = entryPath.EndsWith("/bin/" + names[i], StringComparison.OrdinalIgnoreCase);
                        if (!isWanted)
                            continue;

                        using (Stream source = entry.Open())
                        {
                            using (FileStream target = new FileStream(Path.Combine(folder, names[i]), FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                source.CopyTo(target);
                            }
                        }

                        isExtracted[i] = true;
                    }
                }
            }

            for (int i = 0; i < names.Length; i++)
            {
                if (!isExtracted[i])
                    throw new InvalidDataException($"The ffmpeg download holds no bin/{names[i]}.");
            }
        }

        /// <summary>
        /// Returns the folder that a Preferences path names, which is the path itself or the folder of the ffmpeg executable.
        /// Returns null for an empty path, or for one with characters that a path can't hold.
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
                // Skip a PATH entry with characters that a path can't hold.
                return false;
            }
        }

        [SettingsProvider]
        static SettingsProvider CreatePreferences()
        {
            return new SettingsProvider(PreferencesPage, SettingsScope.User)
            {
                guiHandler = _ => DrawPreferences(),
                keywords = new[] { "ffmpeg", "ffprobe", "video", "bake", "encode", "limit", "gif" },
            };
        }

        static void DrawPreferences()
        {
            EditorGUI.BeginChangeCheck();
            GUIContent qualityLabel = new GUIContent("Encode Quality (CRF)", "The H.264 CRF an image folder's encode starts at: lower is better quality and a larger file. 12 looks the same as the images for most effects.");
            int quality = EditorGUILayout.IntSlider(qualityLabel, FrameVideoImageEncoder.preferredQuality, 0, FfmpegArguments.MaxQuality);
            if (EditorGUI.EndChangeCheck())
                FrameVideoImageEncoder.preferredQuality = quality;

            EditorGUI.BeginChangeCheck();
            GUIContent limitLabel = new GUIContent("Bake on Import Limit (MB)",
                "The largest file in a format Unity doesn't import, such as .mkv, that bakes as soon as it lands in the project. "
                + "A larger one imports unbaked, and its Bake button bakes it. Applies to later imports. Files set to Frame Video with Create > Frame Video always bake.");
            int limit = EditorGUILayout.DelayedIntField(limitLabel, FrameVideoImports.bakeOnImportLimitMegabytes);
            if (EditorGUI.EndChangeCheck())
                FrameVideoImports.bakeOnImportLimitMegabytes = limit;

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("ffmpeg encodes image folders and bakes videos into frame videos. Leave the path empty to use the install folder, then the PATH.", EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space();

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                string path = EditorGUILayout.DelayedTextField(new GUIContent("ffmpeg Path", "The ffmpeg executable, or the folder that holds it. ffprobe must sit beside it."), PreferencePath);
                if (EditorGUI.EndChangeCheck())
                {
                    PreferencePath = path;
                    EditorApplication.delayCall += FrameVideoImports.OfferWhenIdle;
                }

                if (GUILayout.Button("Browse...", GUILayout.Width(80)))
                {
                    string chosen = EditorUtility.OpenFilePanel("Choose the ffmpeg executable", PreferenceFolder(PreferencePath) ?? "", ExecutableExtension.TrimStart('.'));
                    if (!string.IsNullOrEmpty(chosen))
                    {
                        PreferencePath = chosen;
                        EditorApplication.delayCall += FrameVideoImports.OfferWhenIdle;
                    }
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
