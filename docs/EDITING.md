

## Round 11 render verification

The integration suite now generates its video, audio, and sticker fixtures with FFmpeg and runs the real `EditWorker`. The render tests probe stored outputs with `ffprobe`, extract frames with FFmpeg, verify dimensions and durations, compare rendered pixels, verify mixed and absent audio streams, and check source immutability, derived linkage, quota release, and failed-event uniqueness. The worker also bounds looping image-overlay inputs to the requested render duration and captures FFmpeg stderr when a render fails.

The current fade schema remains fade-in only: `startSeconds` and positive `durationSeconds`. Fade-out, focal-point crop pixel assertions, watermark/HLS pixel assertions, real-image dHash recompression measurements, and the complete download-link matrix remain outside the new real-worker test class and are not described as newly verified here.
