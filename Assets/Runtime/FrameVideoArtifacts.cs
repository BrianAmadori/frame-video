#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Experimental;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Finds the stream file the import of a video file wrote, among Unity's import results in the Library folder.
    /// Call it on the main thread. Every use of Unity's import-result API goes through here, since that API is experimental and changes between Unity versions.
    /// </summary>
    static class FrameVideoArtifacts
    {
        /// <summary>The stream file found for each asset GUID, or null when its import wrote none.</summary>
        static readonly Dictionary<string, string> StreamPathByGuid = new Dictionary<string, string>();

        /// <summary>
        /// Returns the full path of the stream file the latest import of the asset <paramref name="guid"/> wrote,
        /// or null when its import wrote none, as the import of an asset that isn't a frame video, or of a video whose bake failed.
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

        /// <summary>Forgets every stream file found so far. Call it once an asset imports, since an import writes a new file.</summary>
        public static void ForgetAll()
        {
            StreamPathByGuid.Clear();
        }

        static string FindStreamPath(string guid)
        {
            // LookupArtifact returns an ArtifactID before Unity 6000.4 and an ImportResultID from then on, which GetArtifactPaths takes in turn,
            // so the result keeps an implicit type.
            var importResult = AssetDatabaseExperimental.LookupArtifact(new ArtifactKey(new GUID(guid)));
            if (!importResult.isValid)
                return null;

            if (!AssetDatabaseExperimental.GetArtifactPaths(importResult, out string[] paths))
                return null;

            for (int i = 0; i < paths.Length; i++)
            {
                // A path names a virtual file, such as VirtualArtifacts/Primary/<guid>.fvstream. GetFullPath maps it to its file under
                // Library/Artifacts, relative to the project folder, and a second GetFullPath makes that absolute.
                bool isStream = paths[i].EndsWith(FrameVideoStreamFormat.FileExtension, StringComparison.OrdinalIgnoreCase);
                if (!isStream)
                    continue;

                // An import that declared its stream and then failed to write it still lists it, mapped to a file that doesn't exist.
                string file = Path.GetFullPath(Path.GetFullPath(paths[i]));
                if (File.Exists(file))
                    return file;
            }

            return null;
        }
    }
}
#endif
