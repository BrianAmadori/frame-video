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
            return SelectedSource() != null;
        }

        /// <summary>Selects the frame video of the selected video file or image folder, and creates it first when needed.</summary>
        /// <remarks>
        /// Sets a video file's importer to Frame Video, which bakes it. Opens the encode wizard for an image folder without a frame video.
        /// </remarks>
        [MenuItem(CreateFrameVideoPath, false, 400)]
        static void CreateFrameVideo()
        {
            FrameVideoSources.FindOrCreate(SelectedSource(), SelectAndPing);
        }

        static void SelectAndPing(FrameVideo video)
        {
            Selection.activeObject = video;
            EditorGUIUtility.PingObject(video);
        }

        /// <summary>Creates a UI object with a surface and its image, under the selected object.</summary>
        /// <remarks>When that object isn't under a canvas, uses the canvas that it finds, or creates one.</remarks>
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

        static string SelectedSource()
        {
            string path = AssetDatabase.GetAssetPath(Selection.activeObject);
            if (!FrameVideoSources.IsSource(path))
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
