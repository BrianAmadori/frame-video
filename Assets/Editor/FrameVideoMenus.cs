using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The menu items that make frame videos and the objects that show them.
    /// </summary>
    static class FrameVideoMenus
    {
        const string CreateFrameVideoPath = "Assets/Create/Frame Video";

        [MenuItem(CreateFrameVideoPath, true)]
        static bool CanCreateFrameVideo()
        {
            return SelectedImageFolder() != null;
        }

        /// <summary>Makes &lt;Folder&gt;_FrameVideo.asset beside the selected folder of images and bakes it.</summary>
        [MenuItem(CreateFrameVideoPath, false, 400)]
        static void CreateFrameVideo()
        {
            string folder = SelectedImageFolder();
            string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            string assetPath = AssetDatabase.GenerateUniqueAssetPath($"{parent}/{Path.GetFileName(folder)}_FrameVideo.asset");

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.sourceGuid = AssetDatabase.AssetPathToGUID(folder);
            AssetDatabase.CreateAsset(video, assetPath);

            FrameVideoBaker.Bake(video);

            Selection.activeObject = video;
            EditorGUIUtility.PingObject(video);
        }

        /// <summary>Makes a UI object with a surface and its image under the selected canvas object, or under a canvas it finds or makes.</summary>
        [MenuItem("GameObject/UI/Frame Video", false, 2010)]
        static void CreateUiFrameVideo(MenuCommand command)
        {
            GameObject parent = command.context as GameObject;
            bool isUnderCanvas = parent != null && parent.GetComponentInParent<Canvas>() != null;
            if (!isUnderCanvas)
                parent = FindOrCreateCanvas();

            GameObject frameVideo = new GameObject("Frame Video", typeof(RectTransform));
            frameVideo.AddComponent<FrameVideoImage>();
            frameVideo.AddComponent<FrameVideoSurface>();
            GameObjectUtility.SetParentAndAlign(frameVideo, parent);
            Undo.RegisterCreatedObjectUndo(frameVideo, "Create Frame Video");

            Selection.activeGameObject = frameVideo;
        }

        static string SelectedImageFolder()
        {
            string path = AssetDatabase.GetAssetPath(Selection.activeObject);
            bool isImageFolder = AssetDatabase.IsValidFolder(path) && FrameVideoBaker.ListImages(path).Count > 0;

            if (!isImageFolder)
                return null;

            return path;
        }

        static GameObject FindOrCreateCanvas()
        {
            Canvas canvas = StageUtility.GetCurrentStageHandle().FindComponentOfType<Canvas>();
            if (canvas != null)
                return canvas.gameObject;

            GameObject canvasObject = new GameObject("Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            canvasObject.layer = LayerMask.NameToLayer("UI");
            canvasObject.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            StageUtility.PlaceGameObjectInCurrentStage(canvasObject);
            Undo.RegisterCreatedObjectUndo(canvasObject, "Create Canvas");
            return canvasObject;
        }
    }
}
