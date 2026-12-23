# Glossary

The words this package uses, and the code behind each one. Use them in names, comments, docs and pull requests, so one thing always has one name.

When your change brings a new term, add its row in the same pull request. A core test fails when a name under *In the code* no longer exists.

## Videos and files

| Term | What it is | In the code |
|---|---|---|
| frame video | A video baked into GPU-compressed frames, so any frame shows at once. | `FrameVideo` |
| image folder | A folder of PNG or JPG images, which is encoded into a video file before it bakes. | `FrameVideoImageEncoder`, `ImageSequenceOrder` |
| encode | Make a video file from an image folder, through ffmpeg. | `FrameVideoImageEncoder.Encode` |
| bake | Decode a video file and write its frames into a stream file. | `FrameVideoBaker.BakeVideoFile` |
| bake settings | The importer settings that change what a bake writes, or how the video plays. | `FrameVideoBakeSettings` |
| unbaked | A frame video whose import wrote no stream file, so it shows nothing. | `FrameVideo.isBaked` |
| bake-on-import limit | The size above which some video files import unbaked, and wait for their *Bake* button. | `FrameVideoImports.bakeOnImportLimitMegabytes` |
| stream file | The `.fvstream` file that holds a frame video's frames. | `FrameVideoStreamFormat`, `FrameVideoStreamHeader` |
| stream ID | The name of the stream file in a build, which is the GUID of the video file. | `FrameVideo.streamId` |

## Blocks

| Term | What it is | In the code |
|---|---|---|
| block | A square of 4x4 pixels, which the GPU decodes on its own. | `FrameVideoBlockMap.BlockPixels` |
| block format | The compressed format of the blocks, BC1 or BC7. | `FrameVideoBlockFormat` |
| empty block | A block with nothing to show: all transparent in a video with alpha, all black in an opaque one. The stream file leaves it out. | `FrameVideoBlockFormat.EmptyBlock` |
| stored block | A block with something to show, so the stream file keeps its bytes. | `FrameVideoBlockMap.FindStoredBlocks` |
| Black Threshold | The brightest channel value that still counts as black in an opaque video. | `FrameVideo.blackThreshold` |
| block map | The list that says which blocks of a frame are stored, written as run lengths. | `FrameVideoBlockMap` |
| run | Blocks that follow each other in the frame and are all stored, or all empty. | `FrameVideoBlockMap.GetStoredRuns` |
| chunk | An image that holds the stored blocks of many frames, so Unity compresses them in one go. | `FrameVideoChunk`, `FrameVideoBlockPacker` |
| compress | Turn a chunk's pixels into blocks of the block format. | `IFrameVideoBlockEncoder.Encode` |
| block pass | A lossy step that rewrites a frame's compressed blocks so they pack smaller. | `IFrameVideoBlockPass` |
| Compression Strength | How much picture quality a BC1 video gives up to get a smaller file. | `FrameVideo.compressionStrength` |
| RDO | Rate-distortion optimization, the method behind *Compression Strength*. It weighs the bytes a block saves against the error it adds. | `FrameVideoBc1Rdo` |

## Packing

| Term | What it is | In the code |
|---|---|---|
| pack | Make a frame smaller without loss, after its blocks are compressed. | `FrameVideoLz4Encoder`, `FrameVideoBoludinPacker` |
| unpack | Get back a packed frame's bytes, exactly as they were. | `FrameVideoFrameUnpacker.Unpack` |
| Lossless Pass | The setting that picks how the frames are packed: Boludin, LZ4, none, or the smaller of the first two. | `FrameVideoLosslessPass` |
| Boludin | The package's own lossless compressor for BC1 and BC7 blocks. | `FrameVideoBoludin` |
| word | Four bytes of a block. A BC1 block has two, the endpoint word and the selector word. A BC7 block has four. | `FrameVideoBoludinTables.words` |
| word kind | The place of a word in its block. Each kind has its own word table. | `FrameVideoBoludinTables.kindCount` |
| word table | The most used words of a whole video, for one word kind. | `FrameVideoBoludinTables` |
| code | The 2 bits that say where Boludin finds a word: in the block before, in the table, or in the frame. | `FrameVideoBoludin.CodeLength` |
| kernels | The slow loops of a bake step, kept as delegates so Burst can replace them. | `FrameVideoBoludinKernels`, `FrameVideoMotionKernels` |

## Repeats and motion

| Term | What it is | In the code |
|---|---|---|
| held frame | A frame that repeats the one before it exactly. The stream file stores its bytes once. | `FrameVideoStreamWriter.heldFramesWritten` |
| motion interpolation | Storing only some of the frames, and rebuilding the others at playback from the motion between them. | `FrameVideo.interpolateMotion` |
| stored frame | A frame that a video with motion keeps. The shader rebuilds the frames between two of them. | `FrameVideo.storedFrameInterval`, `FrameVideoTiming.MotionStoredFrameCount` |
| motion pair | Two stored frames in a row, with one motion field between them. | `FrameVideoStreamHeader.motionPairCount` |
| motion block | A square of 8x8 or 16x16 pixels that moves as one piece. | `FrameVideoMotionBlockSize` |
| motion field | One vector per motion block, plus one bit that says whether the block warps or crossfades. | `FrameVideoMotion.FieldSize` |
| warp | Move the pixels of both stored frames along the motion field before blending them. | `FrameVideoMotion.Rebuild` |

## Playback

| Term | What it is | In the code |
|---|---|---|
| surface | The component that plays a frame video on a UI object or a renderer. | `FrameVideoSurface` |
| reader | The object that reads the frames of one stream file, ahead of time and off the main thread. | `FrameVideoReader` |
| read ahead | Read the frames that come next, in the direction the video plays. | `FrameVideoReadAhead.GetFramesAhead` |
| buffered frame | A frame in one of the reader's buffers, already read or still being read. | `FrameVideoReader.RingSize` |
| frame read late | A frame that wasn't read when it had to show, so the main thread waited for it. | `FrameVideoSurface.framesReadLate` |
| Load Type | Whether a stream file plays from disk or from memory. | `FrameVideoLoadType` |
| shared stream | A stream file loaded in memory once, for every reader that plays it. | `FrameVideoSharedStream`, `FrameVideoStreamCache` |
| expand | Rebuild a full frame on the CPU, from its stored blocks and the empty block. | `FrameVideoBlockMap.Expand` |
| GPU scatter | Upload only the stored blocks, and let a compute shader put them in their places. | `FrameVideoGpuScatter`, `FrameVideoScatter.compute` |
| frame texture | The texture that holds the frame a surface shows. | `FrameVideoFrameTextures` |
| Wrap | What a video does at its end: *Hold* stays on the last frame, and *Loop* starts again. | `FrameVideoWrap` |

## Words with more than one meaning

These words still mean two things in the code. Write the clear form in comments and docs, and don't give the word a new meaning.

| Word | Where it means something else | Write this |
|---|---|---|
| held | `FrameVideoReader.FindHeld` finds a frame in the read buffers. | buffered frame |
| held | `FrameVideoStreamCache.heldBytes` counts the bytes of the shared streams. | bytes in memory |
| held | `FrameVideoImporter.IsHeldByBakeOnImportLimit` is about a video file that waits for its *Bake* button. | over the bake-on-import limit |
| held | `FrameVideoSurface.ShowHeldFrameOnNewTarget` moves a frame that a track or a `Show` call keeps on screen. | the frame of the track, or of the `Show` call |
| stored frame | `FrameVideoStoredFrame` is any frame's stored blocks with their runs, on their way to the GPU. | the frame's stored blocks |
| encode | `IFrameVideoBlockEncoder` compresses blocks, and `FrameVideoLz4Encoder` packs frames. | compress, pack |
| decode | `FrameVideoBoludin.Decode` and `FrameVideoLz4Decoder.Decode` unpack frames. ffmpeg decodes videos, and the GPU decodes blocks. | unpack |
| pack | `FrameVideoBlockPacker` copies stored blocks into chunks, without making them smaller. | copy into a chunk |
| block | `FrameVideoMotionBlockSize` measures motion blocks, which are larger than 4x4. | motion block |
| stream | `FrameVideoStreamCache.Open` returns a `System.IO.Stream`, which may read from disk or from memory. | stream file, for the file |
