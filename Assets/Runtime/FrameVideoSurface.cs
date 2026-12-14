using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Serialization;
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.UI;
#endif

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shows a <see cref="FrameVideo"/> on its GameObject's <see cref="FrameVideoImage"/>, or on its renderer through a material property block.
    /// Asking it to show a time shows the frame at that time at once, in edit mode too.
    /// While the time moves forward, it reads the next frames from disk ahead of need.
    /// </summary>
    /// <remarks>
    /// With <see cref="playOnEnable"/> on, the surface calls <see cref="Play"/> each time it is enabled in play mode, so its video plays from the start.
    /// Code controls playback in play mode with <see cref="Play"/>, <see cref="Pause"/>, <see cref="Stop"/>, <see cref="playbackTime"/> and <see cref="frame"/>,
    /// and hears about it through the events, which fire in play mode only. In edit mode the playback calls do nothing.
    /// With Play On Enable off and no playback call made, an Animator or the Animation window keys <see cref="time"/>.
    /// A Timeline track, an Animator keying <see cref="time"/>, and <see cref="Show"/> drive the surface from outside: they don't change <see cref="state"/>.
    /// While a <see cref="FrameVideoTrack"/> drives the surface, the surface neither plays nor shows its own video, and the playback calls change only the state.
    /// </remarks>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("Frame Video/Frame Video Surface")]
    public class FrameVideoSurface : MonoBehaviour
    {
        [Tooltip("The frame video this surface shows.")]
        public FrameVideo video;

        [Tooltip(CompressedInMemoryTooltip)]
        [FormerlySerializedAs("loadIntoMemory")]
        public bool compressedInMemory;

        [Tooltip("In play mode, call Play each time the object is enabled, so the video plays from its start. Turn it off to key Time instead, or to call Play from code.")]
        public bool playOnEnable = true;

        [Tooltip("How fast the surface plays: 1 is normal speed, 2 twice as fast. A negative speed when playing starts plays backward from the video's last frame, finishing or looping at frame 0 by the video's Wrap.")]
        public float speed = 1;

        [Tooltip("The playback time in seconds the surface shows in edit mode, and in play mode while Play On Enable is off and no code has called Play, Pause, Stop or a seek. Animatable.")]
        public float time;

        [Tooltip("On a renderer, the material's texture property that shows the frames. The surface sets it through a material property block, so no material asset changes. _BaseMap suits URP shaders, _MainTex built-in ones.")]
        public string textureProperty = "_BaseMap";

        [Tooltip("On a renderer with several materials, the index of the one that shows the frames. The others keep their own textures.")]
        [Min(0)]
        public int materialIndex;

        internal const string CompressedInMemoryTooltip = "Loads the video into memory before it plays, so its first loop doesn't hitch. Overrides the video's Load Type.";

        FrameVideoReader reader;

        /// <summary>The frame textures and, for a video baked with motion, the next frame's and the field's. Every upload goes through it.</summary>
        readonly FrameVideoFrameTextures frameTextures = new FrameVideoFrameTextures();

        /// <summary>The current frame's texture, or null before the first frame.</summary>
        Texture2D texture => frameTextures.current;

        /// <summary>The textures the surface shows, for tests.</summary>
        internal FrameVideoFrameTextures textures => frameTextures;

        /// <summary>How far playback is from the shown frame toward the next, 0 to below 1, for a video baked with motion. Set with the frame.</summary>
        double shownFraction;

        /// <summary>True once the surface set motion properties on its renderer slot, so a later video without motion sets t back to 0.</summary>
        bool hasSetMotion;

        FrameVideo shownVideo;
        string shownStreamPath;
        int shownFrame = -1;
        Rect shownContentUv;

        /// <summary>The playback clock: the position in the video in seconds, from 0 to its length. See <see cref="playbackTime"/>.</summary>
        double clock;

        /// <summary>
        /// True when the clock started at a negative speed. It then shows frames as a reversed clip does, so the last frame lasts
        /// one full frame and a Loop video never starts on frame 0. A speed whose sign changes later keeps this mapping.
        /// </summary>
        bool playsBackward;

        /// <summary>True while the clock, rather than <see cref="time"/>, picks the surface's own frame: from a playback call until the surface is disabled.</summary>
        bool usesClock;

        FrameVideoPlaybackState playbackState;

        /// <summary>Goes up on every state change and seek, so code that raises several events can tell that a handler changed playback, and stop.</summary>
        int playbackVersion;

        /// <summary>True once <see cref="OnError"/> reported a failure to read <see cref="errorVideo"/>'s stream file, until a frame shows again.</summary>
        bool isErrorReported;
        FrameVideo errorVideo;
        string errorStreamPath;

        /// <summary>The video the clock started for. Another video restarts the clock from its own start.</summary>
        FrameVideo clockVideo;

        /// <summary>Lets EditMode tests act as play mode: the playback calls work and the events fire.</summary>
        internal bool playModeForTests;

        enum PendingEventKind { Looped, StateChange, Seeked, Frame, Error }

        /// <summary>An event a step queued, raised once the step has updated the state and the frame.</summary>
        struct PendingEvent
        {
            public PendingEventKind kind;
            public int version;
            public FrameVideoPlaybackState previous;
            public FrameVideoPlaybackState current;
            public int sequence;
            public int frame;
            public bool isReadLate;
            public string message;
        }

        /// <summary>Queued wrap, state, seek and error events, raised before any queued frame event.</summary>
        readonly List<PendingEvent> pendingEvents = new List<PendingEvent>();

        /// <summary>Queued frame events, raised once no other event waits.</summary>
        readonly List<PendingEvent> pendingFrames = new List<PendingEvent>();

        /// <summary>Goes up each time a new frame shows or the surface shows nothing, so a frame event can tell its frame still shows.</summary>
        int shownFrameSequence;
        bool isRaisingEvents;

        /// <summary>A frame the last show put on screen, waiting for its step to queue its events after the state events.</summary>
        bool hasUnreportedFrame;
        int unreportedSequence;
        int unreportedFrame;
        bool isUnreportedFrameLate;
        string unreportedError;

        /// <summary>True once the clock has its start for the video it plays, which waits until the surface has a baked video.</summary>
        bool hasPlayStart;

        static readonly List<Material> SharedMaterials = new List<Material>();

        // Time the read and the upload of a newly shown frame. They record only where the profiler runs: the editor and Development builds.
        static readonly ProfilerMarker TakeMarker = new ProfilerMarker(ProfilerCategory.Scripts, "FrameVideo.Take");
        static readonly ProfilerMarker UploadMarker = new ProfilerMarker(ProfilerCategory.Scripts, "FrameVideo.Upload");

        MaterialPropertyBlock propertyBlock;

        /// <summary>The renderer the surface last set a frame on, so showing nothing can take the override off again.</summary>
        Renderer shownRenderer;

        string propertyIdsName;
        int textureId;
        int scaleOffsetId;
        int shownMaterialIndex;
        string shownTextureName;
        int shownTextureId;
        int shownScaleOffsetId;

        /// <summary>
        /// What the renderer's material slot held before the surface's first write: whether it had a property block at all,
        /// and that block's texture and scale and offset, so showing nothing can put them back.
        /// </summary>
        bool slotHadBlock;
        bool slotHadTexture;
        Texture slotTexture;
        bool slotHadScaleOffset;
        Vector4 slotScaleOffset;

        /// <summary>The <see cref="video"/> the surface last showed by itself.</summary>
        FrameVideo appliedVideo;

        /// <summary>The <see cref="time"/> the surface last showed by itself.</summary>
        float appliedTime;

        /// <summary>True while a frame from a <see cref="Show"/> call stands, until <see cref="video"/> or <see cref="time"/> change.</summary>
        bool isShowingExternalFrame;

        /// <summary>
        /// The playable graphs of the Timeline tracks that drive the surface, once per track: two tracks of one timeline bound to the
        /// surface add the same graph twice. A destroyed graph drops out on the next check.
        /// </summary>
        readonly List<PlayableGraph> drivingGraphs = new List<PlayableGraph>(1);

        /// <summary>True between a track's first drive and the moment no track drives the surface any more.</summary>
        bool wasDriven;

        /// <summary>
        /// True while a live Timeline graph drives the surface. Then only its <see cref="Show"/> calls show frames.
        /// When the last one lets go or is destroyed, the track's frame stops standing, so the surface's own video takes over again.
        /// </summary>
        bool isDriven
        {
            get
            {
                for (int i = drivingGraphs.Count - 1; i >= 0; i--)
                {
                    if (!drivingGraphs[i].IsValid())
                        drivingGraphs.RemoveAt(i);
                }

                bool isDrivenNow = drivingGraphs.Count > 0;

                if (wasDriven && !isDrivenNow)
                {
                    wasDriven = false;
                    isShowingExternalFrame = false;
                }

                return isDrivenNow;
            }
        }

        bool isInPlayMode => Application.isPlaying || playModeForTests;

        /// <summary>True when the playback calls act: in play mode, on an active and enabled surface.</summary>
        bool canControlPlayback => isInPlayMode && isActiveAndEnabled;

        bool isExternalFrameStanding => isShowingExternalFrame && video == appliedVideo && time == appliedTime;

        /// <summary>The video whose frame the surface shows, or null when it shows nothing.</summary>
        internal FrameVideo showingVideo => shownVideo;

        /// <summary>The index of the frame the surface shows, or -1 when it shows nothing.</summary>
        internal int showingFrame => shownFrame;

        /// <summary>
        /// The number of frames the surface had to wait for since it was enabled, because the read-ahead hadn't read them yet.
        /// The first frame and a jump always count. Playing steadily forward or backward shouldn't add to it.
        /// A frame that couldn't be read doesn't count: <see cref="OnError"/> reports it.
        /// </summary>
        public int framesReadLate => reader != null ? reader.missCount : 0;

        /// <summary>Whether the surface's own video is stopped at its start, playing, paused or finished. Outside drivers don't change it.</summary>
        public FrameVideoPlaybackState state => playbackState;

        /// <summary>True while <see cref="state"/> is <see cref="FrameVideoPlaybackState.Playing"/>.</summary>
        public bool isPlaying => playbackState == FrameVideoPlaybackState.Playing;

        /// <summary>
        /// The playback clock: the position in the surface's own video in seconds, from 0 to <see cref="length"/>.
        /// Playing moves it by <see cref="speed"/> times the frame time. Setting it seeks: the frame there shows, a stopped or finished
        /// surface becomes paused there, and <see cref="OnSeeked"/> fires. A Hold video keeps the value between 0 and the length,
        /// and a Loop video wraps it. Without a baked video, in edit mode, or on a disabled surface, setting it does nothing.
        /// A stopped or disabled surface reads its start: 0, or the length at a negative speed.
        /// </summary>
        public double playbackTime
        {
            get => clock;
            set => Seek(value);
        }

        /// <summary>
        /// The index of the frame the surface shows, from any source, or -1 when it shows nothing.
        /// Setting it seeks to where that frame starts in the playing direction: its start time, or for a clock started
        /// at a negative speed, its end time. The index is kept within the video's frames.
        /// </summary>
        public int frame
        {
            get => shownFrame;
            set => SeekToFrame(value);
        }

        /// <summary>The length of <see cref="video"/> in seconds, or 0 without a baked video. <see cref="playbackTime"/> runs from 0 to it.</summary>
        public double length => video != null && video.isBaked ? ClockLength() : 0;

        /// <summary>Raised with the surface, the previous state and the new one each time <see cref="state"/> changes, before the event for the new state.</summary>
        public event Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState> OnStateChanged;

        /// <summary>Raised when the surface starts playing from Stopped or Finished, from the start.</summary>
        public event Action<FrameVideoSurface> OnStarted;

        /// <summary>Raised when the surface becomes paused: by <see cref="Pause"/>, or by a seek while stopped or finished.</summary>
        public event Action<FrameVideoSurface> OnPaused;

        /// <summary>Raised when the surface plays again from Paused.</summary>
        public event Action<FrameVideoSurface> OnResumed;

        /// <summary>Raised when the surface becomes stopped: by <see cref="Stop"/>, or by being disabled.</summary>
        public event Action<FrameVideoSurface> OnStopped;

        /// <summary>Raised once when a Hold video plays to its end, frame 0 at a negative speed. The state is then <see cref="FrameVideoPlaybackState.Finished"/>.</summary>
        public event Action<FrameVideoSurface> OnFinished;

        /// <summary>Raised once each time a playing Loop video wraps, also several times in one frame that crosses several wraps.</summary>
        public event Action<FrameVideoSurface> OnLooped;

        /// <summary>Raised when <see cref="playbackTime"/> or <see cref="frame"/> is set.</summary>
        public event Action<FrameVideoSurface> OnSeeked;

        /// <summary>
        /// Raised with the frame's index each time a different frame shows, from any source: playback, a track, an Animator or <see cref="Show"/>.
        /// Frames skipped between two updates aren't reported. Showing nothing doesn't raise it.
        /// </summary>
        public event Action<FrameVideoSurface, int> OnFrameChanged;

        /// <summary>
        /// Raised with a frame's index when it showed late: the main thread had to wait for it, because the read-ahead hadn't read it yet.
        /// <see cref="framesReadLate"/> counts these. The first frame and a jump always do. It fires for every late frame, also when
        /// a handler moved on before that frame's <see cref="OnFrameChanged"/> was raised. A frame that fails to read isn't late: see <see cref="OnError"/>.
        /// </summary>
        public event Action<FrameVideoSurface, int> OnFrameReadLate;

        /// <summary>
        /// Raised with a message when the video's stream file is missing or can't be read, once per failure rather than every frame.
        /// It can fire again for the same video once a frame has shown since, or after the video or its bake changes.
        /// </summary>
        public event Action<FrameVideoSurface, string> OnError;

        /// <summary>
        /// Plays the surface's own video. From Stopped or Finished, playing starts from the start: frame 0, or the last frame
        /// when <see cref="speed"/> is negative. From Paused, it continues from where it is. Already playing, it only takes the frame
        /// back from a standing <see cref="Show"/> frame. A frame from a <see cref="Show"/> call stops standing in every case.
        /// While a track drives the surface, only the state changes.
        /// In edit mode, and on a disabled surface, it does nothing, as the other playback calls do: edit mode shows <see cref="time"/>,
        /// and Play On Enable plays the surface when it is enabled.
        /// </summary>
        public void Play()
        {
            if (!canControlPlayback)
                return;

            FrameVideoPlaybackState previous = playbackState;
            if (previous == FrameVideoPlaybackState.Playing)
            {
                TakeFrame();
                ShowClockFrame();
                FlushEvents();
                return;
            }

            if (previous != FrameVideoPlaybackState.Paused)
                RestartClock();

            TakeFrame();
            int version = SetState(FrameVideoPlaybackState.Playing);
            ShowClockFrame();
            EnqueueStateChange(previous, FrameVideoPlaybackState.Playing, version);
            FlushEvents();
        }

        /// <summary>Pauses a playing surface. The frame stays on screen. Not playing, in edit mode or disabled, it does nothing.</summary>
        public void Pause()
        {
            if (!canControlPlayback || playbackState != FrameVideoPlaybackState.Playing)
                return;

            int version = SetState(FrameVideoPlaybackState.Paused);
            EnqueueStateChange(FrameVideoPlaybackState.Playing, FrameVideoPlaybackState.Paused, version);
            FlushEvents();
        }

        /// <summary>
        /// Stops playback and goes back to the start: frame 0, or the last frame when <see cref="speed"/> is negative, kept on screen.
        /// A frame from a <see cref="Show"/> call stops standing. While a track drives the surface, the track keeps its frame.
        /// In edit mode, and on a disabled surface, it does nothing.
        /// </summary>
        public void Stop()
        {
            if (!canControlPlayback)
                return;

            FrameVideoPlaybackState previous = playbackState;
            RestartClock();
            TakeFrame();
            int version = SetState(FrameVideoPlaybackState.Stopped);
            ShowClockFrame();

            if (previous != FrameVideoPlaybackState.Stopped)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Stopped, version);

            FlushEvents();
        }

        /// <summary>
        /// Shows the frame of <paramref name="video"/> at <paramref name="time"/> seconds, at once.
        /// It writes no serialized field, so driving a surface during a Timeline preview leaves nothing to restore.
        /// The frame stands until the next call, or until the surface's own <see cref="video"/> or <see cref="time"/> change.
        /// While it stands, the surface stops playing by itself.
        /// A null or unbaked video shows nothing. A disabled surface ignores the call.
        /// </summary>
        public void Show(FrameVideo video, float time)
        {
            isShowingExternalFrame = true;
            ShowFrame(video, FrameOf(video, time));
            FlushEvents();
        }

        /// <summary>
        /// Notes that a Timeline track in <paramref name="graph"/> drives the surface. Until the track lets go with
        /// <see cref="RemoveDriver"/>, or the graph is destroyed, the surface stops playing by itself and stops showing its own
        /// <see cref="video"/> and <see cref="time"/>, so only the track picks the frame, between clips and before the first one too.
        /// A frame of the surface's own video that shows when the track takes over is cleared, so it can't stay frozen
        /// before the track's first clip. In play mode the director evaluates before rendering, so it never flashes.
        /// </summary>
        internal void AddDriver(PlayableGraph graph)
        {
            drivingGraphs.Add(graph);
            wasDriven = true;

            if (!isShowingExternalFrame)
                ShowNothing();
        }

        /// <summary>
        /// Notes that one Timeline track in <paramref name="graph"/> no longer drives the surface, as when it is bound elsewhere.
        /// Another track in the same graph that still drives the surface keeps it driven.
        /// Once no track drives it, after this or once the driving graphs are destroyed, the surface plays or shows
        /// its own <see cref="video"/> and <see cref="time"/> again on its next update.
        /// </summary>
        internal void RemoveDriver(PlayableGraph graph)
        {
            drivingGraphs.Remove(graph);
        }

        void OnEnable()
        {
#if UNITY_EDITOR
            EditorApplication.update -= PollBlendFrameInEditor;
            EditorApplication.update += PollBlendFrameInEditor;
#endif
            playbackState = FrameVideoPlaybackState.Stopped;
            usesClock = false;
            RestartClock();
            isShowingExternalFrame = false;
            PrepareCompressedInMemory();

            if (isInPlayMode && playOnEnable)
            {
                Play();
                return;
            }

            ShowFields(time);
            FlushEvents();
        }

        void OnDisable()
        {
#if UNITY_EDITOR
            EditorApplication.update -= PollBlendFrameInEditor;
#endif
            // A disabled surface is stopped, with its clock at the start, as after Stop.
            FrameVideoPlaybackState previous = playbackState;
            int version = SetState(FrameVideoPlaybackState.Stopped);
            usesClock = false;
            RestartClock();
            Release();

            if (previous != FrameVideoPlaybackState.Stopped)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Stopped, version);

            FlushEvents();
        }

        void OnDestroy()
        {
            Release();
        }

        void Update()
        {
            bool isPlayingThisFrame = Application.isPlaying && playbackState == FrameVideoPlaybackState.Playing && !isDriven && !isExternalFrameStanding;
            if (!isPlayingThisFrame)
                return;

            PlayFor(Time.deltaTime);
        }

        /// <summary>
        /// Plays the surface's own video on by <paramref name="deltaTime"/> seconds at <see cref="speed"/>, shows the frame, then raises
        /// the events, so handlers see the new state and frame. Does nothing unless playing.
        /// The first call after a start that waited for a baked video shows the start, and so does the first call after <see cref="video"/>
        /// changes: a new video plays from its own start, with no wraps counted from the old clock. Later calls advance the clock first,
        /// as an Animator does.
        /// </summary>
        internal void PlayFor(float deltaTime)
        {
            if (playbackState != FrameVideoPlaybackState.Playing)
                return;

            SyncClockToVideo();
            bool startsNow = StartClock();
            if (startsNow || !hasPlayStart)
            {
                ShowClockFrame();
                FlushEvents();
                return;
            }

            clock = FrameVideoPlaybackClock.Advance(clock, deltaTime * (double)speed, ClockLength(), video.wrap, out int loops, out bool isFinished);
            int version = isFinished ? SetState(FrameVideoPlaybackState.Finished) : playbackVersion;
            ShowClockFrame();

            for (int i = 0; i < loops; i++)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Looped, version = version });
            }

            if (isFinished)
                EnqueueStateChange(FrameVideoPlaybackState.Playing, FrameVideoPlaybackState.Finished, version);

            FlushEvents();
        }

        /// <summary>Puts the clock back at the start, or leaves it to wait for a baked video.</summary>
        void RestartClock()
        {
            hasPlayStart = false;
            clock = 0;
            StartClock();
        }

        /// <summary>
        /// Gives the clock its start once the surface has a baked video: 0, or the video's length for a negative speed,
        /// and fixes its direction from the speed's sign. Returns true when it started now.
        /// </summary>
        bool StartClock()
        {
            bool canStart = !hasPlayStart && video != null && video.isBaked;
            if (!canStart)
                return false;

            playsBackward = speed < 0;
            clock = FrameVideoPlaybackClock.StartOf(ClockLength(), playsBackward);
            clockVideo = video;
            hasPlayStart = true;
            return true;
        }

        /// <summary>Lets the clock start again from the start of a <see cref="video"/> other than the one it started for.</summary>
        void SyncClockToVideo()
        {
            if (hasPlayStart && clockVideo != video)
                hasPlayStart = false;
        }

        /// <summary>The video's length from its frame count and rate, in double precision. Call it only with a baked video.</summary>
        double ClockLength()
        {
            if (video.hasMotionTiming)
                return FrameVideoTiming.MotionLength(video.framesPerSecond, video.motionInterval, video.motionSourceFrames);

            return video.frameCount / (double)video.framesPerSecond;
        }

        /// <summary>The frame the clock shows, or -1 without a baked video.</summary>
        int ClockFrame()
        {
            if (video == null || !video.isBaked)
                return -1;

            SyncClockToVideo();
            StartClock();
            shownFraction = 0;

            // A video baked with motion blends while playing forward. Backward it shows its stored frames, since the fields run forward,
            // each from its end down, as other videos do.
            if (video.hasMotionTiming)
            {
                int motionFrame = MotionFrameAt(video, clock, playsBackward, out double fraction);
                shownFraction = fraction;
                return motionFrame;
            }

            return FrameVideoPlaybackClock.FrameAt(clock, video.framesPerSecond, video.frameCount, video.wrap, playsBackward);
        }

        void Seek(double position)
        {
            if (!canControlPlayback || video == null || !video.isBaked)
                return;

            SyncClockToVideo();
            StartClock();
            SeekTo(position);
        }

        void SeekToFrame(int target)
        {
            if (!canControlPlayback || video == null || !video.isBaked)
                return;

            SyncClockToVideo();
            StartClock();
            int clamped = Mathf.Clamp(target, 0, video.frameCount - 1);
            if (video.hasMotionTiming)
            {
                SeekTo(FrameVideoTiming.MotionFrameStart(clamped, video.framesPerSecond, video.motionInterval, video.frameCount, video.motionSourceFrames, playsBackward));
                return;
            }

            SeekTo(FrameVideoPlaybackClock.FrameStart(clamped, video.framesPerSecond, playsBackward));
        }

        /// <summary>
        /// Moves the clock to <paramref name="position"/> and shows its frame. A stopped or finished surface becomes paused there,
        /// since it is no longer at its start or end, so <see cref="Play"/> continues from it. Raises the state events, then
        /// <see cref="OnSeeked"/>, then the frame events.
        /// </summary>
        void SeekTo(double position)
        {
            clock = FrameVideoPlaybackClock.Normalize(position, ClockLength(), video.wrap, playsBackward);
            TakeFrame();

            FrameVideoPlaybackState previous = playbackState;
            bool leavesEnd = previous == FrameVideoPlaybackState.Stopped || previous == FrameVideoPlaybackState.Finished;
            int version = SetState(leavesEnd ? FrameVideoPlaybackState.Paused : previous);
            ShowClockFrame();

            if (leavesEnd)
                EnqueueStateChange(previous, FrameVideoPlaybackState.Paused, version);

            Enqueue(new PendingEvent { kind = PendingEventKind.Seeked, version = version });
            FlushEvents();
        }

        /// <summary>Lets the clock pick the surface's own frame, and ends a standing <see cref="Show"/> frame.</summary>
        void TakeFrame()
        {
            usesClock = true;
            isShowingExternalFrame = false;
        }

        /// <summary>Sets the state and marks a playback change. Returns the new version, which the events queued for the change carry.</summary>
        int SetState(FrameVideoPlaybackState newState)
        {
            playbackState = newState;
            playbackVersion++;
            return playbackVersion;
        }

        // Events. Each step (an update, Play, Pause, Stop, a seek, a Show, a keyed time) queues its events in this order:
        // OnLooped once per wrap, OnStateChanged and the new state's event, OnSeeked, then OnFrameChanged and OnFrameReadLate.
        // The queue is raised after the step has updated the state and the frame. A handler that changes playback queues its
        // own events after the ones already queued, and frame events wait until no other event does, so every state change
        // is reported before the frame playback lands on.
        // Every state change is raised, in the order it happened, so each one's previous state is the last one reported.
        // Two kinds of event go stale and are dropped: an OnLooped once playback changed since its step, and an OnFrameChanged
        // once another frame has shown since. OnFrameReadLate always fires: the main thread did wait. The events fire in play mode only.

        void EnqueueStateChange(FrameVideoPlaybackState previous, FrameVideoPlaybackState current, int version)
        {
            Enqueue(new PendingEvent { kind = PendingEventKind.StateChange, previous = previous, current = current, version = version });
        }

        void Enqueue(PendingEvent pending)
        {
            if (!isInPlayMode)
                return;

            if (pending.kind == PendingEventKind.Frame)
                pendingFrames.Add(pending);
            else
                pendingEvents.Add(pending);
        }

        /// <summary>Queues the frame or error the last show left unreported, then raises everything queued, unless a raise is already under way.</summary>
        void FlushEvents()
        {
            if (unreportedError != null)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Error, message = unreportedError });
                unreportedError = null;
            }

            if (hasUnreportedFrame)
            {
                Enqueue(new PendingEvent { kind = PendingEventKind.Frame, sequence = unreportedSequence, frame = unreportedFrame, isReadLate = isUnreportedFrameLate });
                hasUnreportedFrame = false;
            }

            if (isRaisingEvents)
                return;

            isRaisingEvents = true;

            try
            {
                // Handlers may queue more events, which this loop reaches in turn. Frame events wait for the others.
                int nextEvent = 0;
                int nextFrame = 0;

                while (true)
                {
                    if (nextEvent < pendingEvents.Count)
                        RaisePending(pendingEvents[nextEvent++]);
                    else if (nextFrame < pendingFrames.Count)
                        RaisePending(pendingFrames[nextFrame++]);
                    else
                        break;
                }
            }
            finally
            {
                pendingEvents.Clear();
                pendingFrames.Clear();
                isRaisingEvents = false;
            }
        }

        void RaisePending(PendingEvent pending)
        {
            switch (pending.kind)
            {
                case PendingEventKind.Looped:
                    if (pending.version == playbackVersion)
                        Raise(OnLooped);
                    break;

                case PendingEventKind.StateChange:
                    Raise(OnStateChanged, pending.previous, pending.current);
                    RaiseStateEvent(pending.previous, pending.current);
                    break;

                case PendingEventKind.Seeked:
                    Raise(OnSeeked);
                    break;

                case PendingEventKind.Frame:
                    if (pending.sequence == shownFrameSequence)
                        Raise(OnFrameChanged, pending.frame);

                    if (pending.isReadLate)
                        Raise(OnFrameReadLate, pending.frame);
                    break;

                case PendingEventKind.Error:
                    Raise(OnError, pending.message);
                    break;
            }
        }

        void RaiseStateEvent(FrameVideoPlaybackState previous, FrameVideoPlaybackState current)
        {
            switch (current)
            {
                case FrameVideoPlaybackState.Playing:
                    Raise(previous == FrameVideoPlaybackState.Paused ? OnResumed : OnStarted);
                    break;
                case FrameVideoPlaybackState.Paused:
                    Raise(OnPaused);
                    break;
                case FrameVideoPlaybackState.Stopped:
                    Raise(OnStopped);
                    break;
                case FrameVideoPlaybackState.Finished:
                    Raise(OnFinished);
                    break;
            }
        }

        // Each handler is called on its own, so one that throws is logged and the handlers after it still run.

        void Raise(Action<FrameVideoSurface> handlers)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface>)handler)(this);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void Raise<T>(Action<FrameVideoSurface, T> handlers, T value)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface, T>)handler)(this, value);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void Raise(Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState> handlers, FrameVideoPlaybackState previous, FrameVideoPlaybackState current)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<FrameVideoSurface, FrameVideoPlaybackState, FrameVideoPlaybackState>)handler)(this, previous, current);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                }
            }
        }

        void LateUpdate()
        {
            PollBlendFrame();

            // Shows a time that code wrote, after any Animator has written its keys this frame.
            if (!usesClock)
                ShowFields(time);
            else if (playbackState != FrameVideoPlaybackState.Playing)
                ShowClockFrame(); // A paused, stopped or finished frame is pushed again, so a renderer target change applies to it.
            else if (isDriven || isExternalFrameStanding)
                ShowHeldFrameOnNewTarget();

            FlushEvents();
        }

        void OnDidApplyAnimationProperties()
        {
            // Unity sends this message after an Animator or the Animation window writes the surface's animated fields.
            ShowCurrent();
            FlushEvents();
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            // OnValidate also runs during import and deserialization, where reading files and creating textures is unsafe.
            EditorApplication.delayCall -= ShowAfterValidate;
            EditorApplication.delayCall += ShowAfterValidate;
        }

        void ShowAfterValidate()
        {
            if (this == null)
                return;

            ShowCurrent();
            FlushEvents();
        }

        void Reset()
        {
            bool needsImage = GetComponentInParent<Canvas>() != null && !TryGetComponent(out Graphic _) && !TryGetComponent(out Renderer _);
            if (needsImage)
                Undo.AddComponent<FrameVideoImage>(gameObject);

            // A built-in shader names its main texture _MainTex, not URP's _BaseMap.
            bool isBuiltInShader = TryGetComponent(out Renderer target) && target.sharedMaterial != null
                && !target.sharedMaterial.HasProperty(textureProperty) && target.sharedMaterial.HasProperty("_MainTex");
            if (isBuiltInShader)
                textureProperty = "_MainTex";
        }
#endif

        /// <summary>Shows the surface's own frame: the clock's once a playback call took over, otherwise <see cref="time"/>'s.</summary>
        void ShowCurrent()
        {
            if (usesClock)
                ShowClockFrame();
            else
                ShowFields(time);
        }

        /// <summary>Shows the serialized <see cref="video"/> at <paramref name="shownTime"/>. See <see cref="ShowOwnFrame"/>.</summary>
        void ShowFields(float shownTime)
        {
            ShowOwnFrame(FrameOf(video, shownTime));
        }

        void ShowClockFrame()
        {
            ShowOwnFrame(ClockFrame());
        }

        /// <summary>
        /// Shows <paramref name="ownFrame"/> of the serialized <see cref="video"/>,
        /// unless a track drives the surface or a frame from a <see cref="Show"/> call still stands.
        /// A change of renderer target applies to that held frame too.
        /// </summary>
        void ShowOwnFrame(int ownFrame)
        {
            if (isDriven || isExternalFrameStanding)
            {
                ShowHeldFrameOnNewTarget();
                return;
            }

            isShowingExternalFrame = false;
            appliedVideo = video;
            appliedTime = time;
            ShowFrame(video, ownFrame);
        }

        /// <summary>
        /// The frame of <paramref name="frameVideo"/> at <paramref name="shownTime"/>, or -1 when it isn't baked.
        /// Sets <see cref="shownFraction"/> to how far the time is past that frame, for a video baked with motion.
        /// </summary>
        int FrameOf(FrameVideo frameVideo, float shownTime)
        {
            shownFraction = 0;
            if (frameVideo == null || !frameVideo.isBaked)
                return -1;

            if (!frameVideo.hasMotionTiming)
                return frameVideo.FrameAt(shownTime);

            int frame = MotionFrameAt(frameVideo, shownTime, false, out double fraction);
            shownFraction = fraction;
            return frame;
        }

        static int MotionFrameAt(FrameVideo frameVideo, double shownTime, bool isBackward, out double fraction)
        {
            return FrameVideoTiming.MotionPositionAt(shownTime, frameVideo.framesPerSecond, frameVideo.frameCount, frameVideo.motionInterval,
                frameVideo.motionSourceFrames, frameVideo.wrap, isBackward, out fraction);
        }

        /// <summary>
        /// Moves the frame a track or a <see cref="Show"/> call holds to a changed renderer target: another
        /// <see cref="textureProperty"/> or <see cref="materialIndex"/>, or a cleared property, which takes it off.
        /// The old target gets its own look back first. Nothing happens while the target is the one already showing the frame.
        /// </summary>
        void ShowHeldFrameOnNewTarget()
        {
            bool hasFrame = shownVideo != null && texture != null;
            if (!hasFrame || !CanShow() || !TryGetComponent(out Renderer targetRenderer))
                return;

            bool isTargetChanged = targetRenderer != shownRenderer || materialIndex != shownMaterialIndex || textureProperty != shownTextureName;
            if (isTargetChanged)
                ShowOnRenderer(targetRenderer);
        }

        /// <summary>
        /// Shows <paramref name="frame"/> of <paramref name="frameVideo"/>, or nothing for -1 or an unbaked video,
        /// then raises <see cref="OnFrameChanged"/> and <see cref="OnFrameReadLate"/> for a newly shown frame, or <see cref="OnError"/> when it can't be read.
        /// </summary>
        void ShowFrame(FrameVideo frameVideo, int frame)
        {
            if (!CanShow())
                return;

            bool isPlayable = frameVideo != null && frameVideo.isBaked && frame >= 0;
            if (!isPlayable)
            {
                ShowNothing();
                return;
            }

            // A new import of the video writes its new frames to a new stream file, so a changed path means the shown frame is out of date.
            string streamPath = frameVideo.streamPath;
            bool isShown = frameVideo == shownVideo && frame == shownFrame && streamPath == shownStreamPath;
            bool isReadLate = false;

            if (!isShown)
            {
                // The GPU path uploads only the stored blocks. Where the device can't place them, the CPU rebuilds and uploads the full frame.
                FrameVideoFrameLayout layout = LayoutFor(frameVideo);
                bool placesOnGpu = layout == FrameVideoFrameLayout.StoredRuns;
                EnsureReader(layout);

                reader.compressedInMemory = compressedInMemory;
                int missesBefore = reader.missCount;
                byte[] pixels = null;
                FrameVideoStoredFrame stored = default;
                bool isRead;
                using (TakeMarker.Auto())
                    isRead = placesOnGpu ? reader.TakeStored(frameVideo, frame, out stored) : (pixels = reader.Take(frameVideo, frame)) != null;

                if (!isRead)
                {
                    ShowNothing();
                    ReportError(frameVideo, frame);
                    return;
                }

                isReadLate = reader.missCount > missesBefore;
                isErrorReported = false;

                FrameVideoStreamHeader header = reader.header;
                using (UploadMarker.Auto())
                {
                    frameTextures.Prepare(header, streamPath, frameVideo.name, placesOnGpu);

                    if (placesOnGpu)
                        frameTextures.ShowStoredFrame(frame, stored);
                    else
                        frameTextures.ShowFrame(frame, pixels);
                }

                shownVideo = frameVideo;
                shownFrame = frame;
                shownStreamPath = streamPath;
                shownContentUv = new Rect(0, 0, FrameVideoPadding.ContentUvSize(header.contentWidth, header.width), FrameVideoPadding.ContentUvSize(header.contentHeight, header.height));
            }

            // A motion video's next frame and field upload once the reader has them, which can be a few calls after the frame showed.
            if (reader != null)
                frameTextures.UpdateNext(reader);

            // Pushed on every call, so a filter mode change, an image added after the frame showed, or a new t takes effect.
            PushShownFrame(frameVideo);

            if (isShown)
                return;

            // The step that showed it queues its events after its state events.
            shownFrameSequence++;
            hasUnreportedFrame = true;
            unreportedSequence = shownFrameSequence;
            unreportedFrame = frame;
            isUnreportedFrameLate = isReadLate;
        }

        /// <summary>Puts the shown frame, and for a motion video the next frame, the field and t, on the image and the renderer.</summary>
        void PushShownFrame(FrameVideo frameVideo)
        {
            frameTextures.SetFilterMode(frameVideo.filterMode);

            if (TryGetComponent(out FrameVideoImage image))
            {
                image.SetTexture(texture, shownContentUv);
                if (frameTextures.hasMotionStream)
                    image.SetMotion(frameTextures.next, frameTextures.motion, frameTextures.Params(shownFraction), frameTextures.scale);
                else
                    image.ClearMotion();
            }

            if (TryGetComponent(out Renderer targetRenderer))
                ShowOnRenderer(targetRenderer);
        }

        /// <summary>
        /// While the shown frame of a motion video waits for the next stored frame to blend toward, as after a jump or a scrub, uploads it once
        /// the reader has it and pushes the frame again, then asks the editor to draw. Nothing else may show the surface again meanwhile:
        /// a paused director or a scrubbed Timeline in edit mode evaluates once. Returns true when the blend started.
        /// </summary>
        internal bool PollBlendFrame()
        {
            bool isWaiting = reader != null && shownVideo != null && frameTextures.IsWaitingForNext(shownFraction);
            if (!isWaiting)
                return false;

            frameTextures.UpdateNext(reader);
            if (!frameTextures.canBlend)
                return false;

            PushShownFrame(shownVideo);
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            }
#endif
            return true;
        }

#if UNITY_EDITOR
        /// <summary>Polls for the blend frame in edit mode, where LateUpdate runs only when something else changes.</summary>
        void PollBlendFrameInEditor()
        {
            if (this == null || Application.isPlaying)
                return;

            PollBlendFrame();
        }
#endif

        /// <summary>
        /// Raises <see cref="OnError"/> for a frame of <paramref name="frameVideo"/> that couldn't be read,
        /// once until a frame shows again or the video or its stream file changes.
        /// </summary>
        void ReportError(FrameVideo frameVideo, int frame)
        {
            string streamPath = frameVideo.streamPath;
            bool isReported = isErrorReported && errorVideo == frameVideo && errorStreamPath == streamPath;
            if (isReported || !isInPlayMode)
                return;

            isErrorReported = true;
            errorVideo = frameVideo;
            errorStreamPath = streamPath;
            unreportedError = reader.lastError ?? $"Frame video '{frameVideo.name}' can't read frame {frame}.";
        }

        /// <summary>
        /// Sets the frame texture on <paramref name="target"/>'s <see cref="textureProperty"/>, on the material slot <see cref="materialIndex"/> only,
        /// through a material property block, and its scale and offset (the property's _ST vector) so the bake's padding is cropped.
        /// The material's own tiling and offset stay.
        /// </summary>
        void ShowOnRenderer(Renderer target)
        {
            // With no property to show on, the frame set on the old one comes off.
            if (string.IsNullOrEmpty(textureProperty))
            {
                RestoreRenderer();
                return;
            }

            Material material = SharedMaterialAt(target, materialIndex);
            bool hasSlot = materialIndex >= 0 && materialIndex < SharedMaterials.Count;
            if (!hasSlot)
            {
                RestoreRenderer();
                return;
            }

            if (propertyIdsName != textureProperty)
            {
                propertyIdsName = textureProperty;
                textureId = Shader.PropertyToID(textureProperty);
                scaleOffsetId = Shader.PropertyToID(textureProperty + "_ST");
            }

            if (propertyBlock == null)
                propertyBlock = new MaterialPropertyBlock();

            // A new renderer, slot or property name gets the frame; the one before gets its own look back.
            bool isNewTarget = target != shownRenderer || materialIndex != shownMaterialIndex || textureId != shownTextureId;
            if (isNewTarget)
            {
                RestoreRenderer();
                CaptureSlot(target);
            }

            Vector4 materialScaleOffset = MaterialScaleOffset(material, scaleOffsetId);
            Vector4 scaleOffset = new Vector4(
                materialScaleOffset.x * shownContentUv.width,
                materialScaleOffset.y * shownContentUv.height,
                materialScaleOffset.z * shownContentUv.width,
                materialScaleOffset.w * shownContentUv.height);

            // Read first, so per-slot values other scripts set on this slot stay. A slot's own block replaces the renderer-wide
            // block for that slot, and Unity doesn't merge the two, so renderer-wide values don't reach the slot while frames show.
            target.GetPropertyBlock(propertyBlock, materialIndex);
            propertyBlock.SetTexture(textureId, texture);
            propertyBlock.SetVector(scaleOffsetId, scaleOffset);

            // A motion shader reads the next frame, the field and t beside the frame. Other shaders ignore them.
            if (frameTextures.hasMotionStream)
            {
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, frameTextures.next);
                propertyBlock.SetTexture(FrameVideoFrameTextures.MotionId, frameTextures.motion);
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, frameTextures.Params(shownFraction));
                propertyBlock.SetVector(FrameVideoFrameTextures.ScaleId, frameTextures.scale);
                hasSetMotion = true;
            }
            else if (hasSetMotion)
            {
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, Vector4.zero);
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, texture);
            }

            target.SetPropertyBlock(propertyBlock, materialIndex);

            shownRenderer = target;
            shownMaterialIndex = materialIndex;
            shownTextureName = textureProperty;
            shownTextureId = textureId;
            shownScaleOffsetId = scaleOffsetId;
        }

        /// <summary>Records what the material slot's property block held before the surface's first write to it.</summary>
        void CaptureSlot(Renderer target)
        {
            target.GetPropertyBlock(propertyBlock, materialIndex);
            slotHadBlock = !propertyBlock.isEmpty;
            slotHadTexture = slotHadBlock && propertyBlock.HasTexture(textureId);
            slotTexture = slotHadTexture ? propertyBlock.GetTexture(textureId) : null;
            slotHadScaleOffset = slotHadBlock && propertyBlock.HasVector(scaleOffsetId);
            slotScaleOffset = slotHadScaleOffset ? propertyBlock.GetVector(scaleOffsetId) : default;
        }

        /// <summary>
        /// Takes the surface's override off the material slot it last set a frame on. A slot that had no property block before
        /// is cleared, so later edits to the material show. A slot that had one gets back what it held: its own texture and
        /// scale and offset, or the material's, or the shader's declared default texture.
        /// </summary>
        void RestoreRenderer()
        {
            Renderer target = shownRenderer;
            shownRenderer = null;

            if (target == null || propertyBlock == null)
                return;

            bool hadMotion = hasSetMotion;
            hasSetMotion = false;

            if (!slotHadBlock)
            {
                target.SetPropertyBlock(null, shownMaterialIndex);
                return;
            }

            Material material = SharedMaterialAt(target, shownMaterialIndex);

            Texture restoredTexture = slotHadTexture ? slotTexture : null;
            if (!slotHadTexture && material != null && material.HasProperty(shownTextureId))
                restoredTexture = material.GetTexture(shownTextureId);

            if (restoredTexture == null)
                restoredTexture = ShaderDefaultTexture(material, shownTextureName);

            Vector4 restoredScaleOffset = slotHadScaleOffset ? slotScaleOffset : MaterialScaleOffset(material, shownScaleOffsetId);

            target.GetPropertyBlock(propertyBlock, shownMaterialIndex);
            propertyBlock.SetTexture(shownTextureId, restoredTexture);
            propertyBlock.SetVector(shownScaleOffsetId, restoredScaleOffset);

            // A block can't drop one property, so a motion shader on this slot gets t = 0 and samples the restored texture alone.
            if (hadMotion)
            {
                propertyBlock.SetVector(FrameVideoFrameTextures.ParamsId, Vector4.zero);
                propertyBlock.SetTexture(FrameVideoFrameTextures.NextId, restoredTexture);
            }

            target.SetPropertyBlock(propertyBlock, shownMaterialIndex);
        }

        /// <summary>Returns the renderer's shared material at <paramref name="index"/>, or null. Fills <see cref="SharedMaterials"/>.</summary>
        static Material SharedMaterialAt(Renderer target, int index)
        {
            target.GetSharedMaterials(SharedMaterials);

            if (index < 0 || index >= SharedMaterials.Count)
                return null;

            return SharedMaterials[index];
        }

        /// <summary>The default texture the material's shader declares for <paramref name="propertyName"/>, such as white or black.</summary>
        static Texture ShaderDefaultTexture(Material material, string propertyName)
        {
            Shader shader = material != null ? material.shader : null;
            int propertyIndex = shader != null ? shader.FindPropertyIndex(propertyName) : -1;
            if (propertyIndex < 0)
                return Texture2D.whiteTexture;

            switch (shader.GetPropertyTextureDefaultName(propertyIndex))
            {
                case "black":
                    return Texture2D.blackTexture;
                case "gray":
                case "grey":
                    return Texture2D.grayTexture;
                case "linearGray":
                case "linearGrey":
                    return Texture2D.linearGrayTexture;
                case "bump":
                case "normal":
                    return Texture2D.normalTexture;
                case "red":
                    return Texture2D.redTexture;
                default:
                    return Texture2D.whiteTexture;
            }
        }

        static Vector4 MaterialScaleOffset(Material material, int scaleOffsetId)
        {
            if (material != null && material.HasProperty(scaleOffsetId))
                return material.GetVector(scaleOffsetId);

            return new Vector4(1, 1, 0, 0);
        }

        /// <summary>
        /// True when the surface may read files and create its texture: it is active and enabled, and it isn't part of an asset.
        /// </summary>
        bool CanShow()
        {
            // A surface that never becomes active gets no OnDisable, so anything it allocated would leak.
            if (!isActiveAndEnabled)
                return false;

#if UNITY_EDITOR
            if (EditorUtility.IsPersistent(this))
                return false;
#endif

            return true;
        }

        void ShowNothing()
        {
            if (TryGetComponent(out FrameVideoImage image))
                image.SetTexture(null, default);

            RestoreRenderer();

            shownVideo = null;
            shownStreamPath = null;
            shownFrame = -1;
            shownFrameSequence++;
        }

        /// <summary>
        /// With <see cref="compressedInMemory"/> set, opens the reader's stream file now, so loading its video into memory starts before the first play.
        /// </summary>
        void PrepareCompressedInMemory()
        {
            bool isWanted = compressedInMemory && video != null && video.isBaked && CanShow();
            if (!isWanted)
                return;

            // The reader the first frame will use, so the frame path keeps it and its loaded file.
            EnsureReader(LayoutFor(video));
            reader.compressedInMemory = true;
            reader.Prepare(video);
        }

        /// <summary>
        /// The layout this surface reads <paramref name="frameVideo"/> in: stored runs where the GPU places the stored blocks,
        /// otherwise expanded frames, which the CPU uploads whole.
        /// </summary>
        static FrameVideoFrameLayout LayoutFor(FrameVideo frameVideo)
        {
            if (FrameVideoGpuScatter.IsSupported(frameVideo.textureFormat))
                return FrameVideoFrameLayout.StoredRuns;

            return FrameVideoFrameLayout.Expanded;
        }

        /// <summary>Makes <see cref="reader"/> one that reads in <paramref name="layout"/>, replacing a reader with another layout.</summary>
        void EnsureReader(FrameVideoFrameLayout layout)
        {
            if (reader != null && reader.layout != layout)
            {
                reader.Dispose();
                reader = null;
            }

            if (reader == null)
                reader = new FrameVideoReader(layout);
        }

        void Release()
        {
            ShowNothing();
            DestroyTexture();

            // A new reader reports a failure that still stands, so OnError can fire for it again.
            isErrorReported = false;
            errorVideo = null;
            errorStreamPath = null;

            if (reader != null)
            {
                reader.Dispose();
                reader = null;
            }
        }

        void DestroyTexture()
        {
            frameTextures.Release();
        }
    }
}
