#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Experimental;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the stream file that a video file's import wrote in Unity's Library folder.
    /// </summary>
    /// <remarks>
    /// Call it on the main thread.
    /// Keep every use of Unity's import-result API in here, because it is experimental and changes between Unity versions.
    /// </remarks>
    static class FrameVideoArtifacts
    {
        /// <summary>The stream file's path for each asset GUID, or null when the import wrote none.</summary>
        static readonly Dictionary<string, string> StreamPathByGuid = new Dictionary<string, string>();

        /// <summary>
        /// Returns the full path of the stream file from the asset's latest import, or null when the import wrote none.
        /// </summary>
        public static string StreamPathOf(string guid)
        {
            if (string.IsNullOrEmpty(guid))
                return null;

            if (StreamPathByGuid.TryGetValue(guid, out string cached))
                return cached;

            string found = FindStreamPath(guid);
            StreamPathByGuid[guid] = found;
            return found;
        }

        /// <summary>Clears the paths found so far. Call it after an asset imports, because the import writes a new file.</summary>
        public static void ForgetAll()
        {
            StreamPathByGuid.Clear();
        }

        static string FindStreamPath(string guid)
        {
            // Use var because Unity 6000.4 changed the return type from ArtifactID to ImportResultID.
            var importResult = AssetDatabaseExperimental.LookupArtifact(new ArtifactKey(new GUID(guid)));
            if (!importResult.isValid)
                return null;

            if (!AssetDatabaseExperimental.GetArtifactPaths(importResult, out string[] paths))
                return null;

            for (int i = 0; i < paths.Length; i++)
            {
                // Each path is virtual, such as VirtualArtifacts/Primary/<guid>.fvstream.
                bool isStream = paths[i].EndsWith(FrameVideoStreamFormat.FileExtension, StringComparison.OrdinalIgnoreCase);
                if (!isStream)
                    continue;

                // The first call maps the virtual path into Library/Artifacts, and the second makes it absolute.
                string file = Path.GetFullPath(Path.GetFullPath(paths[i]));
                // Check the file, because a failed import can still list it.
                if (File.Exists(file))
                    return file;
            }

            return null;
        }
    }
}
#endif
