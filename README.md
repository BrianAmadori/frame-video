# Frame Video

[![Core tests](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml/badge.svg)](https://github.com/BrianAmadori/frame-video/actions/workflows/core-tests.yml)

A Unity package that plays videos baked into GPU-compressed frames. Any frame shows at once, with no prepare step, so a video scrubs exactly in Timeline and in the Animation window and starts on its first frame in a build.

> **Status: early development, not usable yet.** The design is settled and the first pieces are in. Expect breaking changes until 1.0.

## Why

Unity's `VideoPlayer` decodes H.264 asynchronously. It has to prepare before it shows anything, and seeking waits for the decoder. That makes video awkward for game effects and cutscenes, where a frame must show exactly when asked. Flipbook sprite sequences avoid the wait but keep every frame in memory.

Frame Video sits between the two:

- **Frames stay on disk.** Memory per playing video is one texture plus a few read buffers, whatever the video's length.
- **Any frame shows at once.** Showing a frame is one small read and one texture upload, done synchronously.
- **No decoder.** Frames are stored in the format the GPU reads (BC1, or BC7 with alpha), and the GPU decodes them in hardware.

## How it will work

1. Drop a video file or a folder of PNG frames into the project.
2. Right-click it and pick *Create > Frame Video*. The bake decodes the video through ffmpeg, compresses the frames, and writes a frame video asset beside the source. A folder of images is first encoded into one video beside it (see below).
3. Add a *Frame Video Surface* to a UI object or a renderer and assign the asset. It plays on its own, or from a keyed `time` in an Animator clip, or from a *Frame Video* track in Timeline.

Changing the source or a bake setting bakes again automatically.

## Image folders

The bake reads only video files, because a video takes far less space in version control than its frames as PNGs: one 231-frame effect at 1136x768 is 16.5 MB of PNGs and 2.2 MB as an H.264 video. *Create > Frame Video* on a folder of PNG or JPG images opens *Encode Images to Video*, which asks for the frame rate and the quality (an H.264 CRF, 12 by default, set in *Preferences > Frame Video*). It encodes the images, in natural order (`f2` before `f10`), into `<Folder>.mp4` beside the folder, or `<Folder>.webm` with VP9 when the images have alpha. An odd width or height grows by one row or column that repeats the edge next to it. The frame video then bakes from that video.

The *Encode Review* window opens next. It plays the images on the left and the baked frame video, as the game shows it, on the right, with one scrub bar, Play button and frame steps for both. *A/B* shows one side at a time, larger, to flick between them on one frame. Its buttons:

- *Keep PNGs* closes the window.
- *Move PNGs to Trash* moves the folder to the trash, after a confirmation that shows its file count and size.
- *Encode Again at Higher Quality* encodes one CRF step better, bakes again, and shows the new frames.

Closing the window keeps the images. While the folder exists, the frame video's inspector reopens the window with *Review Against Source Images*. A frame video that an older version of the package baked straight from an image folder shows *Encode Images to Video...* in its inspector, which moves it onto an encoded video.

## Where the frames live

A frame video asset holds the bake settings and the bake result. The frames themselves go into a stream file, `Library/FrameVideos/<asset GUID>.fvstream`, which each machine bakes for itself, the way Unity imports textures into `Library`. Version control holds only the source video and the asset.

- After the editor loads, and after each import, every baked frame video whose stream file isn't on this machine bakes, as on a fresh clone or after a pull. Canceling one of these bakes stops them until the editor restarts, and each frame video left unbaked says *Not baked on this machine* in its inspector, beside its *Bake* button. A frame video whose bake fails isn't baked again on its own until the editor restarts, so an import never waits on a bake that can't succeed.
- A copied frame video (Ctrl+D) gets its own stream, starting from a copy of the original's frames. Moving or renaming one keeps its stream. Deleting one deletes its stream, and stream files that no frame video names are deleted too.
- A stream file that an older version of the package baked beside its asset moves into `Library/FrameVideos` on its own. A Git LFS pointer left there by a clone that never pulled is deleted instead, and the frame video bakes.

## Playing backward

Every frame stands alone, so a frame video plays backward as cheaply as forward. A surface's *Speed* can be negative: playing then starts from the video's end and goes back to frame 0, where *Wrap* finishes or loops. The start on the last frame is set when playback starts, so a speed turned negative later plays back from where the video is: from frame 0, a Hold video finishes at once and holds frame 0. Reading ahead follows the direction frames are asked for, whoever asks: a Timeline clip, an Animator or code. The surface inspector's *Frames Read Late* counts the frames that showed late because they weren't read in time. A frame that can't be read at all doesn't count there: `OnError` reports it.

## Playback API

Code controls a surface's own video with `Play()`, `Pause()` and `Stop()`, and hears about it through C# events, modeled on Unity's `VideoPlayer` and the HTML media element.

- `state` is `Stopped`, `Playing`, `Paused` or `Finished`, and `isPlaying` is true while it is `Playing`.
- `Play()` starts from the start when stopped or finished: frame 0, or the last frame at a negative *Speed*. From paused, it continues where it is.
- `Pause()` keeps the frame on screen. `Stop()` goes back to the start frame and keeps it on screen.
- `playbackTime` is the playback clock in seconds, from 0 to `length`, and `frame` is the frame showing. Setting either one seeks. A stopped or finished surface becomes paused there, so `Play()` continues from the seek.
- *Play On Enable* calls `Play()` when the object is enabled in play mode. Disabling the object stops playback, and a stopped or disabled surface's `playbackTime` reads its start.
- The playback calls act in play mode only, on an enabled surface. In edit mode they do nothing, since edit mode shows *Time* as the Animation window keys it.

| Event | Fires when |
|---|---|
| `OnStateChanged(surface, previous, current)` | `state` changes, before the event for the new state |
| `OnStarted` | it plays from stopped or finished |
| `OnPaused`, `OnResumed` | it pauses, or plays again from paused |
| `OnStopped` | `Stop()`, or the object is disabled |
| `OnFinished` | a Hold video reaches its end (frame 0 at a negative speed), once |
| `OnLooped` | a Loop video wraps, once per wrap, also several in one frame |
| `OnSeeked` | `playbackTime` or `frame` is set |
| `OnFrameChanged(surface, frame)` | a different frame shows, from any source |
| `OnFrameReadLate(surface, frame)` | a frame showed late because the main thread waited for its read, also when a handler moved on before its `OnFrameChanged` (*Frames Read Late* counts these) |
| `OnError(surface, message)` | the stream file is missing or unreadable, once per failure |

The events fire in play mode only, so game code never runs while you scrub in edit mode or preview a timeline. Each step (an update, a playback call, a seek) raises its events after the surface's state and frame are updated, in this order: `OnLooped`, `OnStateChanged` and the new state's event, `OnSeeked`, then `OnFrameChanged` and `OnFrameReadLate`. A handler can call `Play()` or `Stop()`: its own events follow the ones already under way, and frame events wait until every state change is reported. Every state change is raised, in the order it happened, so each `previous` is the last `current` reported. Two kinds of event are dropped when a handler moves on: an `OnLooped` after playback changed, and an `OnFrameChanged` for a frame that another frame has replaced. Each handler runs on its own: one that throws is logged, and the handlers after it still run.

Disabling the object, unloading its scene and leaving play mode all stop playback, so they raise `OnStateChanged` and `OnStopped`. A handler on an object that may already be destroyed by then should check for that (`if (this == null) return;`) or unsubscribe in its own `OnDisable`.

A Timeline track, an Animator keying *Time*, and `Show()` drive the surface from outside and don't change `state`, though `OnFrameChanged`, `OnFrameReadLate` and `OnError` still fire for them. While a track drives the surface, `Play()` and the other calls change only the state, and the track keeps control of the frame. Once code calls the playback API, the playback clock picks the surface's own frame until the object is disabled, so an Animator's keyed *Time* no longer shows.

A one-shot UI effect that hides itself when it ends, placed on the surface's object, whose frame video has *Wrap* set to Hold, with *Play On Enable* on:

```csharp
using Brian.FrameVideo;
using UnityEngine;

public class OneShotEffect : MonoBehaviour
{
    [SerializeField] FrameVideoSurface surface;

    void OnEnable() => surface.OnFinished += Hide;
    void OnDisable() => surface.OnFinished -= Hide;

    void Hide(FrameVideoSurface finished) => gameObject.SetActive(false);

    // Enabling the object again plays the effect from the start, since enabling the surface calls Play.
    public void PlayAgain() => gameObject.SetActive(true);
}
```

## Timeline

A *Frame Video* track binds to a *Frame Video Surface*. Drop a frame video asset on the track, or on empty space in the Timeline window, and Timeline makes a clip as long as the video. The clip's speed multiplier and clip-in offset pick which frame shows at each time, and scrubbing shows the exact frame.

Timeline doesn't take a dropped video file or image folder. Right-click the track and pick *Add Frame Video From Video File...* or *Add Frame Video From Image Folder...* instead: the clip goes at the playhead, using the frame video that comes from that source, or a new one made and baked beside it. An image folder goes through *Encode Images to Video* first.

- A clip's *Reverse* toggle plays its video backward, since Timeline allows no negative speed.
- When clips overlap, the later one shows, with no crossfade.
- Between clips and after the last one, the surface keeps the last frame a clip showed. The track never clears it while the director's graph lives. A clip whose frame video isn't baked does nothing.
- While a timeline drives the surface, the surface doesn't play or show its own video, before the first clip included. When the director stops or the track is bound to another surface, the surface goes back to its own video.

## Renderers

On an object with a renderer, the surface sets the frame on the material's *Texture Property* (`_BaseMap` by default, for URP shaders) through a material property block, so the material asset never changes. On a renderer with several materials, *Material Index* picks the one that shows the frames, and the others keep their own textures. The slot's own property block replaces the renderer-wide one, and Unity doesn't merge the two, so values another script sets on the whole renderer's block (`SetPropertyBlock(block)` with no index), such as a tint, don't reach the video's slot while frames show. Set them on the slot instead (`SetPropertyBlock(block, materialIndex)`), reading its block first: the surface reads it before each frame, so they stay. Changing *Texture Property* or *Material Index* moves the frame at once, also while a Timeline track holds it. Adding a surface to a renderer whose shader has `_MainTex` and no `_BaseMap` picks `_MainTex`. The surface also scales the property's `_ST` vector to crop the bake's padding, on top of the material's own tiling. When the surface shows nothing, its override comes off and the material's own texture shows again. Keep the material's mapped UV range, from offset to offset plus tiling, within 0 to 1 on each axis (a flipped axis, with negative tiling, included): frames are clamped, so UVs past the frame show stretched edge pixels instead of repeating the video. Two limits of putting the material back: per-slot values that another script sets after the surface's first frame are cleared with the surface's override when it stops, and on a slot that already had its own property block, the surface's texture and scale and offset stay as an override (set to that block's earlier values) rather than coming off.

## Builds

A player build ships every frame video's stream file at `StreamingAssets/FrameVideos/<streamId>.fvstream`, where the surface reads it in a build. First, the build step bakes every frame video whose stream file isn't on this machine yet, so a fresh build machine needs ffmpeg. It then copies the streams into `Library/FrameVideoBuild` and adds that folder to the build's StreamingAssets, so nothing is written into `Assets`.

The build stops, with a list, when a frame video can't ship:

- it isn't baked;
- it has no stream ID;
- its stream file is missing because its bake failed, can't be read, or doesn't match the asset's bake result.

Android and WebGL builds stop when the project has frame videos: their StreamingAssets isn't a folder the reader can open.

## How the bake runs

A background thread reads the frames ffmpeg decodes, pads each to whole 4x4 blocks, finds the blocks with content, and packs them, from many frames, into 2048x2048 chunks. The main thread compresses each chunk to BC1 or BC7 and cuts each frame's blocks back out. BC1 and BC7 compress every block on its own, so a block compresses the same in a chunk as in its frame, and a mostly empty effect compresses a small fraction of its pixels. The empty block is a constant: opaque black in BC1, transparent black in BC7.

The chunks compress with [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo) on every CPU core when it is installed, otherwise with Unity's compressor. The console logs each bake's time per step and the compressor it used.

bc7enc_rdo is found like ffmpeg: the path in *Preferences > Frame Video*, then the install folder (`%LOCALAPPDATA%/FrameVideo/bc7enc/<release>/` on Windows), then the `PATH`. When it is missing, a bake you start offers to install the build for your machine. This repository's `build-bc7enc` workflow builds it for Windows x64, macOS arm64 (11 and later) and x64 (10.13 and later), and Linux x64 (glibc 2.31 and later) from a pinned upstream commit, and publishes the builds as a release whose SHA-256s the code pins. The download checks the zip against its pin. Declining keeps baking with Unity's compressor. A bc7enc_rdo that fails a bake, such as a build for another system or a different tool of the same name, sends that bake and the rest of the editor session to Unity's compressor, with a warning that says why.

## How the format works

The GPU's compressed formats split a frame into 4x4-pixel blocks and store each block on its own, in a fixed number of bytes. The bake compresses each whole frame, then keeps only the blocks with content and a short map of which blocks it kept. Black or transparent blocks are dropped. At playback, the kept blocks go back into their slots and one prepared empty block fills the gaps. Then the rebuilt frame is uploaded and the GPU decodes it.

Effects that are mostly black or transparent shrink a lot. In one 231-frame spark effect at 1136x768, 94.8% of blocks are empty. From those block counts, the frames should take about 5 MB on disk instead of about 100 MB. A video that fills the whole frame gains nothing from this and stays roughly the size of its compressed textures.

## Limits

- BC1 and BC7 only: PC, PlayStation and Xbox GPUs read them. Other platforms would need another format.
- Large files for full-frame videos.
- The automatic ffmpeg install is Windows only. On macOS and Linux, ffmpeg comes from your package manager.
- No audio. Play sound through your audio system.

## ffmpeg

This repository doesn't include ffmpeg. The editor tool runs `ffmpeg` and `ffprobe` only to encode image folders and to read source videos during a bake, and they never ship in a game build.

The bake looks for them in this order:

1. The path set in *Preferences > Frame Video*: the `ffmpeg` executable, or its folder. `ffprobe` must sit beside it.
2. The install folder, `%LOCALAPPDATA%/FrameVideo/ffmpeg/<version>/`.
3. The `PATH`. On macOS and Linux, also `/opt/homebrew/bin`, `/usr/local/bin` and `/usr/bin`.

When none is found on Windows, the tool offers to install ffmpeg 9.1, the essentials build by [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) from its [GitHub release](https://github.com/GyanD/codexffmpeg/releases/tag/9.1). It downloads the zip, checks it against a SHA-256 pinned in the code, and extracts `ffmpeg.exe` and `ffprobe.exe` into the install folder. No admin rights are needed.

## How this was built

Designed and maintained by Brian Amadori for Debt Deadline. Much of the code was written with Claude (Anthropic) as a coding assistant. I reviewed and tested every change, and the design decisions are mine.

## Credits

- [HAP](https://hap.video/) by Vidvox, and [KlakHap](https://github.com/keijiro/KlakHap) by Keijiro Takahashi, for video stored as GPU-compressed frames.
- The [openage](https://github.com/SFTtech/openage) project's notes on the sprite formats of Age of Empires II: Definitive Edition, for storing only the blocks with content.
- [FFmpeg](https://ffmpeg.org/), which encodes image folders and reads video files for the bake.
- [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo) by Rich Geldreich, which compresses the baked frames.

## License

[MIT](LICENSE)
