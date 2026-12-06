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

        /// <summary>
        /// Makes &lt;Video&gt;_FrameVideo.asset beside the selected video file and bakes it.
        /// On a folder of images, selects the frame video encoded from it, or opens the encode wizard when there is none,
        /// which encodes the images into a video beside the folder first.
        /// </summary>
        [MenuItem(CreateFrameVideoPath, false, 400)]
        static void CreateFrameVideo()
        {
            string sourcePath = SelectedSource();

            // An image folder encoded before already has its frame video, which a second encode would duplicate.
            if (AssetDatabase.IsValidFolder(sourcePath))
            {
                FrameVideoSources.FindOrCreate(sourcePath, SelectAndPing);
                return;
            }

            FrameVideo video = FrameVideoSources.Create(sourcePath);
            FrameVideoBaker.Bake(video);
            SelectAndPing(video);
        }

        static void SelectAndPing(FrameVideo video)
        {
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
