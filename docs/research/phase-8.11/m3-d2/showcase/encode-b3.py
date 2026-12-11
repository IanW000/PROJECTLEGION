"""Encode the captured B2 Canvas frames with Blender's bundled FFmpeg."""
from pathlib import Path
import sys

import bpy

args = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
if len(args) != 1:
    raise SystemExit("Usage: blender -b --python encode-b3.py -- <scratch-dir>")
root = Path(args[0]).resolve()
output = root / "M3D2-S1-Evidence-Replay.mp4"
if output.exists():
    raise FileExistsError(output)
source = root / "B3-source"
ticks = [0] * 120 + [frame // 4 for frame in range(720)] + [180] * 120
names = [f"tick-{tick:03}.png" for tick in ticks]
for name in set(names):
    if not (source / name).is_file():
        raise FileNotFoundError(source / name)

scene = bpy.context.scene
scene.frame_start = 1
scene.frame_end = len(names)
scene.render.resolution_x = 1920
scene.render.resolution_y = 1080
scene.render.resolution_percentage = 100
scene.render.fps = 30
scene.render.fps_base = 1
scene.render.use_sequencer = True
scene.view_settings.view_transform = "Standard"

editor = scene.sequence_editor_create()
strip = editor.sequences.new_image("B2 Canvas", str(source / names[0]), 1, 1)
for name in names[1:]:
    strip.elements.append(name)
if strip.frame_final_duration != len(names):
    raise RuntimeError(f"Unexpected sequence duration: {strip.frame_final_duration}")

scene.render.image_settings.file_format = "FFMPEG"
scene.render.ffmpeg.format = "MPEG4"
scene.render.ffmpeg.codec = "H264"
scene.render.ffmpeg.constant_rate_factor = "HIGH"
scene.render.ffmpeg.ffmpeg_preset = "GOOD"
scene.render.ffmpeg.audio_codec = "NONE"
scene.render.use_file_extension = False
scene.render.filepath = str(output)
bpy.ops.render.render(animation=True)
