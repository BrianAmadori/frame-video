using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Installs a pinned build of an external tool the bake runs, such as ffmpeg or bc7enc_rdo: downloads a zip, checks its SHA-256,
    /// and extracts the wanted files into the tool's install folder, which appears whole or not at all.
    /// </summary>
    static class FrameVideoToolInstall
    {
        /// <summary>A pinned download of one tool build.</summary>
        public struct Download
        {
            /// <summary>The tool's name in progress bars and dialogs, such as ffmpeg 9.1.</summary>
            public string label;

            /// <summary>The zip's URL.</summary>
            public string url;

            /// <summary>The zip's SHA-256, lowercase hex.</summary>
            public string sha256;

            /// <summary>The zip's size in bytes, for the progress bar.</summary>
            public long size;
        }

        /// <summary>
        /// Downloads <paramref name="download"/>, checks it against its pinned SHA-256, and extracts the files <paramref name="targetNameOf"/>
        /// names into <paramref name="installFolder"/>. Marks them executable on macOS and Linux.
        /// Shows a progress bar the user can cancel. Returns false when the install is canceled or fails, and says why in a dialog.
        /// </summary>
        /// <param name="download">The pinned zip.</param>
        /// <param name="installFolder">The folder that holds the tool once installed.</param>
        /// <param name="targetNameOf">Returns the file name an entry, by its full path in the zip, is extracted as, or null to skip it.</param>
        /// <param name="requiredNames">The file names the zip must give, or the install fails.</param>
        /// <param name="dialogTitle">The title of the dialogs that report a failure.</param>
        public static bool Install(Download download, string installFolder, Func<string, string> targetNameOf, string[] requiredNames, string dialogTitle)
        {
            string progressTitle = $"Installing {download.label}";
            string downloadFolder = Path.Combine(Path.GetTempPath(), "FrameVideo-download-" + Guid.NewGuid().ToString("N"));
            string zipPath = Path.Combine(downloadFolder, Path.GetFileName(download.url));
            string extractFolder = installFolder + ".partial";

            try
            {
                Directory.CreateDirectory(downloadFolder);

                if (!DownloadFile(download, zipPath, progressTitle, dialogTitle))
                    return false;

                if (!HasPinnedHash(download, zipPath, progressTitle, dialogTitle))
                    return false;

                EditorUtility.DisplayProgressBar(progressTitle, $"Extracting {download.label}", 1f);

                if (Directory.Exists(extractFolder))
                    Directory.Delete(extractFolder, true);

                Directory.CreateDirectory(extractFolder);
                Extract(zipPath, extractFolder, targetNameOf, requiredNames);

                // The folder appears whole or not at all, so a search never meets a half-written install.
                if (Directory.Exists(installFolder))
                    Directory.Delete(installFolder, true);

                Directory.CreateDirectory(Path.GetDirectoryName(installFolder));
                Directory.Move(extractFolder, installFolder);
                Debug.Log($"Installed {download.label} into {installFolder}.");
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                EditorUtility.DisplayDialog(dialogTitle, $"The {download.label} install failed: {exception.Message}", "OK");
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
                        Debug.LogWarning($"The {download.label} install couldn't remove its temp folder {leftovers[i]}: {exception.Message}");
                    }
                }
            }
        }

        static bool DownloadFile(Download download, string zipPath, string progressTitle, string dialogTitle)
        {
            using (UnityWebRequest request = UnityWebRequest.Get(download.url))
            {
                request.downloadHandler = new DownloadHandlerFile(zipPath) { removeFileOnAbort = true };
                request.SendWebRequest();

                while (!request.isDone)
                {
                    long received = (long)request.downloadedBytes;
                    string info = $"Downloading {download.label}: {received / (1024 * 1024)} of {download.size / (1024 * 1024)} MB";
                    bool isCanceled = EditorUtility.DisplayCancelableProgressBar(progressTitle, info, (float)received / Math.Max(1, download.size));

                    if (isCanceled)
                    {
                        request.Abort();
                        return false;
                    }

                    Thread.Sleep(50);
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    EditorUtility.DisplayDialog(dialogTitle, $"The {download.label} download failed: {request.error}\n{download.url}", "OK");
                    return false;
                }
            }

            return true;
        }

        static bool HasPinnedHash(Download download, string zipPath, string progressTitle, string dialogTitle)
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

                if (hash != download.sha256)
                {
                    EditorUtility.DisplayDialog(dialogTitle, $"The {download.label} download doesn't match its pinned SHA-256, so it wasn't installed.\nExpected {download.sha256}\nGot {hash}", "OK");
                    return false;
                }
            }

            return true;
        }

        static void Extract(string zipPath, string folder, Func<string, string> targetNameOf, string[] requiredNames)
        {
            bool[] isExtracted = new bool[requiredNames.Length];

            using (ZipArchive archive = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read))
            {
                for (int entryIndex = 0; entryIndex < archive.Entries.Count; entryIndex++)
                {
                    ZipArchiveEntry entry = archive.Entries[entryIndex];
                    string targetName = targetNameOf(entry.FullName.Replace('\\', '/'));
                    if (targetName == null)
                        continue;

                    string target = Path.Combine(folder, targetName);
                    using (Stream source = entry.Open())
                    {
                        using (FileStream file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            source.CopyTo(file);
                        }
                    }

                    MakeExecutable(target);

                    int required = Array.IndexOf(requiredNames, targetName);
                    if (required >= 0)
                        isExtracted[required] = true;
                }
            }

            for (int i = 0; i < requiredNames.Length; i++)
            {
                if (!isExtracted[i])
                    throw new InvalidDataException($"The download holds no {requiredNames[i]}.");
            }
        }

        /// <summary>Marks <paramref name="path"/> executable on macOS and Linux, where a zip entry loses its mode when extracted.</summary>
        static void MakeExecutable(string path)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
                return;

            ProcessStartInfo startInfo = new ProcessStartInfo("/bin/chmod", $"+x {FfmpegArguments.Quote(path, FfmpegArguments.CommandLineRules.Unix)}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using (Process chmod = Process.Start(startInfo))
            {
                chmod.WaitForExit();
                if (chmod.ExitCode != 0)
                    throw new IOException($"chmod couldn't make {path} executable.");
            }
        }
    }
}
